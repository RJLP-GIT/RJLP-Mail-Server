using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Calendaring;

/// <summary>A user's answer to an invitation, with the values ActiveSync uses.</summary>
public enum MeetingAnswer
{
    /// <summary>Will attend.</summary>
    Accept = 1,
    /// <summary>Might attend.</summary>
    Tentative = 2,
    /// <summary>Will not attend.</summary>
    Decline = 3
}

/// <summary>Converts between invitations and stored calendar items, and applies incoming meeting mail.</summary>
public static class MeetingCalendar
{
    private const string Time = "yyyyMMdd'T'HHmmss'Z'";

    private static string Format(DateTime utc) => utc.ToString(Time, CultureInfo.InvariantCulture);

    /// <summary>The invitation carried by a message, or null.</summary>
    public static Invite? Read(MimeMessage mime)
    {
        var part = mime.BodyParts.OfType<MimePart>().FirstOrDefault(p =>
            p.ContentType.IsMimeType("text", "calendar") || p.ContentType.IsMimeType("application", "ics"));
        if (part?.Content is null) return null;
        var bytes = EmailData.Content(part);
        return bytes.Length > 200_000 ? null : ICalendar.Parse(Encoding.UTF8.GetString(bytes));
    }

    private static string? Field(List<WbxmlNode> fields, string name) => fields.FirstOrDefault(f => f.Name == "Calendar:" + name)?.Value;

    /// <summary>Finds the user's calendar entry for a meeting.</summary>
    public static (PimItem Item, List<WbxmlNode> Fields)? Find(MailStore store, long userId, string uid)
    {
        foreach (var folder in store.Folders(userId).Where(f => FolderType.KindOf(f.Type) == FolderKind.Calendar))
            foreach (var item in store.Items(userId, folder.Id))
            {
                var fields = PimData.Parse(item.Data);
                if (string.Equals(Field(fields, "UID"), uid, StringComparison.OrdinalIgnoreCase)) return (item, fields);
            }
        return null;
    }

    /// <summary>
    /// A meeting a client is about to store may be in the folder already: the server adds an invitation when it
    /// arrives, and accepting it in Outlook or on a phone writes it again. The client's copy is the one it knows
    /// about, so the earlier one is removed, after what only it had is carried over. Appointments without other
    /// people are left alone, as copies of them are meant to be separate.
    /// </summary>
    public static void Supersede(MailStore store, long ownerId, long folderId, List<WbxmlNode> created, long except = 0)
    {
        if (Field(created, "UID") is not { Length: > 0 } uid) return;
        static bool Meeting(List<WbxmlNode> fields) => fields.Any(f => f.Name == "Calendar:Attendees" && f.Children.Count > 0) ||
            !string.IsNullOrEmpty(Field(fields, "OrganizerEmail"));
        foreach (var item in store.Items(ownerId, folderId).Where(i => i.Id != except))
        {
            var fields = PimData.Parse(item.Data);
            if (!string.Equals(Field(fields, "UID"), uid, StringComparison.OrdinalIgnoreCase) || !Meeting(fields) && !Meeting(created)) continue;
            foreach (var keep in fields.Where(f => f.Name is "Calendar:OrganizerEmail" or "Calendar:OrganizerName" or
                         "Calendar:Attendees" or "Calendar:MeetingStatus" or "Calendar:ResponseType"))
                if (!created.Any(c => c.Name == keep.Name)) created.Add(keep);
            store.DeleteItem(ownerId, item.Id);
        }
    }

    private static int AttendeeStatus(string partStat) => partStat switch { "ACCEPTED" => 3, "DECLINED" => 4, "TENTATIVE" => 2, _ => 5 };

    /// <summary>The calendar fields of a meeting the user was invited to.</summary>
    public static List<WbxmlNode> Fields(Invite e)
    {
        static WbxmlNode C(string name, object value) => new("Calendar:" + name, value);
        var zone = e.AllDay ? TimeZoneInfo.Utc : e.Zone;
        var fields = new List<WbxmlNode>
        {
            C("Timezone", PimForms.TimeZoneBlob(zone, e.Start.Year)), C("DtStamp", Format(DateTime.UtcNow)),
            C("StartTime", Format(e.Start)), C("EndTime", Format(e.End)), C("Subject", e.Subject),
            C("UID", e.Uid), C("AllDayEvent", e.AllDay), C("Sensitivity", 0), C("BusyStatus", 1), C("Reminder", 15),
            C("OrganizerEmail", e.Organizer), C("OrganizerName", e.OrganizerName.Length > 0 ? e.OrganizerName : e.Organizer),
            C("MeetingStatus", 3), C("ResponseRequested", 1), C("ResponseType", 5)
        };
        if (e.Location.Length > 0) fields.Add(C("Location", e.Location));
        if (e.Attendees.Count > 0)
            fields.Add(new WbxmlNode("Calendar:Attendees", e.Attendees.Select(a => new WbxmlNode("Calendar:Attendee",
                C("Email", a.Email), C("Name", a.Name.Length > 0 ? a.Name : a.Email), C("AttendeeStatus", AttendeeStatus(a.Status)),
                C("AttendeeType", a.Required ? 1 : 2)))));
        if (e.Rule is { } r)
        {
            var type = r.Frequency switch
            {
                "DAILY" => 0, "WEEKLY" => 1, "MONTHLY" => r.Week > 0 ? 3 : 2, _ => r.Week > 0 ? 6 : 5
            };
            var local = TimeZoneInfo.ConvertTimeFromUtc(e.Start, zone);
            var rule = new WbxmlNode("Calendar:Recurrence", C("Type", type), C("Interval", r.Interval));
            if (type is 1 or 3 or 6) rule.Add(C("DayOfWeek", r.Weekdays != 0 ? r.Weekdays : 1 << (int)local.DayOfWeek));
            if (type is 3 or 6) rule.Add(C("WeekOfMonth", r.Week));
            if (type is 2 or 5) rule.Add(C("DayOfMonth", r.Day > 0 ? r.Day : local.Day));
            if (type is 5 or 6) rule.Add(C("MonthOfYear", r.Month > 0 ? r.Month : local.Month));
            if (r.Count > 0) rule.Add(C("Occurrences", r.Count));
            else if (r.Until is { } until) rule.Add(C("Until", Format(until)));
            fields.Add(rule);
        }
        if (e.Description.Length > 0) fields.Add(PimData.Body(e.Description));
        return fields;
    }

    /// <summary>The invitation describing a stored event.</summary>
    public static Invite FromFields(List<WbxmlNode> fields, string method)
    {
        DateTime Parse(string name) => DateTime.TryParseExact(Field(fields, name), Time, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : DateTime.UnixEpoch;
        var allDay = Field(fields, "AllDayEvent") == "1";
        var (start, end) = (Parse("StartTime"), Parse("EndTime"));
        if (allDay) (start, end) = (start.AddHours(12).Date, end.AddHours(12).Date);

        Repeat? repeat = null;
        if (fields.FirstOrDefault(f => f.Name == "Calendar:Recurrence") is { } r)
        {
            var type = r.Int("Calendar:Type");
            DateTime? until = DateTime.TryParseExact(r.Str("Calendar:Until"), Time, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var u) ? u : null;
            repeat = new Repeat(type switch { 0 => "DAILY", 1 => "WEEKLY", 2 or 3 => "MONTHLY", _ => "YEARLY" },
                r.Int("Calendar:Interval", 1), r.Int("Calendar:DayOfWeek"), r.Int("Calendar:DayOfMonth"),
                r.Int("Calendar:WeekOfMonth"), r.Int("Calendar:MonthOfYear"), r.Int("Calendar:Occurrences"), until);
        }
        var attendees = fields.FirstOrDefault(f => f.Name == "Calendar:Attendees")?.All("Calendar:Attendee").Select(a =>
            new Attendee(a.Str("Calendar:Email") ?? "", a.Str("Calendar:Name") ?? "",
                a.Int("Calendar:AttendeeStatus") switch { 3 => "ACCEPTED", 4 => "DECLINED", 2 => "TENTATIVE", _ => "NEEDS-ACTION" },
                a.Int("Calendar:AttendeeType", 1) != 2)).Where(a => a.Email.Contains('@')).ToList() ?? [];
        return new Invite
        {
            Method = method, Uid = Field(fields, "UID") ?? "", Subject = Field(fields, "Subject") ?? "",
            Location = Field(fields, "Location") ?? "", Description = PimData.Notes(fields), Start = start, End = end, AllDay = allDay,
            Organizer = Field(fields, "OrganizerEmail") ?? "", OrganizerName = Field(fields, "OrganizerName") ?? "",
            Attendees = attendees, Rule = repeat,
            Sequence = (int)Math.Clamp((DateTime.UtcNow - new DateTime(2025, 1, 1)).TotalMinutes, 0, int.MaxValue)
        };
    }

    /// <summary>
    /// Applies an invitation, cancellation or reply that arrived by mail. Anyone can write to a mailbox, so only
    /// the organizer may change or cancel a meeting, and only an invitee may answer for themselves.
    /// </summary>
    public static void Incoming(MailStore store, User user, MimeMessage mime)
    {
        if (Read(mime) is not { } invite) return;
        var from = mime.From.Mailboxes.FirstOrDefault()?.Address ?? "";
        var existing = Find(store, user.Id, invite.Uid);
        bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        var mine = store.FindRecipient(invite.Organizer)?.Id == user.Id;

        if (invite.Method == "REQUEST" && !mine && invite.Organizer.Contains('@'))
        {
            if (existing is not { } found)
                store.AddItem(user.Id, store.FolderOfType(user.Id, FolderType.Calendar).Id, PimData.Serialize(Fields(invite)));
            else if (Same(Field(found.Fields, "OrganizerEmail") ?? "", from))
                store.UpdateItem(user.Id, found.Item.Id, PimData.Serialize(Fields(invite)));
        }
        else if (invite.Method == "CANCEL" && existing is { } cancelled && Same(Field(cancelled.Fields, "OrganizerEmail") ?? "", from))
            store.DeleteItem(user.Id, cancelled.Item.Id);
        else if (invite.Method == "REPLY" && existing is { } meeting &&
                 invite.Attendees.FirstOrDefault(a => Same(a.Email, from)) is { } reply &&
                 meeting.Fields.FirstOrDefault(f => f.Name == "Calendar:Attendees") is { } attendees)
        {
            foreach (var node in attendees.Children.Where(a => Same(a.Str("Calendar:Email") ?? "", from)))
            {
                node.Children.RemoveAll(c => c.Name == "Calendar:AttendeeStatus");
                node.Add(new WbxmlNode("Calendar:AttendeeStatus", AttendeeStatus(reply.Status)));
            }
            store.UpdateItem(user.Id, meeting.Item.Id, PimData.Serialize(meeting.Fields));
        }
    }

    /// <summary>The identifier Outlook-style clients use to match a request with a calendar entry.</summary>
    public static byte[] GlobalObjectId(string uid)
    {
        // A meeting that began in Outlook already has its identifier, written out as the UID.
        if (uid.Length is >= 80 and <= 2048 && uid.Length % 2 == 0 && uid.All(char.IsAsciiHexDigit) &&
            uid.StartsWith("040000008200E00074C5B7101A82E008", StringComparison.OrdinalIgnoreCase))
            return Convert.FromHexString(uid);
        byte[] data = [.. "vCal-Uid\u0001\0\0\0"u8, .. Encoding.UTF8.GetBytes(uid), 0];
        var result = new byte[40 + data.Length];
        Convert.FromHexString("040000008200E00074C5B7101A82E008").CopyTo(result, 0);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(36), data.Length);
        data.CopyTo(result, 40);
        return result;
    }
}

/// <summary>Answering invitations and sending them.</summary>
public sealed class Meetings(MailStore store, Delivery delivery)
{
    /// <summary>A message carrying a meeting, readable by calendar programs.</summary>
    internal static byte[] Compose(User from, IEnumerable<string> to, string subject, string text, Invite invite)
    {
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress(from.DisplayName, from.Email));
        foreach (var address in to)
            if (MailboxAddress.TryParse(address, out var parsed)) message.To.Add(parsed);
        message.Subject = subject;
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(from.Email));
        var calendar = new TextPart("calendar");
        calendar.SetText(Encoding.UTF8, ICalendar.Write(invite));
        calendar.ContentType.Parameters["method"] = invite.Method;
        message.Body = new Multipart("alternative") { new TextPart("plain") { Text = text }, calendar };
        using var ms = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Records an answer in the calendar (a declined meeting is removed) and, if <paramref name="notify"/>,
    /// tells the organizer. Returns the calendar item id, or null if it was removed.
    /// </summary>
    public long? Respond(User user, PimItem item, MeetingAnswer answer, bool notify, string? comment = null)
    {
        var fields = PimData.Parse(item.Data);
        var invite = MeetingCalendar.FromFields(fields, "REPLY");
        var status = answer switch { MeetingAnswer.Accept => "ACCEPTED", MeetingAnswer.Tentative => "TENTATIVE", _ => "DECLINED" };

        if (notify && invite.Organizer.Contains('@') && store.FindRecipient(invite.Organizer)?.Id != user.Id)
        {
            var word = answer switch { MeetingAnswer.Accept => "Accepted", MeetingAnswer.Tentative => "Tentative", _ => "Declined" };
            var reply = invite with { Attendees = [new Attendee(user.Email, user.DisplayName, status)] };
            var raw = Compose(user, [invite.Organizer], $"{word}: {invite.Subject}",
                $"{user.DisplayName} has {status.ToLowerInvariant()} \"{invite.Subject}\".\r\n{comment}", reply);
            try
            {
                delivery.Route(user.Email, [invite.Organizer], raw, user);
                store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Sent).Id, raw, read: true);
            }
            catch (MailRefusedException) { /* the calendar is still updated; the organizer is not told */ }
        }

        if (answer == MeetingAnswer.Decline)
        {
            store.DeleteItem(item.UserId, item.Id);
            return null;
        }
        fields.RemoveAll(f => f.Name is "Calendar:BusyStatus" or "Calendar:ResponseType" or "Calendar:AppointmentReplyTime");
        fields.Add(new WbxmlNode("Calendar:BusyStatus", answer == MeetingAnswer.Accept ? 2 : 1));
        fields.Add(new WbxmlNode("Calendar:ResponseType", answer == MeetingAnswer.Accept ? 3 : 2));
        fields.Add(new WbxmlNode("Calendar:AppointmentReplyTime", DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)));
        store.UpdateItem(item.UserId, item.Id, PimData.Serialize(fields));
        return item.Id;
    }

    /// <summary>
    /// Sends invitations (or cancellations) for an event this user organizes. Used where the client leaves that
    /// to the server: ActiveSync 16 and the web pages.
    /// </summary>
    public bool Invite(User organizer, List<WbxmlNode> fields, bool cancel = false)
    {
        var invite = MeetingCalendar.FromFields(fields, cancel ? "CANCEL" : "REQUEST");
        var others = invite.Attendees.Where(a => store.FindRecipient(a.Email)?.Id != organizer.Id).ToList();
        if (others.Count == 0 || invite.Uid.Length == 0 ||
            invite.Organizer.Length > 0 && store.FindRecipient(invite.Organizer)?.Id != organizer.Id) return false;
        invite = invite with { Organizer = organizer.Email, OrganizerName = organizer.DisplayName };
        var raw = Compose(organizer, others.Select(a => a.Email), (cancel ? "Canceled: " : "") + invite.Subject,
            $"{invite.Subject}\r\n{(invite.AllDay ? invite.Start.ToString("D", CultureInfo.InvariantCulture) : store.LocalTime(organizer.Id, invite.Start))}\r\n{invite.Location}\r\n\r\n{invite.Description}", invite);
        try { delivery.Route(organizer.Email, others.Select(a => a.Email), raw, organizer); }
        catch (MailRefusedException) { return false; /* logged by Delivery; the event is saved either way */ }
        return true;
    }
}
