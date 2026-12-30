using System.Globalization;
using System.Text;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Mapi;

/// <summary>Sets of named properties (MS-OXPROPS 1.3.2).</summary>
public static class PropSet
{
    public static readonly Guid Appointment = new("00062002-0000-0000-c000-000000000046");
    public static readonly Guid Task = new("00062003-0000-0000-c000-000000000046");
    public static readonly Guid Address = new("00062004-0000-0000-c000-000000000046");
    public static readonly Guid Common = new("00062008-0000-0000-c000-000000000046");
    public static readonly Guid Meeting = new("6ed8da90-450b-101b-98da-00aa003f1305");
    public static readonly Guid PublicStrings = new("00020329-0000-0000-c000-000000000046");
}

/// <summary>
/// Appointments, contacts, tasks and notes. They are stored as ActiveSync describes them; this turns those
/// fields into the properties Outlook expects, and what Outlook writes back into fields. Fields Outlook does
/// not know are left as they were.
/// </summary>
public static class MapiItem
{
    private const string Stamp = "yyyyMMdd'T'HHmmss'Z'";
    private const string Long = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    // Contact fields that are one string property each.
    private static readonly (string Field, int Id)[] ContactFields =
    [
        ("FirstName", 0x3A06), ("LastName", 0x3A11), ("MiddleName", 0x3A44), ("Title", 0x3A45), ("Suffix", 0x3A05),
        ("CompanyName", 0x3A16), ("Department", 0x3A18), ("JobTitle", 0x3A17), ("WebPage", 0x3A51),
        ("MobilePhoneNumber", 0x3A1C), ("BusinessPhoneNumber", 0x3A08), ("Business2PhoneNumber", 0x3A1B),
        ("HomePhoneNumber", 0x3A09), ("Home2PhoneNumber", 0x3A2F), ("BusinessFaxNumber", 0x3A24),
        ("HomeFaxNumber", 0x3A25), ("PagerNumber", 0x3A21),
        ("HomeAddressStreet", 0x3A5D), ("HomeAddressCity", 0x3A59), ("HomeAddressState", 0x3A5C),
        ("HomeAddressPostalCode", 0x3A5B), ("HomeAddressCountry", 0x3A5A),
        ("OtherAddressStreet", 0x3A63), ("OtherAddressCity", 0x3A5F), ("OtherAddressState", 0x3A62),
        ("OtherAddressPostalCode", 0x3A61), ("OtherAddressCountry", 0x3A60)
    ];

    // The business address is a set of named properties.
    private static readonly (string Field, uint Lid)[] WorkAddress =
    [
        ("BusinessAddressStreet", 0x8045), ("BusinessAddressCity", 0x8046), ("BusinessAddressState", 0x8047),
        ("BusinessAddressPostalCode", 0x8048), ("BusinessAddressCountry", 0x8049)
    ];

    private static DateTime? Time(string? text) => DateTime.TryParseExact(text, [Stamp, Long], CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    public static string Title(FolderKind kind, List<WbxmlNode> fields) => Value(fields, kind switch
    {
        FolderKind.Calendar => "Calendar:Subject",
        FolderKind.Tasks => "Tasks:Subject",
        FolderKind.Notes => "Notes:Subject",
        _ => "Contacts:FileAs"
    }) ?? "";

    private static string? Value(List<WbxmlNode> fields, string name) => fields.FirstOrDefault(f => f.Name == name)?.Value;

    // The field prefix of each kind of item.
    private static string Prefix(FolderKind kind) => kind switch
    {
        FolderKind.Calendar => "Calendar", FolderKind.Contacts => "Contacts", FolderKind.Tasks => "Tasks", _ => "Notes"
    };

    private const string ExceptionClass = "IPM.OLE.CLASS.{00061055-0000-0000-C000-000000000046}";
    private const int MaxPictureBytes = 1024 * 1024;

    /// <summary>The attachments an item has in Outlook: a contact's picture, a series' changed occurrences.</summary>
    public static void Attach(MapiMailbox mailbox, MapiMessage message, FolderKind kind, List<WbxmlNode> fields)
    {
        if (kind == FolderKind.Contacts && Value(fields, "Contacts:Picture") is { Length: > 0 } picture)
        {
            var data = new byte[picture.Length * 3 / 4 + 4];
            if (!Convert.TryFromBase64String(picture, data, out var length)) return;
            var photo = new MapiAttachment(0);
            var p = photo.Properties;
            p[Pid.AttachMethod] = 1;
            p[Pid.AttachData] = data[..length];
            foreach (var name in new[] { Pid.AttachLongFilename, Pid.AttachFilename, Pid.DisplayName }) p[name] = "ContactPicture.jpg";
            p[Pid.AttachExtension] = ".jpg";
            p[Pid.AttachMimeTag] = "image/jpeg";
            p[Pid.RenderingPosition] = -1;
            p[Pid.ContactPhoto] = true;
            message.Attachments.Add(photo);
        }
        if (kind != FolderKind.Calendar || fields.FirstOrDefault(f => f.Name == "Calendar:Exceptions") is not { } exceptions) return;

        var first = Time(Value(fields, "Calendar:StartTime")) ?? DateTime.UnixEpoch;
        var length0 = (Time(Value(fields, "Calendar:EndTime")) ?? first) - first;
        var zone = ZoneOf(fields, first);
        DateTime Local(DateTime utc) => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone), DateTimeKind.Utc);
        foreach (var node in exceptions.Children.Where(e => e.Str("Calendar:Deleted") != "1").Take(500))
        {
            if (Time(node.Str("Calendar:ExceptionStartTime")) is not { } original) continue;
            var start = Time(node.Str("Calendar:StartTime")) ?? original;
            var end = Time(node.Str("Calendar:EndTime")) ?? start + length0;
            string Either(string name) => node.Str("Calendar:" + name) ?? Value(fields, "Calendar:" + name) ?? "";
            var bag = new PropertyBag
            {
                [Pid.MessageClass] = ExceptionClass,
                [Pid.Subject] = Either("Subject"),
                [Pid.NormalizedSubject] = Either("Subject"),
                [Pid.ObjectType] = 5,
                [Pid.MessageFlags] = 0x1
            };
            void Named(Guid set, uint lid, object value) => bag[mailbox.Named(set, lid)] = value;
            Named(PropSet.Appointment, 0x820D, start);
            Named(PropSet.Appointment, 0x820E, end);
            Named(PropSet.Common, 0x8516, start);
            Named(PropSet.Common, 0x8517, end);
            bag[0x0060] = start;
            bag[0x0061] = end;
            Named(PropSet.Appointment, 0x8228, original);
            Named(PropSet.Appointment, 0x8208, Either("Location"));
            Named(PropSet.Appointment, 0x8215, Either("AllDayEvent") == "1");
            Named(PropSet.Appointment, 0x8205, int.TryParse(Either("BusyStatus"), out var busy) ? busy : 2);
            var reminder = int.TryParse(Either("Reminder"), out var minutes) && minutes >= 0;
            Named(PropSet.Common, 0x8503, reminder);
            if (reminder) Named(PropSet.Common, 0x8501, minutes);
            var notes = node.Child("AirSyncBase:Body")?.Str("AirSyncBase:Data");
            Named(PropSet.Appointment, 0x8206, notes is not null);
            if (notes is not null) bag[Pid.Body] = notes;

            var attachment = new MapiAttachment(message.Attachments.Count);
            var p = attachment.Properties;
            p[Pid.AttachMethod] = MapiAttachment.EmbeddedMethod;
            p[Pid.AttachmentHidden] = true;
            p[Pid.AttachmentFlags] = 2;
            p[Pid.ExceptionStartTime] = Local(start);
            p[Pid.ExceptionEndTime] = Local(end);
            p[Pid.ExceptionReplaceTime] = original;
            p[Pid.DisplayName] = Either("Subject");
            p[Pid.RenderingPosition] = -1;
            p[Pid.AttachFlags] = 0;
            attachment.Embedded = message.Embed(bag);
            attachment.Embedded.Recipients.AddRange(message.Recipients);
            message.Attachments.Add(attachment);
        }
    }

    // What Outlook keeps in a changed occurrence that the repeat rule cannot carry.
    private static void ReadExceptions(MapiMailbox mailbox, List<WbxmlNode> fields, List<WbxmlNode> before,
        List<MapiAttachment>? attachments)
    {
        if (fields.FirstOrDefault(f => f.Name == "Calendar:Exceptions") is not { } exceptions) return;
        // Details the rule does not hold at all are carried over from what was stored.
        foreach (var node in exceptions.Children)
        {
            var old = before.FirstOrDefault(f => f.Name == "Calendar:Exceptions")?.Children
                .FirstOrDefault(e => e.Str("Calendar:ExceptionStartTime") == node.Str("Calendar:ExceptionStartTime"));
            if (old is null || node.Str("Calendar:Deleted") == "1") continue;
            foreach (var name in new[] { "AirSyncBase:Body", "Calendar:Categories", "Calendar:Attendees", "Calendar:MeetingStatus", "Calendar:Sensitivity" })
                if (!node.Has(name) && old.Child(name) is { } kept) node.Add(kept);
        }

        foreach (var attachment in attachments ?? [])
        {
            if (attachment.Embedded is not { } held || attachment.Get(Pid.AttachmentFlags) is not int flags || (flags & 2) == 0) continue;
            if ((attachment.Get(Pid.ExceptionReplaceTime) as DateTime? ??
                 held.Get(mailbox.Named(PropSet.Appointment, 0x8228)) as DateTime?) is not { } original) continue;
            var node = exceptions.Children.FirstOrDefault(e => e.Str("Calendar:Deleted") != "1" &&
                Time(e.Str("Calendar:ExceptionStartTime")) is { } at && Math.Abs((at - original).TotalHours) < 12);
            if (node is null) continue;
            void Put(string name, object value)
            {
                node.Children.RemoveAll(c => c.Name == name);
                node.Add(value is WbxmlNode child ? child : new WbxmlNode(name, value));
            }
            object? N(Guid set, uint lid) => held.Get(mailbox.Named(set, lid));
            if ((held.Get(Pid.Subject) as string ?? held.Get(Pid.NormalizedSubject) as string) is { Length: > 0 } subject &&
                subject != Value(fields, "Calendar:Subject")) Put("Calendar:Subject", subject);
            if (N(PropSet.Appointment, 0x8208) is string location && location != (Value(fields, "Calendar:Location") ?? ""))
                Put("Calendar:Location", location);
            if (N(PropSet.Appointment, 0x8205) is int busy && busy.ToString(CultureInfo.InvariantCulture) != Value(fields, "Calendar:BusyStatus"))
                Put("Calendar:BusyStatus", busy);
            if (N(PropSet.Appointment, 0x8215) is bool allDay && allDay != (Value(fields, "Calendar:AllDayEvent") == "1"))
                Put("Calendar:AllDayEvent", allDay);
            if (held.Get(Pid.Body) is string notes && notes.TrimEnd('\0') is var text && text.Length > 0 && text != PimData.Notes(fields))
                Put("AirSyncBase:Body", PimData.Body(text));
        }
    }

    private static TimeZoneInfo ZoneOf(List<WbxmlNode> fields, DateTime start) =>
        DavConvert.Zone(Value(fields, "Calendar:Timezone"), start.Year);

    /// <summary>Fills in the properties particular to an item's kind.</summary>
    public static void Fill(PropertyBag bag, MapiMailbox mailbox, FolderKind kind, PimItem item, List<MapiRecipient> recipients)
    {
        var fields = PimData.Parse(item.Data);
        string? F(string name) => Value(fields, name);
        void Named(Guid set, uint lid, object? value) => bag[mailbox.Named(set, lid)] = value;
        var title = Title(kind, fields);
        bag[Pid.Subject] = title;
        bag[Pid.NormalizedSubject] = title;
        bag[Pid.ConversationTopic] = title;
        bag[Pid.Body] = PimData.Notes(fields);
        bag[Pid.NativeBody] = 1;
        bag[Pid.Importance] = 1;
        bag[Pid.Sensitivity] = int.TryParse(F("Calendar:Sensitivity"), out var s) ? s : 0;

        var categories = fields.FirstOrDefault(f => f.Name == Prefix(kind) + ":Categories")?.Children
            .Select(c => c.Value).Where(c => c.Length > 0).ToArray() ?? [];
        if (categories.Length > 0) bag[mailbox.Named(PropSet.PublicStrings, "Keywords")] = categories;

        switch (kind)
        {
            case FolderKind.Calendar:
            {
                bag[Pid.MessageClass] = "IPM.Appointment";
                var start = Time(F("Calendar:StartTime")) ?? DateTime.UnixEpoch;
                var end = Time(F("Calendar:EndTime")) ?? start;
                var zone = ZoneOf(fields, start);
                Named(PropSet.Appointment, 0x820D, start);
                Named(PropSet.Appointment, 0x820E, end);
                Named(PropSet.Common, 0x8516, start);
                Named(PropSet.Common, 0x8517, end);
                bag[0x0060] = start;
                bag[0x0061] = end;
                Named(PropSet.Appointment, 0x8213, (int)(end - start).TotalMinutes);
                Named(PropSet.Appointment, 0x8208, F("Calendar:Location") ?? "");
                Named(PropSet.Appointment, 0x8215, F("Calendar:AllDayEvent") == "1");
                Named(PropSet.Appointment, 0x8205, int.TryParse(F("Calendar:BusyStatus"), out var busy) ? busy : 2);
                Named(PropSet.Common, 0x8506, F("Calendar:Sensitivity") == "2");
                var reminder = int.TryParse(F("Calendar:Reminder"), out var m) && m >= 0;
                Named(PropSet.Common, 0x8503, reminder);
                if (reminder)
                {
                    Named(PropSet.Common, 0x8501, m);
                    Named(PropSet.Common, 0x8502, start);
                    Named(PropSet.Common, 0x8560, start.AddMinutes(-m));
                }
                if (TimeZoneStruct(F("Calendar:Timezone")) is { } tz)
                {
                    Named(PropSet.Appointment, 0x8233, tz);
                    Named(PropSet.Appointment, 0x8234, zone.StandardName);
                }
                var recur = MapiRecurrence.Write(fields, start, end, zone);
                Named(PropSet.Appointment, 0x8223, recur is not null);
                Named(PropSet.Meeting, 0x0005, recur is not null);
                if (recur is not null) Named(PropSet.Appointment, 0x8216, recur);
                if (F("Calendar:UID") is { Length: > 0 } uid)
                {
                    var id = MeetingCalendar.GlobalObjectId(uid);
                    Named(PropSet.Meeting, 0x0003, id);
                    Named(PropSet.Meeting, 0x0023, id);
                }
                var attendees = fields.FirstOrDefault(f => f.Name == "Calendar:Attendees")?.All("Calendar:Attendee") ?? [];
                foreach (var a in attendees)
                    if (a.Str("Calendar:Email") is { Length: > 0 } email)
                        recipients.Add(new(a.Int("Calendar:AttendeeType", 1) == 2 ? 2 : 1, a.Str("Calendar:Name") ?? email, email));
                var organizer = F("Calendar:OrganizerEmail") ?? "";
                var mine = organizer.Length == 0 || organizer.Equals(mailbox.User.Email, StringComparison.OrdinalIgnoreCase);
                var meeting = recipients.Count > 0;
                Named(PropSet.Appointment, 0x8217, !meeting ? 0 : mine ? 1 : 3);
                Named(PropSet.Appointment, 0x8218, !meeting ? 0 : mine ? 1 : F("Calendar:ResponseType") switch { "3" => 3, "2" => 2, "4" => 4, _ => 5 });
                if (meeting)
                {
                    var name = mine ? mailbox.User.DisplayName : F("Calendar:OrganizerName") ?? organizer;
                    var address = mine ? mailbox.User.Email : organizer;
                    bag[Pid.SentRepresentingName] = name;
                    bag[Pid.SentRepresentingEmail] = address;
                    bag[Pid.SentRepresentingAddressType] = "SMTP";
                    bag[Pid.SenderName] = name;
                    bag[Pid.SenderEmail] = address;
                    bag[Pid.SenderAddressType] = "SMTP";
                }
                bag[Pid.IconIndex] = recur is not null ? 0x401 : 0x400;
                break;
            }
            case FolderKind.Tasks:
            {
                bag[Pid.MessageClass] = "IPM.Task";
                var complete = F("Tasks:Complete") == "1";
                Named(PropSet.Task, 0x811C, complete);
                Named(PropSet.Task, 0x8101, complete ? 2 : 0);
                Named(PropSet.Task, 0x8102, complete ? 1.0 : 0.0);
                if (Time(F("Tasks:UtcStartDate") ?? F("Tasks:StartDate")) is { } from) Named(PropSet.Task, 0x8104, from.Date);
                if (Time(F("Tasks:UtcDueDate") ?? F("Tasks:DueDate")) is { } due) Named(PropSet.Task, 0x8105, due.Date);
                if (Time(F("Tasks:DateCompleted")) is { } done) Named(PropSet.Task, 0x810F, done);
                bag[Pid.Importance] = int.TryParse(F("Tasks:Importance"), out var importance) ? importance : 1;
                Named(PropSet.Common, 0x8503, F("Tasks:ReminderSet") == "1");
                if (Time(F("Tasks:ReminderTime")) is { } remind)
                {
                    Named(PropSet.Common, 0x8502, remind);
                    Named(PropSet.Common, 0x8560, remind);
                }
                var repeats = MapiRecurrence.WriteTask(fields);
                Named(PropSet.Task, 0x8126, repeats is not null);
                if (repeats is not null) Named(PropSet.Task, 0x8116, repeats);
                bag[Pid.IconIndex] = repeats is not null ? 0x501 : 0x500;
                break;
            }
            case FolderKind.Contacts:
            {
                bag[Pid.MessageClass] = "IPM.Contact";
                Named(PropSet.Address, 0x8015, F("Contacts:Picture") is { Length: > 0 });
                foreach (var (field, id) in ContactFields)
                    if (F("Contacts:" + field) is { Length: > 0 } text) bag[id] = text;
                foreach (var (field, lid) in WorkAddress)
                    if (F("Contacts:" + field) is { Length: > 0 } text) Named(PropSet.Address, lid, text);
                var full = string.Join(' ', new[] { "FirstName", "MiddleName", "LastName" }
                    .Select(n => F("Contacts:" + n)).Where(t => !string.IsNullOrEmpty(t)));
                var fileAs = title.Length > 0 ? title : full;
                bag[Pid.DisplayName] = full.Length > 0 ? full : fileAs;
                bag[Pid.Subject] = bag.Get(Pid.DisplayName);
                bag[Pid.NormalizedSubject] = bag.Get(Pid.DisplayName);
                Named(PropSet.Address, 0x8005, fileAs);
                for (var i = 0; i < 3; i++)
                {
                    var value = F($"Contacts:Email{i + 1}Address");
                    if (string.IsNullOrEmpty(value)) continue;
                    var address = MailboxAddress.TryParse(value, out var parsed) ? parsed.Address : value;
                    var lid = (uint)(0x8080 + i * 0x10);
                    Named(PropSet.Address, lid, $"{bag.Get(Pid.DisplayName)} ({address})");
                    Named(PropSet.Address, lid + 2, "SMTP");
                    Named(PropSet.Address, lid + 3, address);
                    Named(PropSet.Address, lid + 4, address);
                }
                if (Time(F("Contacts:Birthday")) is { } birthday) bag[0x3A42] = birthday;
                bag[Pid.IconIndex] = 0x200;
                break;
            }
            default:
                bag[Pid.MessageClass] = "IPM.StickyNote";
                bag[Pid.IconIndex] = 0x303;
                break;
        }
    }

    /// <summary>The fields to store for an item Outlook has written.</summary>
    /// <param name="get">A property's value: what Outlook set, or what was there.</param>
    public static List<WbxmlNode> Fields(MapiMailbox mailbox, FolderKind kind, IPropertyObject message,
        List<MapiRecipient> recipients, List<WbxmlNode> existing, List<MapiAttachment>? attachments = null)
    {
        var fields = existing.ToList();
        void Put(string name, object? value)
        {
            fields.RemoveAll(f => f.Name == name);
            if (value is not null && value is not "") fields.Add(new WbxmlNode(name, value));
        }
        object? N(Guid set, uint lid) => message.Get(mailbox.Named(set, lid));
        string Text(int id) => message.Get(id) as string ?? "";
        var subject = Text(Pid.Subject);
        if (subject.Length == 0) subject = Text(Pid.SubjectPrefix) + Text(Pid.NormalizedSubject);
        if (message.Get(Pid.Body) is string notes)
        {
            fields.RemoveAll(f => f.Name == "AirSyncBase:Body");
            if (notes.Length > 0) fields.Add(PimData.Body(notes.TrimEnd('\0')));
        }

        var keywords = message.Get(mailbox.Named(PropSet.PublicStrings, "Keywords")) as string[];
        var list = Prefix(kind) + ":Categories";
        fields.RemoveAll(f => f.Name == list);
        if (keywords is { Length: > 0 })
            fields.Add(new WbxmlNode(list, keywords.Take(100).Select(c => new WbxmlNode(Prefix(kind) + ":Category", c))));

        switch (kind)
        {
            case FolderKind.Calendar:
            {
                var start = N(PropSet.Appointment, 0x820D) as DateTime? ?? N(PropSet.Common, 0x8516) as DateTime?
                    ?? message.Get(0x0060) as DateTime? ?? DateTime.UtcNow;
                var end = N(PropSet.Appointment, 0x820E) as DateTime? ?? N(PropSet.Common, 0x8517) as DateTime?
                    ?? message.Get(0x0061) as DateTime? ?? start.AddMinutes(30);
                Put("Calendar:StartTime", start.ToString(Stamp, CultureInfo.InvariantCulture));
                Put("Calendar:EndTime", end.ToString(Stamp, CultureInfo.InvariantCulture));
                Put("Calendar:Subject", subject);
                Put("Calendar:Location", N(PropSet.Appointment, 0x8208) as string);
                Put("Calendar:AllDayEvent", N(PropSet.Appointment, 0x8215) is true);
                Put("Calendar:BusyStatus", N(PropSet.Appointment, 0x8205) as int? ?? 2);
                Put("Calendar:Sensitivity", message.Get(Pid.Sensitivity) as int? ?? 0);
                Put("Calendar:Reminder", N(PropSet.Common, 0x8503) is true ? N(PropSet.Common, 0x8501) as int? ?? 15 : null);
                Put("Calendar:DtStamp", DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture));
                if (N(PropSet.Appointment, 0x8233) is byte[] { Length: >= 48 } tz) Put("Calendar:Timezone", TimeZoneBlob(tz));
                else if (Value(fields, "Calendar:Timezone") is null)
                    Put("Calendar:Timezone", PimForms.TimeZoneBlob(TimeZoneInfo.Utc, start.Year));
                // Outlook may give a meeting its identifier only as it is sent, after first saving it; the invitation
                // and the calendar must agree, or answers are not matched and the meeting appears twice.
                var outlooks = UidOf(N(PropSet.Meeting, 0x0023) as byte[]);
                if (outlooks is not null) Put("Calendar:UID", outlooks);
                else if (Value(fields, "Calendar:UID") is null) Put("Calendar:UID", Guid.NewGuid().ToString("N"));
                if (N(PropSet.Appointment, 0x8223) is true && N(PropSet.Appointment, 0x8216) is byte[] recur)
                {
                    var held = fields.Where(f => f.Name == "Calendar:Exceptions").ToList();
                    fields.RemoveAll(f => f.Name is "Calendar:Recurrence" or "Calendar:Exceptions");
                    fields.AddRange(MapiRecurrence.Read(recur, ZoneOf(fields, start)));
                    ReadExceptions(mailbox, fields, held, attachments);
                }
                else if (N(PropSet.Appointment, 0x8223) is false)
                    fields.RemoveAll(f => f.Name is "Calendar:Recurrence" or "Calendar:Exceptions");

                var organizedBy = Value(fields, "Calendar:OrganizerEmail");
                var others = recipients.Where(r => !r.Email.Equals(mailbox.User.Email, StringComparison.OrdinalIgnoreCase) &&
                                                   !r.Email.Equals(organizedBy, StringComparison.OrdinalIgnoreCase)).ToList();
                // Accept, Tentative and Decline are recorded by Outlook on the appointment itself.
                if (N(PropSet.Appointment, 0x8218) is int response and (2 or 3 or 4)) Put("Calendar:ResponseType", response);
                var before = fields.FirstOrDefault(f => f.Name == "Calendar:Attendees")?.All("Calendar:Attendee").ToList() ?? [];
                fields.RemoveAll(f => f.Name is "Calendar:Attendees" or "Calendar:MeetingStatus");
                if (others.Count > 0)
                {
                    fields.Add(new WbxmlNode("Calendar:Attendees", others.Select(r =>
                        before.FirstOrDefault(a => string.Equals(a.Str("Calendar:Email"), r.Email, StringComparison.OrdinalIgnoreCase)) ??
                        new WbxmlNode("Calendar:Attendee", new WbxmlNode("Calendar:Email", r.Email),
                            new WbxmlNode("Calendar:Name", r.Name), new WbxmlNode("Calendar:AttendeeType", r.Type == 2 ? 2 : 1)))));
                    if (Value(fields, "Calendar:OrganizerEmail") is null)
                    {
                        Put("Calendar:OrganizerEmail", mailbox.User.Email);
                        Put("Calendar:OrganizerName", mailbox.User.DisplayName);
                    }
                    var mine = Value(fields, "Calendar:OrganizerEmail")!.Equals(mailbox.User.Email, StringComparison.OrdinalIgnoreCase);
                    Put("Calendar:MeetingStatus", mine ? 1 : 3);
                }
                break;
            }
            case FolderKind.Tasks:
            {
                Put("Tasks:Subject", subject);
                var complete = N(PropSet.Task, 0x811C) is true || N(PropSet.Task, 0x8101) is 2;
                Put("Tasks:Complete", complete);
                Put("Tasks:DateCompleted", complete
                    ? (N(PropSet.Task, 0x810F) as DateTime? ?? DateTime.UtcNow).ToString(Long, CultureInfo.InvariantCulture) : null);
                foreach (var (name, lid) in new[] { ("StartDate", 0x8104u), ("DueDate", 0x8105u) })
                {
                    var date = (N(PropSet.Task, lid) as DateTime?)?.ToString(Long, CultureInfo.InvariantCulture);
                    Put("Tasks:" + name, date);
                    Put("Tasks:Utc" + name, date);
                }
                Put("Tasks:Importance", message.Get(Pid.Importance) as int? ?? 1);
                var remind = N(PropSet.Common, 0x8503) is true;
                Put("Tasks:ReminderSet", remind);
                Put("Tasks:ReminderTime", remind ? (N(PropSet.Common, 0x8502) as DateTime?)?.ToString(Long, CultureInfo.InvariantCulture) : null);
                if (N(PropSet.Task, 0x8126) is true && N(PropSet.Task, 0x8116) is byte[] pattern)
                {
                    fields.RemoveAll(f => f.Name == "Tasks:Recurrence");
                    fields.Add(MapiRecurrence.ReadTask(pattern));
                }
                else if (N(PropSet.Task, 0x8126) is false) fields.RemoveAll(f => f.Name == "Tasks:Recurrence");
                break;
            }
            case FolderKind.Contacts:
            {
                foreach (var (field, id) in ContactFields) Put("Contacts:" + field, message.Get(id) as string);
                foreach (var (field, lid) in WorkAddress) Put("Contacts:" + field, N(PropSet.Address, lid) as string);
                for (var i = 0; i < 3; i++)
                {
                    var lid = (uint)(0x8080 + i * 0x10);
                    var address = N(PropSet.Address, lid + 3) as string;
                    // Outlook puts a directory name here for people picked from the address book.
                    if (address is not null) address = MapiMailbox.EmailOfDn(address) ?? address;
                    Put($"Contacts:Email{i + 1}Address", address);
                }
                Put("Contacts:FileAs", N(PropSet.Address, 0x8005) as string ?? Text(Pid.DisplayName));
                Put("Contacts:Birthday", (message.Get(0x3A42) as DateTime?)?.ToString(Long, CultureInfo.InvariantCulture));
                if (attachments?.LastOrDefault(a => a.Get(Pid.ContactPhoto) is true)?.Get(Pid.AttachData) is byte[] photo)
                {
                    if (photo.Length is > 0 and <= MaxPictureBytes) Put("Contacts:Picture", Convert.ToBase64String(photo));
                }
                else if (N(PropSet.Address, 0x8015) is false || attachments is not null) fields.RemoveAll(f => f.Name == "Contacts:Picture");
                break;
            }
            default:
                Put("Notes:Subject", subject);
                if (Value(fields, "Notes:MessageClass") is null) Put("Notes:MessageClass", "IPM.StickyNote");
                Put("Notes:LastModifiedDate", DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture));
                break;
        }
        return fields;
    }

    // The global object id of a meeting that began as an iCalendar invitation carries its UID.
    private static string? UidOf(byte[]? id)
    {
        if (id is not { Length: > 52 }) return null;
        return Encoding.ASCII.GetString(id, 40, 8) == "vCal-Uid"
            ? Encoding.UTF8.GetString(id, 52, id.Length - 52).TrimEnd('\0') : Convert.ToHexString(id);
    }

    /// <summary>The invitation, cancellation or answer for a meeting message Outlook sends.</summary>
    public static Invite? Meeting(MapiMailbox mailbox, IPropertyObject message, List<MapiRecipient> recipients)
    {
        var type = message.Get(Pid.MessageClass) as string ?? "";
        var (method, answer) = type switch
        {
            _ when type.StartsWith("IPM.Schedule.Meeting.Request", StringComparison.OrdinalIgnoreCase) => ("REQUEST", ""),
            _ when type.StartsWith("IPM.Schedule.Meeting.Canceled", StringComparison.OrdinalIgnoreCase) => ("CANCEL", ""),
            _ when type.EndsWith("Resp.Pos", StringComparison.OrdinalIgnoreCase) => ("REPLY", "ACCEPTED"),
            _ when type.EndsWith("Resp.Neg", StringComparison.OrdinalIgnoreCase) => ("REPLY", "DECLINED"),
            _ when type.EndsWith("Resp.Tent", StringComparison.OrdinalIgnoreCase) => ("REPLY", "TENTATIVE"),
            _ => ("", "")
        };
        if (method.Length == 0) return null;
        var fields = Fields(mailbox, FolderKind.Calendar, message, method == "REPLY" ? [] : recipients, []);
        var invite = MeetingCalendar.FromFields(fields, method);
        var me = mailbox.User;
        if (method != "REPLY") return invite with { Organizer = me.Email, OrganizerName = me.DisplayName };
        var organizer = recipients.FirstOrDefault();
        return invite with
        {
            Organizer = organizer?.Email ?? "", OrganizerName = organizer?.Name ?? "",
            Attendees = [new Attendee(me.Email, me.DisplayName, answer)]
        };
    }

    // ActiveSync's TIME_ZONE_INFORMATION and Outlook's TimeZoneStruct hold the same numbers in another order.
    private static byte[]? TimeZoneStruct(string? blob)
    {
        if (blob is null) return null;
        var data = new byte[172];
        if (!Convert.TryFromBase64String(blob, data, out var length) || length != 172) return null;
        return new MapiWriter().Bytes(data.AsSpan(0, 4)).Bytes(data.AsSpan(84, 4)).Bytes(data.AsSpan(168, 4))
            .Bytes(data.AsSpan(68, 2)).Bytes(data.AsSpan(68, 16)).Bytes(data.AsSpan(152, 2)).Bytes(data.AsSpan(152, 16)).ToArray();
    }

    private static string TimeZoneBlob(byte[] tz)
    {
        var data = new byte[172];
        tz.AsSpan(0, 4).CopyTo(data);
        tz.AsSpan(4, 4).CopyTo(data.AsSpan(84));
        tz.AsSpan(8, 4).CopyTo(data.AsSpan(168));
        tz.AsSpan(14, 16).CopyTo(data.AsSpan(68));
        tz.AsSpan(32, 16).CopyTo(data.AsSpan(152));
        return Convert.ToBase64String(data);
    }
}
