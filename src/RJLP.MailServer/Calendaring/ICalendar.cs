using System.Globalization;
using System.Text;

namespace RJLP.MailServer.Calendaring;

/// <summary>Someone invited to a meeting. Status is an iCalendar PARTSTAT.</summary>
public sealed record Attendee(string Email, string Name, string Status = "NEEDS-ACTION", bool Required = true);

/// <summary>A repeat rule, as far as ActiveSync can express one. Weekdays is a mask with Sunday as bit 0.</summary>
public sealed record Repeat(string Frequency, int Interval = 1, int Weekdays = 0, int Day = 0, int Week = 0, int Month = 0,
    int Count = 0, DateTime? Until = null);

/// <summary>A meeting as carried in an iCalendar object (RFC 5545). Times are UTC; all-day events hold dates.</summary>
public sealed record Invite
{
    /// <summary>REQUEST, REPLY or CANCEL.</summary>
    public string Method { get; init; } = "REQUEST";
    /// <summary>Identifies the meeting across updates and replies.</summary>
    public string Uid { get; init; } = "";
    /// <summary>Rises with each significant change.</summary>
    public int Sequence { get; init; }
    /// <summary>Title.</summary>
    public string Subject { get; init; } = "";
    /// <summary>Where.</summary>
    public string Location { get; init; } = "";
    /// <summary>Notes.</summary>
    public string Description { get; init; } = "";
    /// <summary>Start (UTC, or the first day).</summary>
    public DateTime Start { get; init; }
    /// <summary>End (UTC, or the day after the last).</summary>
    public DateTime End { get; init; }
    /// <summary>Whole days.</summary>
    public bool AllDay { get; init; }
    /// <summary>The zone the organizer's times are in.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Utc;
    /// <summary>Organizer address.</summary>
    public string Organizer { get; init; } = "";
    /// <summary>Organizer name.</summary>
    public string OrganizerName { get; init; } = "";
    /// <summary>Invitees.</summary>
    public List<Attendee> Attendees { get; init; } = [];
    /// <summary>Repeat rule, if any.</summary>
    public Repeat? Rule { get; init; }
}

/// <summary>Reads and writes the parts of iCalendar that meetings need.</summary>
public static class ICalendar
{
    private static readonly string[] Days = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    private sealed record Property(string Name, Dictionary<string, string> Parameters, string Value)
    {
        public string Param(string name) => Parameters.GetValueOrDefault(name) ?? "";
    }

    /// <summary>Splits "NAME;PARAM=a;PARAM="b:c":value"; separators inside quotes do not count.</summary>
    private static Property? Line(string line)
    {
        var quoted = false;
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (!quoted && line[i] is ';' or ':')
            {
                parts.Add(line[start..i]);
                start = i + 1;
                if (line[i] == ':')
                {
                    var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in parts.Skip(1))
                    {
                        var equals = p.IndexOf('=');
                        if (equals > 0) parameters[p[..equals]] = p[(equals + 1)..].Trim('"');
                    }
                    return new Property(parts[0].ToUpperInvariant(), parameters, line[start..]);
                }
            }
        }
        return null;
    }

    private static string Unescape(string value)
    {
        var result = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
            if (value[i] == '\\' && i + 1 < value.Length)
                result.Append(value[++i] is 'n' or 'N' ? '\n' : value[i]);
            else result.Append(value[i]);
        return result.ToString();
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n").Replace(";", "\\;").Replace(",", "\\,");

    private static string Address(string value) => value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : value.Trim();

    private static (DateTime Utc, bool Date, TimeZoneInfo Zone)? Time(Property property)
    {
        var text = property.Value.Trim();
        if (DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return (DateTime.SpecifyKind(day, DateTimeKind.Utc), true, TimeZoneInfo.Utc);
        var utc = text.EndsWith('Z');
        if (!DateTime.TryParseExact(text.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        var zone = !utc && TimeZoneInfo.TryFindSystemTimeZoneById(property.Param("TZID"), out var found) ? found : TimeZoneInfo.Utc;
        time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(time)) time = time.AddHours(1);
        return (TimeZoneInfo.ConvertTimeToUtc(time, zone), false, zone);
    }

    private static Repeat? Rule(string value)
    {
        var parts = value.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant());
        if (parts.GetValueOrDefault("FREQ") is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY") and var _) return null;
        int Number(string key) => int.TryParse(parts.GetValueOrDefault(key), out var n) ? n : 0;
        var weekdays = 0;
        var week = Number("BYSETPOS");
        foreach (var day in (parts.GetValueOrDefault("BYDAY") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = Array.IndexOf(Days, day[^Math.Min(2, day.Length)..]);
            if (index < 0) continue;
            weekdays |= 1 << index;
            if (day.Length > 2 && int.TryParse(day[..^2], out var n)) week = n;
        }
        DateTime? until = Time(new Property("UNTIL", [], parts.GetValueOrDefault("UNTIL") ?? ""))?.Utc;
        return new Repeat(parts["FREQ"], Math.Max(1, Number("INTERVAL")), weekdays, Number("BYMONTHDAY"),
            week < 0 ? 5 : week, Number("BYMONTH"), Number("COUNT"), until);
    }

    /// <summary>The first event of a calendar object, or null if there is none that can be used.</summary>
    public static Invite? Parse(string text)
    {
        var lines = text.Replace("\r\n ", "").Replace("\r\n\t", "").Replace("\n ", "").Replace("\n\t", "")
            .Split('\n').Select(l => l.TrimEnd('\r'));
        var method = "";
        var invite = new Invite();
        DateTime? start = null, end = null;
        TimeSpan? duration = null;
        var depth = new Stack<string>();
        var found = false;
        foreach (var line in lines)
        {
            if (Line(line) is not { } p) continue;
            if (p.Name == "BEGIN") { depth.Push(p.Value.ToUpperInvariant()); continue; }
            if (p.Name == "END") { if (depth.Count > 0 && depth.Pop() == "VEVENT") break; continue; }
            if (p.Name == "METHOD") method = p.Value.Trim().ToUpperInvariant();
            if (depth.Count == 0 || depth.Peek() != "VEVENT") continue; // skips time zone and alarm blocks
            found = true;
            switch (p.Name)
            {
                case "UID": invite = invite with { Uid = p.Value.Trim() }; break;
                case "SEQUENCE": invite = invite with { Sequence = int.TryParse(p.Value, out var s) ? s : 0 }; break;
                case "SUMMARY": invite = invite with { Subject = Unescape(p.Value) }; break;
                case "LOCATION": invite = invite with { Location = Unescape(p.Value) }; break;
                case "DESCRIPTION": invite = invite with { Description = Unescape(p.Value) }; break;
                case "DTSTART" when Time(p) is { } t: start = t.Utc; invite = invite with { AllDay = t.Date, Zone = t.Zone }; break;
                case "DTEND" when Time(p) is { } t: end = t.Utc; break;
                case "DURATION":
                    try { duration = System.Xml.XmlConvert.ToTimeSpan(p.Value.Trim()); }
                    catch (FormatException) { }
                    break;
                case "RRULE": invite = invite with { Rule = Rule(p.Value) }; break;
                case "ORGANIZER": invite = invite with { Organizer = Address(p.Value), OrganizerName = p.Param("CN") }; break;
                case "ATTENDEE" when invite.Attendees.Count < 200:
                    invite.Attendees.Add(new Attendee(Address(p.Value), p.Param("CN"),
                        p.Param("PARTSTAT") is { Length: > 0 } status ? status.ToUpperInvariant() : "NEEDS-ACTION",
                        p.Param("ROLE") != "OPT-PARTICIPANT"));
                    break;
            }
        }
        if (!found || invite.Uid.Length is 0 or > 512 || start is not { } begin) return null;
        return invite with { Method = method, Start = begin, End = end ?? begin + (duration ?? (invite.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero)) };
    }

    /// <summary>Writes a calendar object with one event.</summary>
    public static string Write(Invite e)
    {
        static string Utc(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        static string Date(DateTime t) => t.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        static string Name(string name) => name.Length == 0 ? "" : $";CN=\"{name.Replace("\"", "'").ReplaceLineEndings(" ")}\"";
        static string Mail(string address) => "mailto:" + new string(address.Where(c => !char.IsControl(c)).ToArray());

        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//RJLP-Mail Server//EN", "METHOD:" + e.Method, "BEGIN:VEVENT",
            "UID:" + e.Uid.ReplaceLineEndings(""), "SEQUENCE:" + e.Sequence, "DTSTAMP:" + Utc(DateTime.UtcNow),
            e.AllDay ? "DTSTART;VALUE=DATE:" + Date(e.Start) : "DTSTART:" + Utc(e.Start),
            e.AllDay ? "DTEND;VALUE=DATE:" + Date(e.End) : "DTEND:" + Utc(e.End),
            "SUMMARY:" + Escape(e.Subject)
        };
        if (e.Location.Length > 0) lines.Add("LOCATION:" + Escape(e.Location));
        if (e.Description.Length > 0) lines.Add("DESCRIPTION:" + Escape(e.Description));
        if (e.Rule is { } r)
        {
            var rule = $"RRULE:FREQ={r.Frequency}";
            if (r.Interval > 1) rule += $";INTERVAL={r.Interval}";
            if (r.Weekdays != 0)
                rule += ";BYDAY=" + string.Join(',', Enumerable.Range(0, 7).Where(i => (r.Weekdays & 1 << i) != 0)
                    .Select(i => (r.Week == 0 ? "" : r.Week == 5 ? "-1" : r.Week.ToString()) + Days[i]));
            if (r.Day > 0) rule += $";BYMONTHDAY={r.Day}";
            if (r.Month > 0) rule += $";BYMONTH={r.Month}";
            if (r.Count > 0) rule += $";COUNT={r.Count}";
            if (r.Until is { } until) rule += ";UNTIL=" + Utc(until);
            lines.Add(rule);
        }
        lines.Add($"ORGANIZER{Name(e.OrganizerName)}:{Mail(e.Organizer)}");
        foreach (var a in e.Attendees)
            lines.Add($"ATTENDEE{Name(a.Name)};ROLE={(a.Required ? "REQ" : "OPT")}-PARTICIPANT;PARTSTAT={a.Status}" +
                      (e.Method == "REQUEST" ? ";RSVP=TRUE" : "") + ":" + Mail(a.Email));
        if (e.Method == "CANCEL") lines.Add("STATUS:CANCELLED");
        lines.AddRange(["END:VEVENT", "END:VCALENDAR"]);

        // Lines longer than 75 octets are folded, without splitting a character.
        var result = new StringBuilder();
        foreach (var line in lines)
        {
            var octets = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                if (octets + rune.Utf8SequenceLength > 73) { result.Append("\r\n "); octets = 1; }
                result.Append(rune.ToString());
                octets += rune.Utf8SequenceLength;
            }
            result.Append("\r\n");
        }
        return result.ToString();
    }
}
