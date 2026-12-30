using System.Globalization;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Calendaring;

/// <summary>Works out when a stored event happens within a period, for free/busy answers.</summary>
public static class Recurrence
{
    private const string Time = "yyyyMMdd'T'HHmmss'Z'";

    private static DateTime? Parse(string? text) => DateTime.TryParseExact(text, Time, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>
    /// Start, end and busy status of each occurrence overlapping [from, to). Deleted occurrences are left out.
    /// Repeats are stepped in UTC, so around a daylight saving change they may be an hour out.
    /// </summary>
    public static IEnumerable<(DateTime Start, DateTime End, int Busy)> Occurrences(List<WbxmlNode> fields, DateTime from, DateTime to)
    {
        string? Field(string name) => fields.FirstOrDefault(f => f.Name == "Calendar:" + name)?.Value;
        if (Parse(Field("StartTime")) is not { } start) yield break;
        var length = (Parse(Field("EndTime")) ?? start) - start;
        var busy = int.TryParse(Field("BusyStatus"), out var b) ? b : 2;
        if (fields.FirstOrDefault(f => f.Name == "Calendar:Recurrence") is not { } rule)
        {
            if (start < to && start + length > from) yield return (start, start + length, busy);
            yield break;
        }

        var deleted = fields.FirstOrDefault(f => f.Name == "Calendar:Exceptions")?.Children
            .Where(e => e.Str("Calendar:Deleted") == "1").Select(e => e.Str("Calendar:ExceptionStartTime")).ToHashSet() ?? [];
        var type = rule.Int("Calendar:Type");
        var interval = Math.Max(1, rule.Int("Calendar:Interval", 1));
        var weekdays = rule.Int("Calendar:DayOfWeek", 1 << (int)start.DayOfWeek);
        var week = rule.Int("Calendar:WeekOfMonth");
        var limit = rule.Int("Calendar:Occurrences", int.MaxValue);
        var until = Parse(rule.Str("Calendar:Until")) ?? DateTime.MaxValue;
        var count = 0;

        for (var day = start; day < to && day <= until && count < limit && day < start.AddYears(20); day = day.AddDays(1))
        {
            var days = (day.Date - start.Date).Days;
            var months = (day.Year - start.Year) * 12 + day.Month - start.Month;
            var onWeekday = (weekdays & 1 << (int)day.DayOfWeek) != 0;
            var nth = (day.Day - 1) / 7 + 1;
            var inWeek = week == 5 ? day.Day + 7 > DateTime.DaysInMonth(day.Year, day.Month) : nth == week;
            var matches = type switch
            {
                0 => days % interval == 0,
                1 => (days + (int)start.DayOfWeek) / 7 % interval == 0 && onWeekday,
                2 => months % interval == 0 && day.Day == start.Day,
                3 => months % interval == 0 && onWeekday && inWeek,
                5 => months % (12 * interval) == 0 && day.Day == start.Day,
                6 => months % (12 * interval) == 0 && onWeekday && inWeek,
                _ => false
            };
            if (!matches) continue;
            count++;
            if (day + length > from && !deleted.Contains(day.ToString(Time, CultureInfo.InvariantCulture)))
                yield return (day, day + length, busy);
        }
    }
}
