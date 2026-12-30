using System.Globalization;
using System.Text;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Translates a repeating appointment between the stored ActiveSync fields and the AppointmentRecur value
/// Outlook uses (MS-OXOCAL 2.2.1.44). Dates in that value are minutes since 1601 in the appointment's zone.
/// </summary>
public static class MapiRecurrence
{
    private const string Stamp = "yyyyMMdd'T'HHmmss'Z'";
    private static readonly DateTime Epoch = new(1601, 1, 1);
    private const uint NeverEnds = 0x5AE980DF;

    private static uint Minutes(DateTime t) => (uint)Math.Clamp((t - Epoch).TotalMinutes, 0, uint.MaxValue);
    private static DateTime At(uint minutes) => Epoch.AddMinutes(Math.Min(minutes, NeverEnds));

    private static DateTime? Parse(string? text) => DateTime.TryParseExact(text, Stamp, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    private static string Format(DateTime utc) => utc.ToString(Stamp, CultureInfo.InvariantCulture);

    private static DateTime Local(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    private static DateTime Utc(DateTime local, TimeZoneInfo zone)
    {
        var time = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(time)) time = time.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(time, zone);
    }

    /// <summary>The AppointmentRecur value, or null if the fields do not repeat.</summary>
    public static byte[]? Write(List<WbxmlNode> fields, DateTime start, DateTime end, TimeZoneInfo zone)
    {
        if (fields.FirstOrDefault(f => f.Name == "Calendar:Recurrence") is not { } rule) return null;
        var first = Local(start, zone);
        var (occurrences, until) = (rule.Int("Calendar:Occurrences"), Parse(rule.Str("Calendar:Until")));
        uint endType, endDate, count = 10;
        if (occurrences > 0)
        {
            endType = 0x2022;
            count = (uint)occurrences;
            endDate = Minutes(Calendaring.Recurrence.Occurrences(
                fields.Where(f => f.Name != "Calendar:Exceptions").ToList(), DateTime.MinValue, DateTime.MaxValue)
                .Select(o => Local(o.Start, zone).Date).DefaultIfEmpty(first.Date).Last());
        }
        else if (until is { } u)
        {
            endType = 0x2021;
            endDate = Minutes(Local(u, zone).Date);
        }
        else
        {
            endType = 0x2023;
            endDate = NeverEnds;
        }

        var exceptions = fields.FirstOrDefault(f => f.Name == "Calendar:Exceptions")?.Children ?? [];
        var parsed = exceptions.Select(e => (Node: e, Original: Parse(e.Str("Calendar:ExceptionStartTime"))))
            .Where(e => e.Original is not null).Select(e => (e.Node, Original: Local(e.Original!.Value, zone))).ToList();
        var deleted = parsed.Select(e => Minutes(e.Original.Date)).Distinct().Order().ToList();
        var modified = parsed.Where(e => e.Node.Str("Calendar:Deleted") != "1").OrderBy(e => e.Original).Select(e =>
        {
            var from = Parse(e.Node.Str("Calendar:StartTime")) is { } s ? Local(s, zone) : e.Original;
            var to = Parse(e.Node.Str("Calendar:EndTime")) is { } f ? Local(f, zone) : from + (end - start);
            return (Start: from, End: to, e.Original, e.Node);
        }).ToList();

        var w = new MapiWriter();
        Pattern(w, rule, first, 0, endType, count, endDate, deleted, modified.Select(m => Minutes(m.Start.Date)).ToList());

        var offset = (uint)first.TimeOfDay.TotalMinutes;
        w.U32(0x3006).U32(0x3008).U32(offset).U32(offset + (uint)Math.Max(0, (end - start).TotalMinutes)).U16(modified.Count);
        foreach (var m in modified)
        {
            var (subject, location) = (m.Node.Str("Calendar:Subject"), m.Node.Str("Calendar:Location"));
            int? Number(string name) => int.TryParse(m.Node.Str("Calendar:" + name), out var n) ? n : null;
            var (reminder, busy, allDay) = (Number("Reminder"), Number("BusyStatus"), Number("AllDayEvent"));
            var flags = (subject is null ? 0 : 0x0001) | (reminder is null ? 0 : 0x000C) | (location is null ? 0 : 0x0010) |
                        (busy is null ? 0 : 0x0020) | (allDay is null ? 0 : 0x0080);
            w.U32(Minutes(m.Start)).U32(Minutes(m.End)).U32(Minutes(m.Original)).U16(flags);
            void Text(string text)
            {
                var bytes = Encoding.Latin1.GetBytes(text);
                w.U16(bytes.Length + 1).U16(bytes.Length).Bytes(bytes);
            }
            if (subject is not null) Text(subject);
            if (reminder is { } lead) w.U32((uint)Math.Max(0, lead)).U32(lead >= 0 ? 1u : 0);
            if (location is not null) Text(location);
            if (busy is { } status) w.U32((uint)status);
            if (allDay is { } whole) w.U32((uint)whole);
        }
        w.U32(0);
        foreach (var m in modified)
        {
            var (subject, location) = (m.Node.Str("Calendar:Subject"), m.Node.Str("Calendar:Location"));
            w.U32(0);
            if (subject is null && location is null) continue;
            w.U32(Minutes(m.Start)).U32(Minutes(m.End)).U32(Minutes(m.Original));
            foreach (var text in new[] { subject, location })
                if (text is not null) w.U16(text.Length).Bytes(Encoding.Unicode.GetBytes(text));
            w.U32(0);
        }
        return w.U32(0).ToArray();
    }

    // The RecurrencePattern structure (MS-OXOCAL 2.2.1.44.1), shared by appointments and tasks.
    private static void Pattern(MapiWriter w, WbxmlNode rule, DateTime first, int sliding, uint endType, uint count,
        uint endDate, List<uint> deleted, List<uint> modified)
    {
        var type = rule.Int("Calendar:Type");
        var interval = Math.Max(1, rule.Int("Calendar:Interval", 1));
        var weekdays = rule.Int("Calendar:DayOfWeek", 1 << (int)first.DayOfWeek);
        var (frequency, pattern) = type switch { 0 => (0x200A, 0), 1 => (0x200B, 1), 2 => (0x200C, 2), 3 => (0x200C, 3), 5 => (0x200D, 2), _ => (0x200D, 3) };
        var period = type switch { 0 => interval * 1440, 5 or 6 => interval * 12, _ => interval };

        var startDay = Minutes(first.Date);
        long firstDateTime;
        if (frequency == 0x200A) firstDateTime = startDay % period;
        else if (frequency == 0x200B)
            firstDateTime = Minutes(first.Date.AddDays(-(int)first.DayOfWeek)) % (period * 10080L);
        else
        {
            var months = (first.Year - 1601) * 12 + first.Month - 1;
            firstDateTime = Minutes(Epoch.AddMonths(months % period));
        }

        w.U16(0x3004).U16(0x3004).U16(frequency).U16(pattern).U16(0)
            .U32((uint)firstDateTime).U32((uint)period).U32((uint)sliding);
        if (pattern == 1) w.U32((uint)weekdays);
        else if (pattern == 2) w.U32((uint)rule.Int("Calendar:DayOfMonth", first.Day));
        else if (pattern == 3) w.U32((uint)weekdays).U32((uint)rule.Int("Calendar:WeekOfMonth", 1));
        w.U32(endType).U32(count).U32(0).U32((uint)deleted.Count);
        foreach (var day in deleted) w.U32(day);
        w.U32((uint)modified.Count);
        foreach (var day in modified) w.U32(day);
        w.U32(startDay).U32(endDate);
    }

    /// <summary>A repeating task's pattern, or null if the fields do not repeat.</summary>
    public static byte[]? WriteTask(List<WbxmlNode> fields)
    {
        if (fields.FirstOrDefault(f => f.Name == "Tasks:Recurrence") is not { } task) return null;
        var rule = new WbxmlNode("Calendar:Recurrence",
            task.Children.Select(c => new WbxmlNode("Calendar:" + c.Name["Tasks:".Length..], c.Value)));
        var first = (When(task.Str("Tasks:Start")) ?? DateTime.UtcNow).Date;
        var (occurrences, until) = (task.Int("Tasks:Occurrences"), When(task.Str("Tasks:Until")));
        uint endType = 0x2023, endDate = NeverEnds, count = 10;
        if (occurrences > 0)
        {
            (endType, count) = (0x2022, (uint)occurrences);
            var series = new List<WbxmlNode> { new("Calendar:StartTime", Format(first)), new("Calendar:EndTime", Format(first)), rule };
            endDate = Minutes(Calendaring.Recurrence.Occurrences(series, DateTime.MinValue, DateTime.MaxValue)
                .Select(o => o.Start.Date).DefaultIfEmpty(first).Last());
        }
        else if (until is { } last) (endType, endDate) = (0x2021, Minutes(last.Date));
        var w = new MapiWriter();
        Pattern(w, rule, first, task.Int("Tasks:Regenerate"), endType, count, endDate, [], []);
        return w.ToArray();
    }

    private static DateTime? When(string? text) => DateTime.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : Parse(text);

    /// <summary>The stored field for a task's pattern.</summary>
    public static WbxmlNode ReadTask(byte[] value)
    {
        var p = ReadPattern(new MapiReader(value));
        var task = new WbxmlNode("Tasks:Recurrence",
            p.Rule.Children.Select(c => new WbxmlNode("Tasks:" + c.Name["Calendar:".Length..], c.Value)));
        const string stamp = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        task.Add(new WbxmlNode("Tasks:Start", p.Start.ToString(stamp, CultureInfo.InvariantCulture)));
        if (p.EndType == 0x2022) task.Add(new WbxmlNode("Tasks:Occurrences", p.Count));
        else if (p.EndType == 0x2021) task.Add(new WbxmlNode("Tasks:Until", At(p.EndDate).ToString(stamp, CultureInfo.InvariantCulture)));
        task.Add(new WbxmlNode("Tasks:Regenerate", p.Sliding), new WbxmlNode("Tasks:DeadOccur", 0));
        return task;
    }

    // The rule without its end, which appointments and tasks write differently.
    private static (WbxmlNode Rule, DateTime Start, uint EndType, uint Count, uint EndDate, int Sliding, List<uint> Deleted)
        ReadPattern(MapiReader r)
    {
        static WbxmlNode C(string name, object v) => new("Calendar:" + name, v);
        r.Bytes(4);
        var frequency = r.U16();
        var pattern = r.U16();
        r.U16();
        r.U32();
        var period = (int)r.U32();
        var sliding = (int)r.U32();
        int days = 0, dayOfMonth = 0, week = 0;
        if (pattern == 1) days = (int)r.U32();
        else if (pattern is 2 or 4) dayOfMonth = (int)r.U32();
        else if (pattern == 3)
        {
            days = (int)r.U32();
            week = (int)r.U32();
        }
        var endType = r.U32();
        var count = r.U32();
        r.U32();
        var deletedCount = r.U32();
        if (deletedCount > 2000) throw new InvalidDataException("Too many exceptions.");
        var deleted = Enumerable.Range(0, (int)deletedCount).Select(_ => r.U32()).ToList();
        var modifiedCount = r.U32();
        if (modifiedCount > 2000) throw new InvalidDataException("Too many exceptions.");
        r.Bytes((int)modifiedCount * 4);
        var startDate = At(r.U32());
        var endDate = r.U32();

        var type = (frequency, pattern) switch
        {
            (0x200A, _) => 0, (0x200B, _) => 1, (0x200C, 3) => 3, (0x200C, _) => 2, (0x200D, 3) => 6, _ => 5
        };
        var interval = type switch { 0 => Math.Max(1, period / 1440), 5 or 6 => Math.Max(1, period / 12), _ => Math.Max(1, period) };
        // "Every weekday" is written by Outlook as daily with a weekly pattern; here that is weekly.
        if (type == 0 && pattern == 1) (type, interval) = (1, 1);
        var rule = new WbxmlNode("Calendar:Recurrence", C("Type", type), C("Interval", interval));
        if (type is 1 or 3 or 6) rule.Add(C("DayOfWeek", days));
        if (type is 3 or 6) rule.Add(C("WeekOfMonth", week));
        if (type is 2 or 5) rule.Add(C("DayOfMonth", dayOfMonth == 31 ? startDate.Day : dayOfMonth));
        if (type is 5 or 6) rule.Add(C("MonthOfYear", startDate.Month));
        return (rule, startDate, endType, count, endDate, sliding, deleted);
    }

    /// <summary>The stored fields for a value Outlook wrote: the rule and its exceptions.</summary>
    public static List<WbxmlNode> Read(byte[] value, TimeZoneInfo zone)
    {
        static WbxmlNode C(string name, object v) => new("Calendar:" + name, v);
        var r = new MapiReader(value);
        var p = ReadPattern(r);
        var (rule, deleted) = (p.Rule, p.Deleted);
        if (p.EndType == 0x2022) rule.Add(C("Occurrences", p.Count));
        else if (p.EndType == 0x2021) rule.Add(C("Until", Format(Utc(At(p.EndDate).AddDays(1).AddMinutes(-1), zone))));
        r.U32();
        r.U32();
        var offset = r.U32();
        r.U32();
        var exceptionCount = r.U16();

        var changed = new List<WbxmlNode>();
        var changedDays = new HashSet<DateTime>();
        for (var i = 0; i < exceptionCount; i++)
        {
            var start = At(r.U32());
            var end = At(r.U32());
            var original = At(r.U32());
            var flags = r.U16();
            string Text()
            {
                r.U16();
                return Encoding.Latin1.GetString(r.Bytes(r.U16()));
            }
            var node = new WbxmlNode("Calendar:Exception", C("ExceptionStartTime", Format(Utc(original, zone))),
                C("StartTime", Format(Utc(start, zone))), C("EndTime", Format(Utc(end, zone))));
            if ((flags & 0x0001) != 0) node.Add(C("Subject", Text()));
            if ((flags & 0x0002) != 0) r.U32(); // meeting type
            uint? lead = (flags & 0x0004) != 0 ? r.U32() : null;
            uint? on = (flags & 0x0008) != 0 ? r.U32() : null;
            if (on == 1) node.Add(C("Reminder", lead ?? 15));
            else if (on == 0) node.Add(C("Reminder", -1));
            if ((flags & 0x0010) != 0) node.Add(C("Location", Text()));
            if ((flags & 0x0020) != 0) node.Add(C("BusyStatus", r.U32()));
            if ((flags & 0x0040) != 0) r.U32(); // attachment
            if ((flags & 0x0080) != 0) node.Add(C("AllDayEvent", r.U32()));
            if ((flags & 0x0100) != 0) r.U32(); // colour
            changed.Add(node);
            changedDays.Add(original.Date);
        }
        foreach (var day in deleted.Select(At).Where(d => !changedDays.Contains(d.Date)))
            changed.Add(new WbxmlNode("Calendar:Exception", C("Deleted", 1),
                C("ExceptionStartTime", Format(Utc(day.Date.AddMinutes(offset), zone)))));
        return changed.Count == 0 ? [rule] : [rule, new WbxmlNode("Calendar:Exceptions", changed)];
    }
}
