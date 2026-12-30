using RJLP.MailServer.Storage;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Admin;

/// <summary>The contact fields the web interface edits.</summary>
public sealed record ContactForm(string? FirstName, string? LastName, string? Company, string? JobTitle, string? Email, string? Email2,
    string? Mobile, string? BusinessPhone, string? HomePhone, string? Street, string? City, string? State, string? PostalCode,
    string? Country, string? Birthday, string? Notes);

/// <summary>
/// The event fields the web interface edits. Start and End are UTC; TimeZone is the editor's IANA zone.
/// Repeat is none, daily, weekly, monthly, yearly, or custom (a pattern made on a device, left as it is).
/// </summary>
public sealed record EventForm(string? Subject, string? Location, DateTime Start, DateTime End, bool AllDay, string? TimeZone,
    int? ReminderMinutes, string? Repeat, string? Notes, List<string>? Attendees = null,
    List<string>? Answers = null, string? Organizer = null, string? Category = null);

/// <summary>The task fields the web interface edits. DueDate is yyyy-MM-dd; Importance is 0 low, 1 normal, 2 high.</summary>
public sealed record TaskForm(string? Subject, string? DueDate, int Importance, bool Complete, string? Notes);

/// <summary>A note: a title and text.</summary>
public sealed record NoteForm(string? Subject, string? Text);

/// <summary>Converts between web forms and stored ActiveSync fields, keeping fields the forms do not show.</summary>
public static class PimForms
{
    private const string EventTime = "yyyyMMdd'T'HHmmss'Z'";

    private static readonly (string Element, Func<ContactForm, string?> Value)[] ContactFields =
    [
        ("FirstName", f => f.FirstName), ("LastName", f => f.LastName), ("CompanyName", f => f.Company), ("JobTitle", f => f.JobTitle),
        ("Email1Address", f => f.Email), ("Email2Address", f => f.Email2), ("MobilePhoneNumber", f => f.Mobile),
        ("BusinessPhoneNumber", f => f.BusinessPhone), ("HomePhoneNumber", f => f.HomePhone), ("HomeAddressStreet", f => f.Street),
        ("HomeAddressCity", f => f.City), ("HomeAddressState", f => f.State), ("HomeAddressPostalCode", f => f.PostalCode),
        ("HomeAddressCountry", f => f.Country)
    ];

    private static string? Value(IEnumerable<WbxmlNode> fields, string name) => fields.FirstOrDefault(f => f.Name == name)?.Value;

    private static DateTime? Time(string? text) => DateTime.TryParseExact(text, [EventTime, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"],
        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---- contacts ----

    /// <summary>Extracts the editable fields of a stored contact.</summary>
    public static ContactForm ReadContact(List<WbxmlNode> fields)
    {
        string? C(string name) => Value(fields, "Contacts:" + name);
        // Dates arrive as local midnight expressed in UTC; rounding to the nearest day recovers the date.
        var birthday = Time(C("Birthday"))?.AddHours(12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new ContactForm(C("FirstName"), C("LastName"), C("CompanyName"), C("JobTitle"), C("Email1Address"), C("Email2Address"),
            C("MobilePhoneNumber"), C("BusinessPhoneNumber"), C("HomePhoneNumber"), C("HomeAddressStreet"), C("HomeAddressCity"),
            C("HomeAddressState"), C("HomeAddressPostalCode"), C("HomeAddressCountry"), birthday, PimData.Notes(fields));
    }

    /// <summary>Applies a form to a stored contact, preserving fields the form does not show.</summary>
    public static List<WbxmlNode> WriteContact(ContactForm form, List<WbxmlNode> existing)
    {
        var managed = ContactFields.Select(f => "Contacts:" + f.Element).Append("Contacts:Birthday").Append("Contacts:FileAs")
            .Append("AirSyncBase:Body").ToHashSet();
        var result = existing.Where(n => !managed.Contains(n.Name)).ToList();
        foreach (var (element, value) in ContactFields)
            if (value(form)?.Trim() is { Length: > 0 } text)
                result.Add(new WbxmlNode("Contacts:" + element, text));
        if (DateTime.TryParseExact(form.Birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            result.Add(new WbxmlNode("Contacts:Birthday", day.ToString("yyyy-MM-dd'T'00:00:00.000'Z'", CultureInfo.InvariantCulture)));

        // FileAs is the name a phone sorts and shows.
        var fileAs = string.Join(", ", new[] { form.LastName, form.FirstName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (fileAs.Length == 0) fileAs = form.Company?.Trim() is { Length: > 0 } company ? company : form.Email?.Trim() ?? "";
        if (fileAs.Length == 0) throw new ArgumentException("Enter a name, company or email address.");
        result.Add(new WbxmlNode("Contacts:FileAs", fileAs));
        if (!string.IsNullOrWhiteSpace(form.Notes)) result.Add(PimData.Body(form.Notes));
        return result;
    }

    // ---- tasks and notes ----

    private const string LongTime = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>Extracts the editable fields of a stored task.</summary>
    public static TaskForm ReadTask(List<WbxmlNode> fields)
    {
        string? T(string name) => Value(fields, "Tasks:" + name);
        return new TaskForm(T("Subject"), Time(T("DueDate"))?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            int.TryParse(T("Importance"), out var i) ? i : 1, T("Complete") == "1", PimData.Notes(fields));
    }

    /// <summary>Applies a form to a stored task, preserving fields the form does not show.</summary>
    public static List<WbxmlNode> WriteTask(TaskForm form, List<WbxmlNode> existing)
    {
        if (string.IsNullOrWhiteSpace(form.Subject)) throw new ArgumentException("Enter a title.");
        var managed = new HashSet<string>
        {
            "Tasks:Subject", "Tasks:DueDate", "Tasks:UtcDueDate", "Tasks:Importance", "Tasks:Complete",
            "Tasks:DateCompleted", "AirSyncBase:Body"
        };
        // Phones require a start date whenever there is a due date, so it goes when the due date does.
        var hasDue = DateTime.TryParseExact(form.DueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due);
        if (!hasDue) managed.UnionWith(["Tasks:StartDate", "Tasks:UtcStartDate"]);
        var result = existing.Where(n => !managed.Contains(n.Name)).ToList();
        static WbxmlNode T(string name, object value) => new("Tasks:" + name, value);
        result.Add(T("Subject", form.Subject.Trim()));
        result.Add(T("Importance", Math.Clamp(form.Importance, 0, 2)));
        result.Add(T("Complete", form.Complete));
        if (form.Complete)
            result.Add(T("DateCompleted", Value(existing, "Tasks:DateCompleted") ?? DateTime.UtcNow.ToString(LongTime, CultureInfo.InvariantCulture)));
        if (hasDue)
        {
            var text = due.ToString(LongTime, CultureInfo.InvariantCulture);
            result.Add(T("DueDate", text));
            result.Add(T("UtcDueDate", text));
            if (!result.Any(n => n.Name == "Tasks:StartDate"))
            {
                result.Add(T("StartDate", text));
                result.Add(T("UtcStartDate", text));
            }
        }
        if (!string.IsNullOrWhiteSpace(form.Notes)) result.Add(PimData.Body(form.Notes));
        return result;
    }

    /// <summary>Extracts a stored note.</summary>
    public static NoteForm ReadNote(List<WbxmlNode> fields) => new(Value(fields, "Notes:Subject"), PimData.Notes(fields));

    /// <summary>Applies a form to a stored note, preserving categories.</summary>
    public static List<WbxmlNode> WriteNote(NoteForm form, List<WbxmlNode> existing)
    {
        var subject = form.Subject?.Trim() ?? "";
        if (subject.Length == 0) throw new ArgumentException("Enter a title.");
        var result = existing.Where(n => n.Name is not ("Notes:Subject" or "Notes:MessageClass" or "Notes:LastModifiedDate" or "AirSyncBase:Body")).ToList();
        result.Add(new WbxmlNode("Notes:Subject", subject));
        result.Add(new WbxmlNode("Notes:MessageClass", "IPM.StickyNote"));
        result.Add(new WbxmlNode("Notes:LastModifiedDate", DateTime.UtcNow.ToString(EventTime, CultureInfo.InvariantCulture)));
        result.Add(PimData.Body(form.Text ?? ""));
        return result;
    }

    // ---- events ----

    /// <summary>Extracts the editable fields of a stored event.</summary>
    public static EventForm ReadEvent(List<WbxmlNode> fields)
    {
        string? C(string name) => Value(fields, "Calendar:" + name);
        var start = Time(C("StartTime")) ?? DateTime.UnixEpoch;
        var end = Time(C("EndTime")) ?? start;
        var allDay = C("AllDayEvent") == "1";
        if (allDay) (start, end) = (start.AddHours(12).Date, end.AddHours(12).Date);
        return new EventForm(C("Subject"), C("Location"), DateTime.SpecifyKind(start, DateTimeKind.Utc),
            DateTime.SpecifyKind(end, DateTimeKind.Utc), allDay, null,
            int.TryParse(C("Reminder"), out var r) ? r : null, Repeat(fields), PimData.Notes(fields),
            Invited(fields).Select(a => a.Str("Calendar:Email") ?? "").ToList(),
            Invited(fields).Select(a => a.Int("Calendar:AttendeeStatus") switch { 3 => "accepted", 4 => "declined", 2 => "tentative", _ => "no answer" }).ToList(),
            C("OrganizerEmail"), FirstCategory(fields) ?? "");
    }

    private static string? FirstCategory(List<WbxmlNode> fields) =>
        fields.FirstOrDefault(f => f.Name == "Calendar:Categories")?.Children.FirstOrDefault()?.Value;

    /// <summary>Names a recurrence the form can express; anything more elaborate is "custom".</summary>
    private static string Repeat(List<WbxmlNode> fields)
    {
        if (fields.FirstOrDefault(f => f.Name == "Calendar:Recurrence") is not { } rule) return "none";
        var plain = rule.Int("Calendar:Interval", 1) == 1 && !rule.Has("Calendar:Until") && !rule.Has("Calendar:Occurrences") &&
                    !fields.Any(f => f.Name == "Calendar:Exceptions");
        return !plain ? "custom" : rule.Str("Calendar:Type") switch
        {
            "0" => "daily",
            "1" when int.TryParse(rule.Str("Calendar:DayOfWeek"), out var days) && int.IsPow2(days) => "weekly",
            "2" => "monthly",
            "5" => "yearly",
            _ => "custom"
        };
    }

    private static List<WbxmlNode> Invited(List<WbxmlNode> fields) =>
        fields.FirstOrDefault(f => f.Name == "Calendar:Attendees")?.All("Calendar:Attendee").ToList() ?? [];

    /// <summary>
    /// Sets who is invited to an event, keeping the answers of those already on it. Only the organizer's copy may
    /// be changed. Returns the addresses that were taken off.
    /// </summary>
    public static List<string> SetAttendees(List<WbxmlNode> fields, List<string> addresses, User owner)
    {
        var before = Invited(fields);
        var organizer = Value(fields, "Calendar:OrganizerEmail");
        var mine = string.IsNullOrEmpty(organizer) || organizer.Equals(owner.Email, StringComparison.OrdinalIgnoreCase);
        var wanted = addresses.Select(a => a.Trim()).Where(a => a.Length > 0 && !a.Equals(owner.Email, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var same = before.Select(a => a.Str("Calendar:Email") ?? "").Where(a => !a.Equals(owner.Email, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted);
        if (same) return [];
        if (!mine) throw new ArgumentException("Only the organizer can change who is invited.");
        if (wanted.Count > 100 || wanted.Any(a => !MimeKit.MailboxAddress.TryParse(a, out var p) || !p.Address.Contains('@')))
            throw new ArgumentException("Enter up to 100 email addresses.");

        fields.RemoveAll(f => f.Name is "Calendar:Attendees" or "Calendar:MeetingStatus" or "Calendar:OrganizerEmail" or "Calendar:OrganizerName");
        fields.Add(new WbxmlNode("Calendar:MeetingStatus", wanted.Count > 0 ? 1 : 0));
        if (wanted.Count > 0)
        {
            fields.Add(new WbxmlNode("Calendar:OrganizerEmail", owner.Email));
            fields.Add(new WbxmlNode("Calendar:OrganizerName", owner.DisplayName));
            fields.Add(new WbxmlNode("Calendar:Attendees", wanted.Select(address =>
                before.FirstOrDefault(a => address.Equals(a.Str("Calendar:Email"), StringComparison.OrdinalIgnoreCase)) ??
                new WbxmlNode("Calendar:Attendee", new WbxmlNode("Calendar:Email", address), new WbxmlNode("Calendar:Name", address),
                    new WbxmlNode("Calendar:AttendeeStatus", 5), new WbxmlNode("Calendar:AttendeeType", 1)))));
        }
        return before.Select(a => a.Str("Calendar:Email") ?? "").Where(a => !wanted.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>A copy of an event addressed only to these people, for telling them it is off.</summary>
    public static List<WbxmlNode> ForOnly(List<WbxmlNode> fields, List<string> addresses) =>
    [
        .. fields.Where(f => f.Name != "Calendar:Attendees"),
        new WbxmlNode("Calendar:Attendees", addresses.Select(a => new WbxmlNode("Calendar:Attendee",
            new WbxmlNode("Calendar:Email", a), new WbxmlNode("Calendar:Name", a))))
    ];

    /// <summary>Applies a form to a stored event, preserving attendees and other fields the form does not show.</summary>
    public static List<WbxmlNode> WriteEvent(EventForm form, List<WbxmlNode> existing)
    {
        var zone = FindZone(form.TimeZone);
        var start = DateTime.SpecifyKind(form.Start.ToUniversalTime(), DateTimeKind.Utc);
        var end = DateTime.SpecifyKind(form.End.ToUniversalTime(), DateTimeKind.Utc);
        if (form.AllDay)
        {
            // The form sends dates as UTC midnight; an all-day event runs midnight to midnight in its zone.
            start = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(form.Start.Date, DateTimeKind.Unspecified), zone);
            var last = form.End.Date <= form.Start.Date ? form.Start.Date.AddDays(1) : form.End.Date;
            end = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(last, DateTimeKind.Unspecified), zone);
        }
        if (end < start) throw new ArgumentException("The event ends before it starts.");
        if (string.IsNullOrWhiteSpace(form.Subject)) throw new ArgumentException("Enter a title.");

        var keepRule = form.Repeat == "custom";
        var managed = new HashSet<string>
        {
            "Calendar:Timezone", "Calendar:DtStamp", "Calendar:StartTime", "Calendar:EndTime", "Calendar:Subject",
            "Calendar:AllDayEvent", "Calendar:Location", "Calendar:Reminder", "AirSyncBase:Body"
        };
        if (!keepRule) managed.UnionWith(["Calendar:Recurrence", "Calendar:Exceptions"]);
        // A device may have given several categories; they are kept unless another is chosen here.
        var tag = form.Category?.Trim();
        var retag = tag is not null && tag != (FirstCategory(existing) ?? "");
        if (retag) managed.Add("Calendar:Categories");
        var result = existing.Where(n => !managed.Contains(n.Name)).ToList();

        static WbxmlNode C(string name, object value) => new("Calendar:" + name, value);
        if (retag && tag!.Length > 0) result.Add(new WbxmlNode("Calendar:Categories", C("Category", tag)));
        result.Add(C("Timezone", TimeZoneBlob(zone, start.Year)));
        result.Add(C("DtStamp", DateTime.UtcNow.ToString(EventTime, CultureInfo.InvariantCulture)));
        result.Add(C("StartTime", start.ToString(EventTime, CultureInfo.InvariantCulture)));
        result.Add(C("EndTime", end.ToString(EventTime, CultureInfo.InvariantCulture)));
        result.Add(C("Subject", form.Subject.Trim()));
        result.Add(C("AllDayEvent", form.AllDay));
        if (!string.IsNullOrWhiteSpace(form.Location)) result.Add(C("Location", form.Location.Trim()));
        if (form.ReminderMinutes is >= 0) result.Add(C("Reminder", form.ReminderMinutes.Value));
        // Devices require these; keep whatever an existing event already says.
        foreach (var (name, value) in new[] { ("UID", Guid.NewGuid().ToString("N").ToUpperInvariant()), ("Sensitivity", "0"),
                     ("BusyStatus", "2"), ("MeetingStatus", "0") })
            if (!result.Any(n => n.Name == "Calendar:" + name))
                result.Add(C(name, value));

        if (!keepRule && form.Repeat is "daily" or "weekly" or "monthly" or "yearly")
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(start, zone);
            var rule = new WbxmlNode("Calendar:Recurrence",
                C("Type", form.Repeat switch { "daily" => 0, "weekly" => 1, "monthly" => 2, _ => 5 }), C("Interval", 1));
            if (form.Repeat == "weekly") rule.Add(C("DayOfWeek", 1 << (int)local.DayOfWeek)); // bit 0 is Sunday
            if (form.Repeat is "monthly" or "yearly") rule.Add(C("DayOfMonth", local.Day));
            if (form.Repeat == "yearly") rule.Add(C("MonthOfYear", local.Month));
            result.Add(rule);
        }
        if (!string.IsNullOrWhiteSpace(form.Notes)) result.Add(PimData.Body(form.Notes));
        return result;
    }

    private static TimeZoneInfo FindZone(string? id) =>
        id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>
    /// The base64 TIME_ZONE_INFORMATION structure ActiveSync uses: bias in minutes (UTC = local + bias) and
    /// the yearly rule for entering and leaving daylight time. The rule is derived by looking for offset
    /// changes during the year, which works with both Windows and Linux time zone data.
    /// </summary>
    public static string TimeZoneBlob(TimeZoneInfo zone, int year)
    {
        var data = new byte[172];
        var standard = (int)zone.BaseUtcOffset.TotalMinutes;
        BinaryPrimitives.WriteInt32LittleEndian(data, -standard);

        DateTime? toDaylight = null, toStandard = null;
        var saving = 0;
        var time = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var previous = zone.GetUtcOffset(time);
        for (; time.Year == year; time = time.AddMinutes(30))
        {
            var offset = zone.GetUtcOffset(time);
            if (offset == previous) continue;
            var wallClock = time + previous; // Windows states the change in the time in force before it
            if (offset > previous) (toDaylight, saving) = (wallClock, (int)(offset - previous).TotalMinutes);
            else toStandard = wallClock;
            previous = offset;
        }
        if (toDaylight is { } daylight && toStandard is { } back)
        {
            WriteRule(data.AsSpan(68), back);      // StandardDate
            WriteRule(data.AsSpan(152), daylight); // DaylightDate
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(168), -saving);
        }
        Encoding.Unicode.GetBytes(zone.StandardName.AsSpan(0, Math.Min(31, zone.StandardName.Length)), data.AsSpan(4, 64));
        Encoding.Unicode.GetBytes(zone.DaylightName.AsSpan(0, Math.Min(31, zone.DaylightName.Length)), data.AsSpan(88, 64));
        return Convert.ToBase64String(data);
    }

    /// <summary>A SYSTEMTIME used as "the nth weekday of a month", where n = 5 means the last one.</summary>
    private static void WriteRule(Span<byte> target, DateTime at)
    {
        var week = at.Day + 7 > DateTime.DaysInMonth(at.Year, at.Month) ? 5 : (at.Day - 1) / 7 + 1;
        foreach (var (index, value) in new[] { (1, at.Month), (2, (int)at.DayOfWeek), (3, week), (4, at.Hour), (5, at.Minute) })
            BinaryPrimitives.WriteUInt16LittleEndian(target[(index * 2)..], (ushort)value);
    }
}
