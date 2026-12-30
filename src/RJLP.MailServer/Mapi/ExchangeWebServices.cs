using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// The two Exchange Web Services Outlook uses beside MAPI: free/busy (MS-OXWAVLS) and out-of-office
/// (MS-OXWOOF). Nothing else of EWS is offered.
/// </summary>
public static class ExchangeWebServices
{
    public const string Path = "/EWS/Exchange.asmx";

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace M = "http://schemas.microsoft.com/exchange/services/2006/messages";
    private static readonly XNamespace T = "http://schemas.microsoft.com/exchange/services/2006/types";

    public static async Task HandleAsync(HttpContext http, ServerOptions options, Authenticator auth, MailStore store)
    {
        if (!options.Mapi.Enabled)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // Outlook sends no Origin. A web page using a browser's remembered password would.
        if (http.Request.Headers.Origin.Count > 0)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (await EasEndpoint.AuthenticateAsync(http, options, auth, Protocol.Imap, "Outlook") is not { } user) return;

        using var body = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0 && body.Length <= 128 * 1024)
            body.Write(chunk, 0, read);
        body.Position = 0;
        var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Ews");

        XElement? answer = null;
        try
        {
            // The default reader refuses DTDs, so entities cannot be expanded.
            using var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var request = XDocument.Load(reader).Root?.Element(Soap + "Body")?.Elements().FirstOrDefault();
            log.LogDebug("EWS {Operation} for {Email}", ServerHost.Printable(request?.Name.LocalName), user.Email);
            answer = request?.Name.LocalName switch
            {
                "GetUserOofSettingsRequest" => GetOof(store, user),
                "SetUserOofSettingsRequest" => SetOof(store, user, request),
                "GetUserAvailabilityRequest" => Availability(store, request),
                _ => null
            };
            if (answer is null)
                log.LogWarning("EWS operation {Operation} from {Email} is not supported",
                    ServerHost.Printable(request?.Name.LocalName), user.Email);
        }
        catch (Exception e) when (e is XmlException or FormatException or ArgumentException or OverflowException or InvalidTimeZoneException)
        {
            log.LogWarning("EWS request from {Email} could not be read: {Reason}", user.Email, e.Message);
        }

        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "soap", Soap),
            new XAttribute(XNamespace.Xmlns + "m", M), new XAttribute(XNamespace.Xmlns + "t", T),
            new XElement(Soap + "Header", new XElement(T + "ServerVersionInfo",
                new XAttribute("MajorVersion", 15), new XAttribute("MinorVersion", 0),
                new XAttribute("MajorBuildNumber", 847), new XAttribute("MinorBuildNumber", 4040))),
            new XElement(Soap + "Body", answer ?? new XElement(Soap + "Fault",
                new XElement("faultcode", "soap:Client"), new XElement("faultstring", "That request is not supported."))));
        if (answer is null) http.Response.StatusCode = StatusCodes.Status500InternalServerError;
        http.Response.ContentType = "text/xml; charset=utf-8";
        await http.Response.WriteAsync("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting),
            http.RequestAborted);
    }

    private static XElement Success(XNamespace ns) => new(ns + "ResponseMessage", new XAttribute("ResponseClass", "Success"),
        new XElement(ns + "ResponseCode", "NoError"));

    private static string Time(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime ReadTime(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static XElement GetOof(MailStore store, User user)
    {
        var s = OofSettings.Load(store, user.Id);
        var start = s.Start ?? DateTime.UtcNow.Date.AddDays(1);
        return new XElement(M + "GetUserOofSettingsResponse", Success(M),
            new XElement(T + "OofSettings",
                new XElement(T + "OofState", s.State switch { 1 => "Enabled", 2 => "Scheduled", _ => "Disabled" }),
                new XElement(T + "ExternalAudience", !s.External ? "None" : s.KnownOnly ? "Known" : "All"),
                new XElement(T + "Duration", new XElement(T + "StartTime", Time(start) + "Z"),
                    new XElement(T + "EndTime", Time(s.End ?? start.AddDays(1)) + "Z")),
                new XElement(T + "InternalReply", new XElement(T + "Message", s.InternalMessage)),
                new XElement(T + "ExternalReply", new XElement(T + "Message", s.ExternalMessage))),
            new XElement(M + "AllowExternalOof", "All"));
    }

    private static XElement SetOof(MailStore store, User user, XElement request)
    {
        // The mailbox named in the request is ignored: a person sets only their own replies.
        var settings = request.Element(T + "UserOofSettings") ?? throw new ArgumentException("No settings.");
        var state = (string?)settings.Element(T + "OofState") switch { "Enabled" => 1, "Scheduled" => 2, _ => 0 };
        var audience = (string?)settings.Element(T + "ExternalAudience") ?? "None";
        var duration = settings.Element(T + "Duration");
        // Outlook sends the message as HTML; replies are sent as plain text.
        string Plain(string name)
        {
            var text = (string?)settings.Element(T + name)?.Element(T + "Message") ?? "";
            if (!text.Contains('<')) return text;
            var limit = TimeSpan.FromSeconds(1);
            text = System.Text.RegularExpressions.Regex.Replace(text, "(?is)<(style|head)[^>]*>.*?</\\1>", "",
                System.Text.RegularExpressions.RegexOptions.None, limit);
            text = System.Text.RegularExpressions.Regex.Replace(text, "(?i)<br[^>]*>|</p>|</div>", "\n",
                System.Text.RegularExpressions.RegexOptions.None, limit);
            text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", "",
                System.Text.RegularExpressions.RegexOptions.None, limit);
            return System.Net.WebUtility.HtmlDecode(text).Trim();
        }
        DateTime? At(string name) => (string?)duration?.Element(T + name) is { Length: > 0 } text ? ReadTime(text) : null;
        try
        {
            new OofSettings(state, At("StartTime"), At("EndTime"), Plain("InternalReply"), audience != "None",
                Plain("ExternalReply"), audience == "Known").Save(store, user.Id);
        }
        catch (ArgumentException e)
        {
            return new XElement(M + "SetUserOofSettingsResponse",
                new XElement(M + "ResponseMessage", new XAttribute("ResponseClass", "Error"),
                    new XElement(M + "MessageText", e.Message),
                    new XElement(M + "ResponseCode", "ErrorInvalidScheduledOofDuration")));
        }
        return new XElement(M + "SetUserOofSettingsResponse", Success(M));
    }

    /// <summary>The time zone a request describes by its offset and change rules.</summary>
    private static TimeZoneInfo Zone(XElement? zone)
    {
        if (zone is null) return TimeZoneInfo.Utc;
        var bias = (int?)zone.Element(T + "Bias") ?? 0;
        var standard = zone.Element(T + "StandardTime");
        var daylight = zone.Element(T + "DaylightTime");
        var offset = TimeSpan.FromMinutes(-(bias + ((int?)standard?.Element(T + "Bias") ?? 0)));
        var saving = TimeSpan.FromMinutes(-(bias + ((int?)daylight?.Element(T + "Bias") ?? 0))) - offset;
        if (saving == TimeSpan.Zero || (int?)standard?.Element(T + "Month") is null or 0 || (int?)daylight?.Element(T + "Month") is null or 0)
            return TimeZoneInfo.CreateCustomTimeZone("request", offset, null, null);

        TimeZoneInfo.TransitionTime Change(XElement e) => TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            new DateTime(1, 1, 1).Add(TimeSpan.Parse((string)e.Element(T + "Time")!, CultureInfo.InvariantCulture)),
            (int)e.Element(T + "Month")!, (int)e.Element(T + "DayOrder")!,
            Enum.Parse<DayOfWeek>((string)e.Element(T + "DayOfWeek")!));
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date,
            saving, Change(daylight!), Change(standard!));
        return TimeZoneInfo.CreateCustomTimeZone("request", offset, null, null, null, [rule]);
    }

    private static XElement Availability(MailStore store, XElement request)
    {
        var zone = Zone(request.Element(T + "TimeZone") ?? request.Element(M + "TimeZone"));
        var view = request.Element(T + "FreeBusyViewOptions") ?? request.Element(M + "FreeBusyViewOptions")
            ?? throw new ArgumentException("No time window.");
        var window = view.Element(T + "TimeWindow") ?? throw new ArgumentException("No time window.");
        DateTime Utc(string name)
        {
            var local = DateTime.SpecifyKind(DateTime.Parse((string)window.Element(T + name)!, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal), DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }
        var from = Utc("StartTime");
        var to = Utc("EndTime");
        if (to <= from || to - from > TimeSpan.FromDays(100)) throw new ArgumentException("The time window is too long.");
        var interval = Math.Clamp((int?)view.Element(T + "MergedFreeBusyIntervalInMinutes") ?? 30, 5, 1440);

        var responses = new XElement(M + "FreeBusyResponseArray");
        var people = (request.Element(M + "MailboxDataArray") ?? request.Element(T + "MailboxDataArray"))?.Elements() ?? [];
        foreach (var person in people.Take(100))
        {
            var address = (string?)person.Element(T + "Email")?.Element(T + "Address") ?? "";
            if (store.FindRecipient(address) is not { } other)
            {
                responses.Add(new XElement(M + "FreeBusyResponse",
                    new XElement(M + "ResponseMessage", new XAttribute("ResponseClass", "Error"),
                        new XElement(M + "MessageText", "There is no such mailbox here."),
                        new XElement(M + "ResponseCode", "ErrorMailRecipientNotFound")),
                    new XElement(M + "FreeBusyView", new XElement(T + "FreeBusyViewType", "None"))));
                continue;
            }
            // Only when someone is busy is told, never what they are doing.
            var events = store.Folders(other.Id)
                .Where(f => FolderType.KindOf(f.Type) == FolderKind.Calendar)
                .SelectMany(f => store.Items(other.Id, f.Id))
                .SelectMany(i => Recurrence.Occurrences(PimData.Parse(i.Data), from, to))
                .Where(o => o.Busy != 0)
                .OrderBy(o => o.Start).Take(1000).ToList();
            var slots = Enumerable.Range(0, (int)Math.Ceiling((to - from).TotalMinutes / interval)).Select(n =>
            {
                var start = from.AddMinutes((double)n * interval);
                var codes = events.Where(o => o.Start < start.AddMinutes(interval) && o.End > start).Select(o => o.Busy).ToList();
                // 1 tentative, 2 busy, 3 away; the firmest wins.
                return codes.Count == 0 ? '0' : codes.Contains(3) ? '3' : codes.Contains(2) ? '2' : '1';
            });
            responses.Add(new XElement(M + "FreeBusyResponse", Success(M),
                new XElement(M + "FreeBusyView",
                    new XElement(T + "FreeBusyViewType", "FreeBusyMerged"),
                    new XElement(T + "MergedFreeBusy", new string(slots.ToArray())),
                    new XElement(T + "CalendarEventArray", events.Select(o => new XElement(T + "CalendarEvent",
                        new XElement(T + "StartTime", Time(TimeZoneInfo.ConvertTimeFromUtc(o.Start, zone))),
                        new XElement(T + "EndTime", Time(TimeZoneInfo.ConvertTimeFromUtc(o.End, zone))),
                        new XElement(T + "BusyType", o.Busy switch { 1 => "Tentative", 3 => "OOF", _ => "Busy" })))))));
        }
        return new XElement(M + "GetUserAvailabilityResponse", responses);
    }
}
