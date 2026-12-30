using RJLP.MailServer.Mail;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Eas;

/// <summary>Body options a client asked for. Types: 1 plain text, 2 HTML, 4 MIME.</summary>
public sealed class BodyOptions
{
    /// <summary>Body formats the device will accept, in its order of preference.</summary>
    public List<BodyPreference> Preferences { get; set; } = [];
    /// <summary>0: no MIME; 1: MIME for signed mail only; 2: MIME for all mail.</summary>
    public int MimeSupport { get; set; }

    /// <summary>Reads the Options element of a Sync, Fetch or Search request.</summary>
    public static BodyOptions Parse(WbxmlNode? options) => new()
    {
        Preferences = options?.All("AirSyncBase:BodyPreference").Select(p => new BodyPreference(
            p.Int("AirSyncBase:Type", 1),
            p.Has("AirSyncBase:TruncationSize") ? p.Int("AirSyncBase:TruncationSize") : null,
            p.Str("AirSyncBase:AllOrNone") == "1")).ToList() ?? [],
        MimeSupport = options?.Int("AirSync:MIMESupport") ?? 0
    };
}

/// <summary>One accepted body format. TruncationSize is in bytes.</summary>
public sealed record BodyPreference(int Type, int? TruncationSize, bool AllOrNone);

/// <summary>Converts stored messages into ActiveSync ApplicationData.</summary>
public static class EmailData
{
    /// <summary>Formats a time the way ActiveSync email and contact fields expect.</summary>
    public static string Date(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Parses a stored message, falling back to plain text if it is malformed.</summary>
    public static MimeMessage Parse(byte[] raw)
    {
        try { return MimeMessage.Load(new MemoryStream(raw)); }
        catch (FormatException)
        {
            return new MimeMessage { Body = new TextPart("plain") { Text = Encoding.UTF8.GetString(raw) } };
        }
    }

    /// <summary>Attachments in a stable order; FileReference indexes into this list.</summary>
    public static List<MimeEntity> Attachments(MimeMessage mime) =>
        mime.BodyParts.Where(p => p is not TextPart || p.IsAttachment).ToList();

    /// <summary>The decoded bytes of an attachment.</summary>
    public static byte[] Content(MimeEntity part)
    {
        using var ms = new MemoryStream();
        if (part is MimePart { Content: not null } leaf) leaf.Content.DecodeTo(ms);
        else if (part is MessagePart { Message: not null } embedded) embedded.Message.WriteCrlf(ms);
        return ms.ToArray();
    }

    /// <summary>The name to show for an attachment.</summary>
    public static string FileName(MimeEntity part, int index) =>
        part.ContentDisposition?.FileName ?? part.ContentType.Name ??
        (part is MessagePart m ? $"{m.Message?.Subject ?? "message"}.eml" : $"attachment{index + 1}");

    /// <summary>The follow-up flag element; empty means not flagged.</summary>
    public static WbxmlNode FlagNode(bool flagged) => flagged
        ? new WbxmlNode("Email:Flag", new WbxmlNode("Email:Status", 2), new WbxmlNode("Email:FlagType", "Flag for follow up"))
        : new WbxmlNode("Email:Flag");

    /// <summary>All fields of a message.</summary>
    public static WbxmlNode ApplicationData(string element, MessageInfo info, byte[] raw, BodyOptions options, bool legacy)
    {
        using var mime = Parse(raw);
        var data = new WbxmlNode(element);
        var to = mime.To.ToString();
        data.Add(new WbxmlNode("Email:To", to));
        if (mime.Cc.Count > 0) data.Add(new WbxmlNode("Email:Cc", mime.Cc.ToString()));
        data.Add(new WbxmlNode("Email:From", mime.From.ToString()),
            new WbxmlNode("Email:Subject", mime.Subject ?? ""));
        if (mime.ReplyTo.Count > 0) data.Add(new WbxmlNode("Email:ReplyTo", mime.ReplyTo.ToString()));
        var topic = ThreadTopic(mime.Subject);
        data.Add(new WbxmlNode("Email:DateReceived", Date(info.Received)),
            new WbxmlNode("Email:DisplayTo", string.Join("; ", mime.To.Select(a => string.IsNullOrEmpty(a.Name) ? a.ToString() : a.Name))),
            new WbxmlNode("Email:ThreadTopic", topic),
            new WbxmlNode("Email:Importance", mime.Importance switch { MessageImportance.High => 2, MessageImportance.Low => 0, _ => 1 }),
            new WbxmlNode("Email:Read", info.Read));

        var attachments = Attachments(mime);
        if (attachments.Count > 0)
            data.Add(new WbxmlNode("AirSyncBase:Attachments", attachments.Select((part, i) =>
            {
                var node = new WbxmlNode("AirSyncBase:Attachment",
                    new WbxmlNode("AirSyncBase:DisplayName", FileName(part, i)),
                    new WbxmlNode("AirSyncBase:FileReference", $"{info.Id}:{i}"),
                    new WbxmlNode("AirSyncBase:Method", part is MessagePart ? 5 : 1),
                    new WbxmlNode("AirSyncBase:EstimatedDataSize", Content(part).Length));
                if (part.ContentId is { Length: > 0 } cid) node.Add(new WbxmlNode("AirSyncBase:ContentId", cid));
                if (part.ContentDisposition?.Disposition == ContentDisposition.Inline && part.ContentId is not null)
                    node.Add(new WbxmlNode("AirSyncBase:IsInline", true));
                return node;
            })));

        data.Add(Body(mime, raw, options));
        // Invitations, cancellations and answers are marked so that devices offer the right actions.
        var invite = Calendaring.MeetingCalendar.Read(mime);
        var messageClass = invite?.Method switch
        {
            "REQUEST" => "IPM.Schedule.Meeting.Request",
            "CANCEL" => "IPM.Schedule.Meeting.Canceled",
            "REPLY" => "IPM.Schedule.Meeting.Resp." + invite.Attendees.FirstOrDefault()?.Status switch
            {
                "ACCEPTED" => "Pos", "DECLINED" => "Neg", _ => "Tent"
            },
            _ => "IPM.Note"
        };
        if (invite?.Method == "REQUEST") data.Add(MeetingRequest(invite, legacy));
        data.Add(new WbxmlNode("Email:MessageClass", messageClass),
            new WbxmlNode("Email:InternetCPID", 65001),
            FlagNode(info.Flagged),
            new WbxmlNode("Email:ContentClass", messageClass == "IPM.Note" ? "urn:content-classes:message" : "urn:content-classes:calendarmessage"),
            new WbxmlNode("AirSyncBase:NativeBodyType", mime.HtmlBody is null ? 1 : 2));
        if (!legacy)
        {
            var index = new byte[5];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(1), (uint)(info.ReceivedTicks >> 24));
            index[0] = 1;
            data.Add(new WbxmlNode("Email2:ConversationId", MD5.HashData(Encoding.UTF8.GetBytes(topic.ToLowerInvariant()))),
                new WbxmlNode("Email2:ConversationIndex", index));
        }
        return data;
    }

    private static WbxmlNode MeetingRequest(Calendaring.Invite invite, bool legacy)
    {
        var node = new WbxmlNode("Email:MeetingRequest",
            new WbxmlNode("Email:AllDayEvent", invite.AllDay),
            new WbxmlNode("Email:StartTime", Date(invite.Start)),
            new WbxmlNode("Email:DtStamp", Date(DateTime.UtcNow)),
            new WbxmlNode("Email:EndTime", Date(invite.End)),
            new WbxmlNode("Email:InstanceType", invite.Rule is null ? 0 : 1),
            new WbxmlNode("Email:Location", invite.Location),
            new WbxmlNode("Email:Organizer", invite.OrganizerName.Length > 0
                ? new MailboxAddress(invite.OrganizerName, invite.Organizer).ToString() : invite.Organizer),
            new WbxmlNode("Email:ResponseRequested", 1),
            new WbxmlNode("Email:Sensitivity", 0),
            new WbxmlNode("Email:BusyStatus", 2),
            new WbxmlNode("Email:TimeZone", Admin.PimForms.TimeZoneBlob(invite.AllDay ? TimeZoneInfo.Utc : invite.Zone, invite.Start.Year)),
            new WbxmlNode("Email:GlobalObjId", Convert.ToBase64String(Calendaring.MeetingCalendar.GlobalObjectId(invite.Uid))));
        if (!legacy) node.Add(new WbxmlNode("Email2:MeetingMessageType", 1));
        return node;
    }

    private static string ThreadTopic(string? subject)
    {
        var s = (subject ?? "").Trim();
        while (true)
        {
            var prefix = new[] { "re:", "fw:", "fwd:" }.FirstOrDefault(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (prefix is null) return s;
            s = s[prefix.Length..].TrimStart();
        }
    }

    /// <summary>The body in the format best matching the device's preferences, truncated as requested.</summary>
    public static WbxmlNode Body(MimeMessage mime, byte[] raw, BodyOptions options)
    {
        BodyPreference? Find(int type) => options.Preferences.FirstOrDefault(p => p.Type == type);

        var preference = (options.MimeSupport == 2 ? Find(4) : null)
                         ?? (mime.HtmlBody is not null ? Find(2) : null)
                         ?? Find(1) ?? Find(2) ?? new BodyPreference(1, null, false);
        var text = preference.Type switch
        {
            4 => Encoding.UTF8.GetString(raw),
            2 => mime.HtmlBody ?? $"<html><body><pre>{WebUtility.HtmlEncode(mime.TextBody ?? "")}</pre></body></html>",
            _ => mime.TextBody ?? HtmlToText(mime.HtmlBody ?? "")
        };
        var bytes = Encoding.UTF8.GetBytes(text.Replace("\0", ""));
        var truncated = preference.TruncationSize is { } limit && bytes.Length > limit;
        var body = new WbxmlNode("AirSyncBase:Body",
            new WbxmlNode("AirSyncBase:Type", preference.Type),
            new WbxmlNode("AirSyncBase:EstimatedDataSize", bytes.Length));
        if (truncated) body.Add(new WbxmlNode("AirSyncBase:Truncated", true));
        if (!(truncated && preference.AllOrNone))
        {
            var length = truncated ? preference.TruncationSize!.Value : bytes.Length;
            while (truncated && length > 0 && (bytes[length] & 0xC0) == 0x80) length--; // do not split a UTF-8 character
            body.Add(new WbxmlNode("AirSyncBase:Data", Encoding.UTF8.GetString(bytes, 0, length)));
        }
        return body;
    }

    internal static string HtmlToText(string html)
    {
        var text = new StringBuilder();
        var tag = false;
        foreach (var c in html)
        {
            if (c == '<') tag = true;
            else if (c == '>') tag = false;
            else if (!tag) text.Append(c);
        }
        return WebUtility.HtmlDecode(text.ToString()).Trim();
    }
}
