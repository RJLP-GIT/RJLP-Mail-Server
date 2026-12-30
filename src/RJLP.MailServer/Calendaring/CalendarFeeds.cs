using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Calendaring;

/// <summary>
/// Calendars followed from web addresses, and calendars shared as read-only links. A followed calendar is an
/// ordinary calendar folder, so phones and Outlook get it, whose contents are replaced at each refresh.
/// </summary>
public sealed class CalendarFeeds : BackgroundService
{
    private const int MostPerMailbox = 10, MostBytes = 5 * 1024 * 1024, MostEvents = 5000;
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    private readonly MailStore _store;
    private readonly ILogger<CalendarFeeds> _log;
    private readonly SemaphoreSlim _turn = new(1);
    private readonly HttpClient _web;

    /// <summary>Set up once for the server.</summary>
    public CalendarFeeds(MailStore store, ILogger<CalendarFeeds> log)
    {
        _store = store;
        _log = log;
        _web = new HttpClient(new SocketsHttpHandler { ConnectCallback = ConnectAsync, MaxAutomaticRedirections = 4, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MostBytes
        };
        _web.DefaultRequestHeaders.UserAgent.ParseAdd("RJLP-Mail-Server");
        Fetch = (url, ct) => _web.GetStringAsync(url, ct);
    }

    /// <summary>Reads an address. Replaced in tests, which have no public web server.</summary>
    public Func<Uri, CancellationToken, Task<string>> Fetch { get; set; }

    // People choose the address, so it must not reach the server itself or the network it sits in. The check
    // is made on the address actually connected to, which covers redirects and names that change their answer.
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await System.Net.Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var address = addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).FirstOrDefault(IsPublic)
            ?? throw new HttpRequestException("That address is not on the public internet.");
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static bool IsPublic(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return false;
        if (b.Length == 16) return !(b[0] == 0x20 && b[1] == 0x02 || b[0] == 0 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B ||
            address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast);
        return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 100 && b[1] is >= 64 and < 128 || b[0] == 169 && b[1] == 254 ||
                 b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168);
    }

    private static Uri Address(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text[9..];
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0 && text.Length <= 2000
            ? url : throw new ArgumentException("Enter a web address beginning https:// or webcal://");
    }

    /// <summary>Makes a calendar that follows an address, and reads it for the first time.</summary>
    public async Task<Subscription> SubscribeAsync(User user, string? name, string? address, CancellationToken ct)
    {
        var url = Address(address);
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 200 || name.Any(char.IsControl)) throw new ArgumentException("Enter a name.");
        if (_store.Subscriptions(user.Id).Count >= MostPerMailbox) throw new ArgumentException($"A mailbox can follow {MostPerMailbox} calendars.");
        if (_store.FolderNameTaken(user.Id, 0, name)) throw new ArgumentException("A folder with that name already exists.");
        var folder = _store.CreateFolder(user.Id, 0, name, FolderType.UserCalendar);
        _store.AddSubscription(user.Id, folder, url.AbsoluteUri);
        var subscription = _store.Subscriptions(user.Id).First(s => s.FolderId == folder);
        await RefreshAsync(subscription, ct);
        return _store.Subscriptions(user.Id).First(s => s.FolderId == folder);
    }

    /// <summary>Reads a followed calendar again. A failure is recorded, and the events already there stay.</summary>
    public async Task RefreshAsync(Subscription subscription, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            var text = await Fetch(Address(subscription.Url), ct);
            if (text.Length > MostBytes) throw new ArgumentException("The calendar is too large.");
            Replace(subscription, text);
            _store.Refreshed(subscription.FolderId, "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _store.Refreshed(subscription.FolderId, ex.Message);
            _log.LogInformation("Calendar {Url} could not be read: {Error}", subscription.Url, ex.Message);
        }
        finally { _turn.Release(); }
    }

    // Unchanged events are left alone, so that phones only fetch what changed.
    private void Replace(Subscription subscription, string text)
    {
        var calendar = VObject.Parse(text.TrimStart('\uFEFF'));
        if (calendar is null || calendar.Name != "VCALENDAR") throw new ArgumentException("That address does not give a calendar.");
        var owner = _store.GetUser(subscription.UserId)!;
        var zones = calendar.Children.Where(c => c.Name == "VTIMEZONE").ToList();
        var have = new Dictionary<string, PimItem>();
        foreach (var item in _store.Items(owner.Id, subscription.FolderId))
            if (!have.TryAdd(PimData.Parse(item.Data).FirstOrDefault(f => f.Name == "Calendar:UID")?.Value ?? "", item))
                _store.DeleteItem(owner.Id, item.Id);
        var seen = new HashSet<string>();
        foreach (var group in calendar.Children.Where(c => c.Name == "VEVENT").GroupBy(c => c.Text("UID")).Take(MostEvents))
        {
            var single = new VObject("VCALENDAR");
            single.Children.AddRange(zones);
            single.Children.AddRange(group);
            List<WbxmlNode> fields;
            try { fields = DavConvert.ReadEvent(single, owner, []); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { continue; }
            var uid = fields.FirstOrDefault(f => f.Name == "Calendar:UID")?.Value ?? "";
            if (uid.Length == 0 || !seen.Add(uid)) continue;
            // Someone else's events: nobody to invite or answer, no alarms, and they do not make the owner busy.
            fields.RemoveAll(f => f.Name is "Calendar:Attendees" or "Calendar:OrganizerEmail" or "Calendar:OrganizerName" or
                "Calendar:MeetingStatus" or "Calendar:ResponseType" or "Calendar:ResponseRequested" or "Calendar:Reminder" or
                "Calendar:BusyStatus");
            fields.Add(new WbxmlNode("Calendar:MeetingStatus", 0));
            fields.Add(new WbxmlNode("Calendar:BusyStatus", 0));
            if (!have.TryGetValue(uid, out var old)) _store.AddItem(owner.Id, subscription.FolderId, PimData.Serialize(fields));
            else if (Comparable(PimData.Parse(old.Data)) != Comparable(fields)) _store.UpdateItem(owner.Id, old.Id, PimData.Serialize(fields));
        }
        foreach (var (uid, item) in have)
            if (!seen.Contains(uid)) _store.DeleteItem(owner.Id, item.Id);
    }

    private static string Comparable(List<WbxmlNode> fields) =>
        Convert.ToBase64String(PimData.Serialize([.. fields.Where(f => f.Name != "Calendar:DtStamp").OrderBy(f => f.Name, StringComparer.Ordinal)]));

    /// <summary>A new secret for a link.</summary>
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /// <summary>A shared calendar as a file. Guests and reminders are never given out, nor what private events are.</summary>
    public string? Export(string token)
    {
        if (_store.PublicationOf(token) is not { } publication ||
            _store.GetFolder(publication.UserId, publication.FolderId) is not { } folder ||
            _store.GetUser(publication.UserId) is not { Enabled: true }) return null;
        var calendar = new VObject("VCALENDAR").Add("VERSION", "2.0").Add("PRODID", "-//RJLP-Mail Server//EN")
            .AddText("X-WR-CALNAME", folder.Name);
        var zones = new HashSet<string>();
        foreach (var item in _store.Items(publication.UserId, folder.Id))
        {
            var fields = PimData.Parse(item.Data);
            var hidden = publication.BusyOnly || fields.FirstOrDefault(f => f.Name == "Calendar:Sensitivity")?.Value is "2" or "3";
            // The uid of the server's own item number stands in for events that never had one.
            if (VObject.Parse(DavConvert.WriteEvent(fields, $"{folder.Id}-{item.Id}")) is not { } one) continue;
            foreach (var child in one.Children)
            {
                if (child.Name == "VTIMEZONE" && !zones.Add(child.Text("TZID"))) continue;
                if (child.Name == "VEVENT")
                {
                    child.Children.Clear();
                    child.Properties.RemoveAll(p => p.Name is "ORGANIZER" or "ATTENDEE" || hidden && p.Name is "SUMMARY" or "LOCATION" or "DESCRIPTION" or "CATEGORIES");
                    if (hidden) child.Add("SUMMARY", "Busy");
                }
                calendar.Children.Add(child);
            }
        }
        return calendar.ToString();
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var due = DateTime.UtcNow - Every;
                    foreach (var subscription in _store.Subscriptions().Where(s => s.Refreshed < due.Ticks))
                        await RefreshAsync(subscription, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { _log.LogWarning(ex, "Refreshing calendars failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _web.Dispose();
        base.Dispose();
    }
}
