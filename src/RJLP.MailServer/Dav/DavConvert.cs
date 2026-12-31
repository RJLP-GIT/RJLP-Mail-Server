using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Dav;

/// <summary>
/// Converts between stored ActiveSync fields and the iCalendar and vCard text of CalDAV and CardDAV.
/// Fields that the text formats cannot say are kept from the stored item.
/// </summary>
public static class DavConvert
{
    private const string Compact = "yyyyMMdd'T'HHmmss'Z'";
    private const string Long = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const string Local = "yyyyMMdd'T'HHmmss";
    private const string Day = "yyyyMMdd";

    private static string Format(DateTime t, string format) => t.ToString(format, CultureInfo.InvariantCulture);

    private static DateTime? Stored(string? text) => DateTime.TryParseExact(text, [Compact, Long], CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string? Value(List<WbxmlNode> fields, string name) => fields.FirstOrDefault(f => f.Name == name)?.Value;

    // ---- events ----

    /// <summary>The fields of an event object; throws <see cref="ArgumentException"/> if it holds none.</summary>
    public static List<WbxmlNode> ReadEvent(VObject calendar, User owner, List<WbxmlNode> existing)
    {
        var events = calendar.Children.Where(c => c.Name == "VEVENT").ToList();
        var master = events.FirstOrDefault(e => e.Get("RECURRENCE-ID") is null) ?? events.FirstOrDefault()
            ?? throw new ArgumentException("No event.");
        var single = new VObject("VCALENDAR");
        single.Children.Add(master);
        var invite = ICalendar.Parse(single.ToString()) ?? throw new ArgumentException("The event has no identifier or start.");
        var fields = MeetingCalendar.Fields(invite);

        void Set(string name, object? value)
        {
            fields.RemoveAll(f => f.Name == "Calendar:" + name);
            if (value is not null) fields.Add(new WbxmlNode("Calendar:" + name, value));
        }

        var free = master.Text("TRANSP").Equals("TRANSPARENT", StringComparison.OrdinalIgnoreCase);
        var tentative = master.Text("STATUS").Equals("TENTATIVE", StringComparison.OrdinalIgnoreCase);
        var busy = free ? 0 : tentative ? 1 : 2;
        var mine = invite.Organizer.Length == 0 || invite.Organizer.Equals(owner.Email, StringComparison.OrdinalIgnoreCase);
        if (invite.Attendees.Count == 0)
        {
            foreach (var name in new[] { "OrganizerEmail", "OrganizerName", "ResponseRequested", "ResponseType" }) Set(name, null);
            Set("MeetingStatus", 0);
        }
        else if (mine)
        {
            Set("MeetingStatus", 1);
            Set("ResponseType", null);
        }
        else
        {
            var answer = invite.Attendees.FirstOrDefault(a => a.Email.Equals(owner.Email, StringComparison.OrdinalIgnoreCase))?.Status;
            Set("ResponseType", answer switch { "ACCEPTED" => 3, "TENTATIVE" => 2, "DECLINED" => 4, _ => 5 });
            busy = answer is "ACCEPTED" ? busy : Math.Min(busy, 1);
        }
        Set("BusyStatus", busy);
        Set("Sensitivity", master.Text("CLASS").ToUpperInvariant() switch { "PRIVATE" => 2, "CONFIDENTIAL" => 3, _ => 0 });
        Set("Reminder", Reminder(master));

        var categories = master.Properties.Where(p => p.Name == "CATEGORIES").SelectMany(p => VObject.Split(p.Value, ','))
            .Where(c => c.Length > 0).ToList();
        if (categories.Count > 0)
            fields.Add(new WbxmlNode("Calendar:Categories", categories.Select(c => new WbxmlNode("Calendar:Category", c))));

        var exceptions = new List<WbxmlNode>();
        foreach (var excluded in master.Properties.Where(p => p.Name == "EXDATE"))
            foreach (var value in excluded.Value.Split(','))
                if (VObject.Time(excluded, value) is { } at)
                    exceptions.Add(new WbxmlNode("Calendar:Exception",
                        new WbxmlNode("Calendar:ExceptionStartTime", Format(at, Compact)), new WbxmlNode("Calendar:Deleted", 1)));
        foreach (var changed in events.Where(e => e != master))
        {
            if (VObject.Time(changed.Get("RECURRENCE-ID")) is not { } at) continue;
            var node = new WbxmlNode("Calendar:Exception", new WbxmlNode("Calendar:ExceptionStartTime", Format(at, Compact)));
            if (changed.Text("STATUS").Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
                node.Add(new WbxmlNode("Calendar:Deleted", 1));
            else
            {
                if (changed.Text("SUMMARY") is { Length: > 0 } subject) node.Add(new WbxmlNode("Calendar:Subject", subject));
                if (changed.Text("LOCATION") is { Length: > 0 } location) node.Add(new WbxmlNode("Calendar:Location", location));
                if (VObject.Time(changed.Get("DTSTART")) is { } start) node.Add(new WbxmlNode("Calendar:StartTime", Format(start, Compact)));
                if (VObject.Time(changed.Get("DTEND")) is { } end) node.Add(new WbxmlNode("Calendar:EndTime", Format(end, Compact)));
                if (changed.Text("DESCRIPTION") is { Length: > 0 } text) node.Add(PimData.Body(text));
            }
            exceptions.Add(node);
        }
        if (exceptions.Count > 0) fields.Add(new WbxmlNode("Calendar:Exceptions", exceptions));

        // Attendee answers and the like that this client does not repeat are still true.
        if (invite.Attendees.Count > 0 && Value(existing, "Calendar:AppointmentReplyTime") is { } replied)
            Set("AppointmentReplyTime", replied);
        return fields;
    }

    private static int? Reminder(VObject e)
    {
        foreach (var alarm in e.Children.Where(c => c.Name == "VALARM"))
        {
            var trigger = alarm.Text("TRIGGER").Trim();
            try
            {
                var offset = System.Xml.XmlConvert.ToTimeSpan(trigger.TrimStart('+'));
                if (offset <= TimeSpan.Zero) return (int)Math.Min(-offset.TotalMinutes, 40320);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException) { }
        }
        return null;
    }

    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Zones = new();

    /// <summary>A system zone with the same offsets and daylight rules as the stored ActiveSync zone.</summary>
    internal static TimeZoneInfo Zone(string? blob, int year)
    {
        if (string.IsNullOrEmpty(blob)) return TimeZoneInfo.Utc;
        static string Rules(string text)
        {
            var bytes = Convert.FromBase64String(text);
            return bytes.Length < 172 ? "" : Convert.ToHexString([.. bytes[..4], .. bytes[68..84], .. bytes[152..172]]);
        }
        return Zones.GetOrAdd(year + " " + blob, _ =>
        {
            var wanted = Rules(blob);
            string[] preferred = ["UTC", "Europe/London", "Europe/Berlin", "Europe/Athens", "America/New_York", "America/Chicago",
                "America/Denver", "America/Los_Angeles", "Australia/Sydney", "Asia/Kolkata", "Asia/Shanghai", "Asia/Tokyo"];
            var candidates = preferred.Select(id => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : null)
                .OfType<TimeZoneInfo>().Concat(TimeZoneInfo.GetSystemTimeZones());
            return candidates.FirstOrDefault(z => Rules(PimForms.TimeZoneBlob(z, year)) == wanted) ?? TimeZoneInfo.Utc;
        });
    }

    private static string IanaId(TimeZoneInfo zone) =>
        !zone.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;

    private static VObject Definition(TimeZoneInfo zone, string blob)
    {
        var data = Convert.FromBase64String(blob);
        int Bias(int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        int Word(int at, int index) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + index * 2));
        static string Offset(int minutes) => $"{(minutes < 0 ? '-' : '+')}{Math.Abs(minutes) / 60:00}{Math.Abs(minutes) % 60:00}";
        var standard = -Bias(0);
        var daylight = standard - Bias(168);
        var result = new VObject("VTIMEZONE").Add("TZID", IanaId(zone));

        VObject Part(string name, int at, int from, int to)
        {
            var part = new VObject(name).Add("TZOFFSETFROM", Offset(from)).Add("TZOFFSETTO", Offset(to));
            var (month, weekday, week, hour, minute) = (Word(at, 1), Word(at, 2), Word(at, 3), Word(at, 4), Word(at, 5));
            if (month is < 1 or > 12) return part.Add("DTSTART", "19700101T000000");
            var first = new DateTime(1970, month, 1);
            var date = first.AddDays((weekday - (int)first.DayOfWeek + 7) % 7 + 7 * (week - 1));
            while (date.Month != month) date = date.AddDays(-7);
            return part.Add("DTSTART", Format(date.AddHours(hour).AddMinutes(minute), Local))
                .Add("RRULE", $"FREQ=YEARLY;BYMONTH={month};BYDAY={(week >= 5 ? -1 : week)}{"SU MO TU WE TH FR SA".Split(' ')[weekday % 7]}");
        }

        result.Children.Add(Part("STANDARD", 68, daylight, standard));
        if (Word(152, 1) != 0) result.Children.Add(Part("DAYLIGHT", 152, standard, daylight));
        return result;
    }

    /// <summary>A stored event as a calendar object.</summary>
    public static string WriteEvent(List<WbxmlNode> fields, string uid)
    {
        var e = MeetingCalendar.FromFields(fields, "REQUEST");
        if (e.Uid.Length > 0) uid = e.Uid;
        var blob = Value(fields, "Calendar:Timezone");
        // Only repeating events need their zone: a repeat keeps its local time when the clocks change.
        var zone = e.AllDay || e.Rule is null ? TimeZoneInfo.Utc : Zone(blob, e.Start.Year);

        var calendar = new VObject("VCALENDAR").Add("VERSION", "2.0").Add("PRODID", "-//RJLP-Mail Server//EN");
        if (zone.Id != TimeZoneInfo.Utc.Id) calendar.Children.Add(Definition(zone, blob!));

        VObject At(VObject target, string name, DateTime utc) =>
            e.AllDay ? target.Add(name, Format(utc, Day), ("VALUE", "DATE"))
            : zone.Id == TimeZoneInfo.Utc.Id ? target.Add(name, Format(utc, Compact))
            : target.Add(name, Format(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), Local), ("TZID", IanaId(zone)));

        var master = new VObject("VEVENT").Add("UID", VObject.Escape(uid))
            .Add("DTSTAMP", Format(Stored(Value(fields, "Calendar:DtStamp")) ?? DateTime.UnixEpoch, Compact));
        At(master, "DTSTART", e.Start);
        At(master, "DTEND", e.End);
        master.AddText("SUMMARY", e.Subject).AddText("LOCATION", e.Location).AddText("DESCRIPTION", e.Description);
        if (e.Rule is { } r)
        {
            string[] days = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
            var rule = "FREQ=" + r.Frequency;
            if (r.Interval > 1) rule += $";INTERVAL={r.Interval}";
            if (r.Weekdays != 0)
                rule += ";BYDAY=" + string.Join(',', Enumerable.Range(0, 7).Where(i => (r.Weekdays & 1 << i) != 0)
                    .Select(i => (r.Week == 0 ? "" : r.Week == 5 ? "-1" : r.Week.ToString(CultureInfo.InvariantCulture)) + days[i]));
            if (r.Day > 0) rule += $";BYMONTHDAY={r.Day}";
            if (r.Month > 0) rule += $";BYMONTH={r.Month}";
            if (r.Count > 0) rule += $";COUNT={r.Count}";
            else if (r.Until is { } until) rule += ";UNTIL=" + Format(until, e.AllDay ? Day : Compact);
            master.Add("RRULE", rule);
        }

        master.Add("TRANSP", Value(fields, "Calendar:BusyStatus") == "0" ? "TRANSPARENT" : "OPAQUE");
        if (Value(fields, "Calendar:Sensitivity") is "2" or "3")
            master.Add("CLASS", Value(fields, "Calendar:Sensitivity") == "2" ? "PRIVATE" : "CONFIDENTIAL");
        foreach (var category in fields.FirstOrDefault(f => f.Name == "Calendar:Categories")?.Children ?? [])
            master.AddText("CATEGORIES", category.Value);
        if (e.Attendees.Count > 0 && e.Organizer.Length > 0)
        {
            master.Add("ORGANIZER", "mailto:" + e.Organizer, ("CN", e.OrganizerName));
            foreach (var a in e.Attendees)
                master.Add("ATTENDEE", "mailto:" + a.Email, ("CN", a.Name),
                    ("ROLE", a.Required ? "REQ-PARTICIPANT" : "OPT-PARTICIPANT"), ("PARTSTAT", a.Status));
        }
        if (int.TryParse(Value(fields, "Calendar:Reminder"), out var minutes) && minutes >= 0)
            master.Children.Add(new VObject("VALARM").Add("ACTION", "DISPLAY").Add("DESCRIPTION", "Reminder")
                .Add("TRIGGER", $"-PT{minutes}M"));
        calendar.Children.Add(master);

        foreach (var exception in fields.FirstOrDefault(f => f.Name == "Calendar:Exceptions")?.Children ?? [])
        {
            if (Stored(exception.Str("Calendar:ExceptionStartTime")) is not { } original) continue;
            if (exception.Str("Calendar:Deleted") == "1")
            {
                At(master, "EXDATE", original);
                // Several EXDATE lines are allowed; Add keeps each one.
                continue;
            }
            var changed = new VObject("VEVENT").Add("UID", VObject.Escape(uid)).Add("DTSTAMP", master.Get("DTSTAMP")!.Value);
            At(changed, "RECURRENCE-ID", original);
            var start = Stored(exception.Str("Calendar:StartTime")) ?? original;
            At(changed, "DTSTART", start);
            At(changed, "DTEND", Stored(exception.Str("Calendar:EndTime")) ?? start + (e.End - e.Start));
            changed.AddText("SUMMARY", exception.Str("Calendar:Subject") ?? e.Subject)
                .AddText("LOCATION", exception.Str("Calendar:Location") ?? e.Location)
                .AddText("DESCRIPTION", exception.Child("AirSyncBase:Body")?.Str("AirSyncBase:Data") ?? e.Description);
            calendar.Children.Add(changed);
        }
        return calendar.ToString();
    }

    // ---- tasks ----

    /// <summary>The fields of a task object.</summary>
    public static List<WbxmlNode> ReadTask(VObject calendar, List<WbxmlNode> existing)
    {
        var task = calendar.Children.FirstOrDefault(c => c.Name == "VTODO") ?? throw new ArgumentException("No task.");
        var managed = new HashSet<string>
        {
            "Tasks:Subject", "Tasks:DueDate", "Tasks:UtcDueDate", "Tasks:StartDate", "Tasks:UtcStartDate", "Tasks:Importance",
            "Tasks:Complete", "Tasks:DateCompleted", "AirSyncBase:Body"
        };
        var fields = existing.Where(f => !managed.Contains(f.Name)).ToList();
        void Add(string name, object value) => fields.Add(new WbxmlNode("Tasks:" + name, value));
        Add("Subject", task.Text("SUMMARY"));
        _ = int.TryParse(task.Text("PRIORITY"), out var priority);
        Add("Importance", priority is >= 1 and <= 4 ? 2 : priority >= 6 ? 0 : 1);
        var complete = task.Text("STATUS").Equals("COMPLETED", StringComparison.OrdinalIgnoreCase) || task.Get("COMPLETED") is not null;
        Add("Complete", complete);
        if (complete) Add("DateCompleted", Format(VObject.Time(task.Get("COMPLETED")) ?? DateTime.UtcNow, Long));
        var due = VObject.Time(task.Get("DUE"));
        var start = VObject.Time(task.Get("DTSTART")) ?? due;
        if (due is { } d)
        {
            Add("DueDate", Format(d, Long));
            Add("UtcDueDate", Format(d, Long));
        }
        if (start is { } s)
        {
            Add("StartDate", Format(s, Long));
            Add("UtcStartDate", Format(s, Long));
        }
        if (task.Text("DESCRIPTION") is { Length: > 0 } notes) fields.Add(PimData.Body(notes));
        return fields;
    }

    /// <summary>A stored task as a calendar object.</summary>
    public static string WriteTask(List<WbxmlNode> fields, string uid)
    {
        var task = new VObject("VTODO").Add("UID", VObject.Escape(uid)).Add("DTSTAMP", "19700101T000000Z")
            .AddText("SUMMARY", Value(fields, "Tasks:Subject")).AddText("DESCRIPTION", PimData.Notes(fields));
        void Date(string name, string field)
        {
            if (Stored(Value(fields, field)) is { } at) task.Add(name, Format(at, Day), ("VALUE", "DATE"));
        }
        Date("DTSTART", "Tasks:StartDate");
        Date("DUE", "Tasks:DueDate");
        task.Add("PRIORITY", Value(fields, "Tasks:Importance") switch { "2" => "1", "0" => "9", _ => "5" });
        if (Value(fields, "Tasks:Complete") == "1")
        {
            task.Add("STATUS", "COMPLETED");
            if (Stored(Value(fields, "Tasks:DateCompleted")) is { } done) task.Add("COMPLETED", Format(done, Compact));
        }
        else task.Add("STATUS", "NEEDS-ACTION");
        var calendar = new VObject("VCALENDAR").Add("VERSION", "2.0").Add("PRODID", "-//RJLP-Mail Server//EN");
        calendar.Children.Add(task);
        return calendar.ToString();
    }

    // ---- contacts ----

    private static readonly (string Field, string Types)[] Phones =
    [
        ("MobilePhoneNumber", "CELL"), ("BusinessPhoneNumber", "WORK,VOICE"), ("Business2PhoneNumber", "WORK,VOICE"),
        ("HomePhoneNumber", "HOME,VOICE"), ("Home2PhoneNumber", "HOME,VOICE"), ("BusinessFaxNumber", "WORK,FAX"),
        ("HomeFaxNumber", "HOME,FAX"), ("PagerNumber", "PAGER")
    ];

    private static readonly string[] AddressKinds = ["Home", "Business", "Other"];
    private static readonly string[] AddressParts = ["Street", "City", "State", "PostalCode", "Country"];

    private static IEnumerable<string> ContactElements() => new[]
        {
            "FirstName", "LastName", "MiddleName", "Title", "Suffix", "CompanyName", "Department", "JobTitle", "Email1Address",
            "Email2Address", "Email3Address", "Birthday", "WebPage", "Picture", "Categories", "FileAs"
        }
        .Concat(Phones.Select(p => p.Field))
        .Concat(AddressKinds.SelectMany(k => AddressParts.Select(p => k + "Address" + p)));

    /// <summary>The fields of a vCard.</summary>
    public static List<WbxmlNode> ReadContact(VObject card, List<WbxmlNode> existing)
    {
        if (card.Name != "VCARD") throw new ArgumentException("Not a contact.");
        var managed = ContactElements().Select(e => "Contacts:" + e).Append("Contacts2:NickName").Append("AirSyncBase:Body").ToHashSet();
        var fields = existing.Where(f => !managed.Contains(f.Name)).ToList();
        bool Has(string element) => fields.Any(f => f.Name == "Contacts:" + element);
        void Add(string element, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !Has(element)) fields.Add(new WbxmlNode("Contacts:" + element, value.Trim()));
        }
        List<string> Parts(string name, int count)
        {
            var parts = VObject.Split(card.Get(name)?.Value ?? "", ';');
            while (parts.Count < count) parts.Add("");
            return parts;
        }

        var n = Parts("N", 5);
        Add("LastName", n[0]);
        Add("FirstName", n[1]);
        Add("MiddleName", n[2]);
        Add("Title", n[3]);
        Add("Suffix", n[4]);
        var organisation = Parts("ORG", 2);
        Add("CompanyName", organisation[0]);
        Add("Department", organisation[1]);
        Add("JobTitle", card.Text("TITLE"));
        Add("WebPage", card.Text("URL"));
        foreach (var (email, index) in card.Properties.Where(p => p.Name == "EMAIL").Take(3).Select((p, i) => (p, i)))
            Add($"Email{index + 1}Address", email.Text);

        foreach (var phone in card.Properties.Where(p => p.Name == "TEL"))
        {
            var types = phone.Param("TYPE").ToUpperInvariant().Split(',');
            bool Is(string type) => types.Contains(type);
            string[] slots = Is("CELL") ? ["MobilePhoneNumber"] : Is("PAGER") ? ["PagerNumber"]
                : Is("FAX") ? [Is("HOME") ? "HomeFaxNumber" : "BusinessFaxNumber"]
                : Is("WORK") ? ["BusinessPhoneNumber", "Business2PhoneNumber"]
                : Is("HOME") ? ["HomePhoneNumber", "Home2PhoneNumber"] : ["MobilePhoneNumber", "BusinessPhoneNumber", "HomePhoneNumber"];
            if (slots.FirstOrDefault(s => !Has(s)) is { } slot) Add(slot, phone.Text.Replace("tel:", ""));
        }
        foreach (var address in card.Properties.Where(p => p.Name == "ADR"))
        {
            var types = address.Param("TYPE").ToUpperInvariant().Split(',');
            var kind = types.Contains("WORK") ? "Business" : types.Contains("HOME") ? "Home" : "Other";
            var parts = VObject.Split(address.Value, ';');
            while (parts.Count < 7) parts.Add("");
            for (var i = 0; i < AddressParts.Length; i++) Add(kind + "Address" + AddressParts[i], parts[i + 2]);
        }

        if (DateTime.TryParseExact(card.Text("BDAY").Split('T')[0], ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var birthday))
            Add("Birthday", Format(birthday, "yyyy-MM-dd'T'00:00:00.000'Z'"));
        if (card.Get("PHOTO") is { } photo && photo.Param("ENCODING").Length > 0 && photo.Value.Length < 700_000)
            Add("Picture", photo.Value.Replace(" ", ""));
        var categories = card.Properties.Where(p => p.Name == "CATEGORIES").SelectMany(p => VObject.Split(p.Value, ','))
            .Where(c => c.Length > 0).ToList();
        if (categories.Count > 0)
            fields.Add(new WbxmlNode("Contacts:Categories", categories.Select(c => new WbxmlNode("Contacts:Category", c))));
        if (card.Text("NICKNAME") is { Length: > 0 } nick) fields.Add(new WbxmlNode("Contacts2:NickName", nick));
        if (card.Text("NOTE") is { Length: > 0 } notes) fields.Add(PimData.Body(notes));

        var fileAs = string.Join(", ", new[] { n[0], n[1] }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Add("FileAs", fileAs.Length > 0 ? fileAs : card.Text("FN"));
        return fields;
    }

    /// <summary>A stored contact as a vCard 3.0.</summary>
    public static string WriteContact(List<WbxmlNode> fields, string uid)
    {
        string C(string element) => Value(fields, "Contacts:" + element) ?? "";
        static string Join(IEnumerable<string> parts) => string.Join(';', parts.Select(VObject.Escape));

        var card = new VObject("VCARD").Add("VERSION", "3.0").Add("UID", VObject.Escape(uid))
            .Add("N", Join([C("LastName"), C("FirstName"), C("MiddleName"), C("Title"), C("Suffix")]));
        var full = string.Join(' ', new[] { C("Title"), C("FirstName"), C("MiddleName"), C("LastName"), C("Suffix") }.Where(s => s.Length > 0));
        card.Add("FN", VObject.Escape(full.Length > 0 ? full : C("FileAs")));
        if (C("CompanyName").Length + C("Department").Length > 0) card.Add("ORG", Join([C("CompanyName"), C("Department")]));
        card.AddText("TITLE", C("JobTitle")).AddText("URL", C("WebPage"));
        for (var i = 1; i <= 3; i++)
        {
            var email = C($"Email{i}Address");
            // Phones store addresses as "Name" <user@domain>.
            if (email.Length > 0)
                card.AddText("EMAIL", MailboxAddress.TryParse(email, out var parsed) ? parsed.Address : email, ("TYPE", "INTERNET"));
        }
        foreach (var (field, types) in Phones) card.AddText("TEL", C(field), ("TYPE", types));
        foreach (var kind in AddressKinds)
        {
            var parts = AddressParts.Select(p => C(kind + "Address" + p)).ToList();
            if (parts.All(p => p.Length == 0)) continue;
            var value = Join(new[] { "", "" }.Concat(parts));
            if (kind == "Other") card.Add("ADR", value);
            else card.Add("ADR", value, ("TYPE", kind == "Business" ? "WORK" : "HOME"));
        }
        if (Stored(C("Birthday")) is { } birthday) card.Add("BDAY", Format(birthday.AddHours(12), "yyyy-MM-dd"));
        if (C("Picture").Length > 0) card.Add("PHOTO", C("Picture"), ("ENCODING", "b"), ("TYPE", "JPEG"));
        if (fields.FirstOrDefault(f => f.Name == "Contacts:Categories") is { Children.Count: > 0 } categories)
            card.Add("CATEGORIES", string.Join(',', categories.Children.Select(c => VObject.Escape(c.Value ?? ""))));
        card.AddText("NICKNAME", Value(fields, "Contacts2:NickName")).AddText("NOTE", PimData.Notes(fields));
        return card.ToString();
    }

    /// <summary>The text of a stored item as a client should receive it.</summary>
    public static byte[] Write(DavItem item, int folderType)
    {
        if (item.Raw is { } raw) return raw;
        var fields = PimData.Parse(item.Data);
        var uid = item.Uid ?? $"item-{item.Id}@rjlp-mail-server";
        return Encoding.UTF8.GetBytes(FolderType.KindOf(folderType) switch
        {
            FolderKind.Contacts => WriteContact(fields, uid),
            FolderKind.Tasks => WriteTask(fields, uid),
            _ => WriteEvent(fields, uid)
        });
    }
}
