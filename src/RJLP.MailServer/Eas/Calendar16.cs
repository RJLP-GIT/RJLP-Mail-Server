using System.Buffers.Binary;
using System.Globalization;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>
/// ActiveSync 16 describes events differently from earlier versions (structured location, all-day events as
/// plain dates, occurrences named by InstanceId). Events are stored in the 14.x form and converted here.
/// </summary>
public static class Calendar16
{
    private const string Time = "yyyyMMdd'T'HHmmss'Z'";
    private const string Exceptions = "Calendar:Exceptions", InstanceId = "AirSyncBase:InstanceId", ExceptionStart = "Calendar:ExceptionStartTime";

    /// <summary>Converts the ApplicationData sent to a 16.x device.</summary>
    public static WbxmlNode ToDevice(WbxmlNode data)
    {
        var allDay = data.Str("Calendar:AllDayEvent") == "1";
        var bias = 0;
        if (allDay && data.Str("Calendar:Timezone") is { Length: > 0 } zone)
        {
            var bytes = Convert.FromBase64String(zone);
            if (bytes.Length >= 4) bias = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }
        var result = new WbxmlNode(data.Name);
        foreach (var field in data.Children)
        {
            switch (field.Name)
            {
                case "Calendar:Timezone" when allDay: break;
                case "Calendar:StartTime" or "Calendar:EndTime" when allDay && Parse(field.Value) is { } utc:
                    result.Add(new WbxmlNode(field.Name, utc.AddMinutes(-bias).AddHours(12).Date.ToString(Time, CultureInfo.InvariantCulture)));
                    break;
                case "Calendar:Location":
                    result.Add(new WbxmlNode("AirSyncBase:Location", new WbxmlNode("AirSyncBase:DisplayName", field.Value)));
                    break;
                case Exceptions:
                    result.Add(new WbxmlNode(Exceptions, field.Children.Select(e => new WbxmlNode(e.Name,
                        e.Children.Select(c => c.Name == ExceptionStart ? new WbxmlNode(InstanceId, c.Value) : c).ToList()))));
                    break;
                default: result.Add(field); break;
            }
        }
        return result;
    }

    /// <summary>Converts the fields a 16.x device sent into the stored form.</summary>
    public static List<WbxmlNode> FromDevice(List<WbxmlNode> fields)
    {
        var result = new List<WbxmlNode>();
        foreach (var field in fields)
        {
            if (field.Name == "AirSyncBase:Location")
                result.Add(new WbxmlNode("Calendar:Location", field.Str("AirSyncBase:DisplayName") ?? ""));
            else if (field.Name == Exceptions)
                result.Add(new WbxmlNode(Exceptions, field.Children.Select(e => new WbxmlNode(e.Name,
                    e.Children.Select(c => c.Name == InstanceId ? new WbxmlNode(ExceptionStart, c.Value) : c).ToList()))));
            else result.Add(field);
        }
        if (result.Any(f => f.Name == "Calendar:StartTime") && result.All(f => f.Name != "Calendar:Timezone"))
            result.Add(new WbxmlNode("Calendar:Timezone", PimForms.TimeZoneBlob(TimeZoneInfo.Utc, DateTime.UtcNow.Year)));
        return result;
    }

    private static DateTime? Parse(string text) => DateTime.TryParseExact(text, Time, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>Records a change to, or removal of, one occurrence of a repeating event.</summary>
    public static void ApplyToOccurrence(List<WbxmlNode> stored, string instance, List<WbxmlNode>? changes)
    {
        var list = stored.FirstOrDefault(f => f.Name == Exceptions);
        if (list is null) stored.Add(list = new WbxmlNode(Exceptions));
        list.Children.RemoveAll(e => e.Str(ExceptionStart) == instance);
        var exception = new WbxmlNode("Calendar:Exception", new WbxmlNode(ExceptionStart, instance));
        if (changes is null) exception.Add(new WbxmlNode("Calendar:Deleted", 1));
        else exception.Add(FromDevice(changes).Where(f => f.Name is "Calendar:Subject" or "Calendar:StartTime" or "Calendar:EndTime"
            or "Calendar:Location" or "Calendar:BusyStatus" or "Calendar:Reminder" or "AirSyncBase:Body").ToList());
        list.Add(exception);
    }
}
