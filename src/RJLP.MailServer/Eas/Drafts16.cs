using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Eas;

/// <summary>Drafts written on an ActiveSync 16 device, which arrive as fields rather than as a message.</summary>
public static class Drafts16
{
    /// <summary>Builds the message from an existing draft (or nothing) and the device's fields.</summary>
    public static (byte[] Raw, List<(string ClientId, int Index)> Added) Build(User user, byte[]? existing, WbxmlNode? data)
    {
        using var message = existing is null ? new MimeMessage() : EmailData.Parse(existing);
        if (existing is null)
        {
            message.From.Add(new MailboxAddress(user.DisplayName, user.Email));
            message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(user.Email));
            message.Subject = "";
        }
        foreach (var (name, list) in new[] { ("Email:To", message.To), ("Email:Cc", message.Cc), ("Email2:Bcc", message.Bcc) })
            if (data?.Str(name) is { } text)
            {
                list.Clear();
                if (InternetAddressList.TryParse(text, out var parsed)) list.AddRange(parsed);
            }
        if (data?.Str("Email:Subject") is { } subject) message.Subject = subject;
        if (data?.Str("Email:Importance") is { } importance)
            message.Importance = importance == "2" ? MessageImportance.High : importance == "0" ? MessageImportance.Low : MessageImportance.Normal;

        var bodyNode = data?.Child("AirSyncBase:Body");
        var html = bodyNode is null ? message.HtmlBody is not null : bodyNode.Str("AirSyncBase:Type") == "2";
        var content = bodyNode?.Str("AirSyncBase:Data") ?? (html ? message.HtmlBody : message.TextBody) ?? "";
        var attachments = existing is null ? [] : EmailData.Attachments(message);
        var changes = data?.Child("AirSyncBase:Attachments")?.Children ?? [];

        // Indexes refer to the draft as the device last saw it.
        var removed = changes.Where(c => c.Name == "AirSyncBase:Delete")
            .Select(c => int.TryParse(c.Str("AirSyncBase:FileReference")?.Split(':').Last(), out var i) ? i : -1).ToHashSet();
        var kept = attachments.Where((_, i) => !removed.Contains(i)).ToList();
        var added = new List<(string, int)>();
        foreach (var add in changes.Where(c => c.Name == "AirSyncBase:Add"))
        {
            var file = add.Child("AirSyncBase:Content");
            var bytes = file?.Opaque ?? Encoding.UTF8.GetBytes(file?.Text ?? "");
            var type = ContentType.TryParse(add.Str("AirSyncBase:ContentType") ?? "", out var parsed) ? parsed : new ContentType("application", "octet-stream");
            added.Add((add.Str("AirSyncBase:ClientId") ?? "", kept.Count));
            kept.Add(new MimePart(type)
            {
                Content = new MimeContent(new MemoryStream(bytes)),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = add.Str("AirSyncBase:DisplayName") ?? "attachment"
            });
        }

        MimeEntity body = new TextPart(html ? "html" : "plain") { Text = content };
        if (kept.Count > 0)
        {
            var mixed = new Multipart("mixed") { body };
            foreach (var part in kept) mixed.Add(part);
            body = mixed;
        }
        message.Body = body;
        message.Date = DateTimeOffset.UtcNow;
        using var ms = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, ms);
        return (ms.ToArray(), added);
    }
}
