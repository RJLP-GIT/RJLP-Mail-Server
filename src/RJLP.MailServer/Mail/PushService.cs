using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Web Push: notifications that reach a browser while webmail is closed. They travel through the notification
/// service of the browser's maker, encrypted for the browser (RFC 8291), so that service cannot read them. The
/// server proves who it is with its own key (RFC 8292).
/// </summary>
public sealed class PushService : BackgroundService
{
    // A subscription nobody has renewed by opening webmail for this long is dropped.
    private static readonly TimeSpan Unused = TimeSpan.FromDays(60);

    // The server only ever posts to the services browsers use, never to an address of a user's choosing.
    private static readonly string[] Services = [".googleapis.com", ".push.services.mozilla.com", ".notify.windows.com", ".push.apple.com"];

    private readonly MailStore _store;
    private readonly ServerOptions _options;
    private readonly ILogger<PushService> _log;
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private readonly Channel<(long UserId, string Title, string Body)> _mail = Channel.CreateBounded<(long, string, string)>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object _keyLock = new();

    public PushService(MailStore store, ServerOptions options, ILogger<PushService> log)
    {
        (_store, _options, _log) = (store, options, log);
        Transport = (request, stop) => _client.SendAsync(request, stop);
    }

    /// <summary>How requests leave the server.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Transport { get; set; }

    /// <summary>Whether an address belongs to a known notification service.</summary>
    public static bool IsPushService(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && endpoint.Length <= 2000 && Services.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>The public key browsers subscribe with.</summary>
    public string PublicKey
    {
        get
        {
            using var key = Key();
            return Base64Url.EncodeToString(Point(key.ExportParameters(false).Q));
        }
    }

    // Made on first use and kept, as browsers tie their subscription to it.
    private ECDsa Key()
    {
        lock (_keyLock)
        {
            if (_store.GetMeta("push.key") is not { } stored)
            {
                using var made = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                stored = Convert.ToBase64String(made.ExportPkcs8PrivateKey());
                _store.SetMeta("push.key", stored);
            }
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored), out _);
            return key;
        }
    }

    /// <summary>Called for each message that reaches an Inbox. Sending happens later, so delivery never waits.</summary>
    public void NewMail(User user, byte[] raw)
    {
        if (!_options.Webmail.AllowPush || _store.PushSubscribers(user.Id).Count == 0) return;
        try
        {
            using var mime = Eas.EmailData.Parse(raw);
            var from = mime.From.OfType<MailboxAddress>().FirstOrDefault();
            _mail.Writer.TryWrite((user.Id, from is null ? "New message" : from.Name is { Length: > 0 } name ? name : from.Address,
                mime.Subject is { Length: > 0 } subject ? subject : "(no subject)"));
        }
        catch (FormatException) { _mail.Writer.TryWrite((user.Id, "New message", "")); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reminders = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await SendRemindersAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Push reminders failed: {Error}", ex.Message); }
            }
        }, stoppingToken);
        await foreach (var (userId, title, body) in _mail.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                foreach (var subscriber in Current(userId)) await SendAsync(subscriber, title, body, "webmail-new", stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Push notification failed: {Error}", ex.Message); }
        }
        await reminders;
    }

    // The subscriptions that still stand: webmail allowed, password and authenticator unchanged, and not forgotten.
    private List<PushSubscriber> Current(long? userId = null)
    {
        if (!_options.Webmail.Enabled || !_options.Webmail.AllowPush) return [];
        var standing = new List<PushSubscriber>();
        foreach (var subscriber in _store.PushSubscribers(userId))
        {
            if (_store.GetUser(subscriber.UserId) is { } user && user.Allows(Protocol.Webmail) &&
                AdminApi.Stamp(_store, user) == subscriber.Stamp && DateTime.UtcNow.Ticks - subscriber.Used < Unused.Ticks)
                standing.Add(subscriber);
            else _store.DeletePush(subscriber.UserId, subscriber.Endpoint);
        }
        return standing;
    }

    /// <summary>Tells each browser of the reminders that have come due since it was last told.</summary>
    public async Task SendRemindersAsync(CancellationToken stop = default)
    {
        foreach (var subscriber in Current())
        {
            // The mailbox's zone when one is chosen, otherwise the browser's own offset.
            var zone = _store.ChosenTimeZone(subscriber.UserId) is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found)
                ? found : null;
            DateTime Local(DateTime utc) => zone is null ? utc.AddMinutes(subscriber.OffsetMinutes)
                : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
            var today = Local(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var reminder in Reminders.Due(_store, subscriber.UserId, today))
            {
                if (!_store.MarkPushed(subscriber.Id, reminder.Key)) continue;
                var time = reminder.Start is { } starts ? Local(starts).ToString("HH:mm", CultureInfo.InvariantCulture) : null;
                await SendAsync(subscriber, reminder.Title.Length > 0 ? reminder.Title : "Reminder",
                    string.Join(" - ", new[] { time, reminder.Detail }.Where(s => !string.IsNullOrEmpty(s))), reminder.Key, stop);
            }
        }
    }

    /// <summary>Sends one notification; a browser that has unsubscribed is forgotten.</summary>
    public async Task SendAsync(PushSubscriber subscriber, string title, string body, string tag, CancellationToken stop = default)
    {
        if (!IsPushService(subscriber.Endpoint)) return;
        static string Short(string s) => s.Length > 200 ? s[..200] : s;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { title = Short(title), body = Short(body), tag });
        try
        {
            var endpoint = new Uri(subscriber.Endpoint);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Content = new ByteArrayContent(Encrypt(payload,
                Base64Url.DecodeFromChars(subscriber.P256dh), Base64Url.DecodeFromChars(subscriber.Auth)));
            request.Content.Headers.ContentType = new("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.Add("TTL", "86400");
            request.Headers.Add("Urgency", "normal");
            request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={Token(endpoint)}, k={PublicKey}");
            using var response = await Transport(request, stop);
            if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                _store.DeletePush(subscriber.UserId, subscriber.Endpoint);
            else if (!response.IsSuccessStatusCode)
                _log.LogWarning("{Service} refused a notification: {Status}", endpoint.Host, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or CryptographicException or FormatException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            _log.LogWarning("Could not send a notification: {Error}", ex.Message);
        }
    }

    // A signed statement of which server is sending, good for one service and half a day.
    private string Token(Uri endpoint)
    {
        static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var content = Part(new { typ = "JWT", alg = "ES256" }) + "." + Part(new
        {
            aud = endpoint.GetLeftPart(UriPartial.Authority),
            exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds(),
            sub = $"mailto:postmaster@{_options.Domains.FirstOrDefault() ?? _options.Hostname}"
        });
        using var key = Key();
        return content + "." + Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256));
    }

    private static byte[] Point(ECPoint point) => [4, .. point.X!, .. point.Y!];

    private static ECParameters Public(byte[] point) => point is [4, ..] && point.Length == 65
        ? new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..] } }
        : throw new CryptographicException("Not a P-256 public key.");

    /// <summary>
    /// Encrypts a message for a browser as RFC 8291 describes. The sender's key and the salt are made anew each
    /// time; they are only given to check against the example in that document.
    /// </summary>
    public static byte[] Encrypt(byte[] message, byte[] browserKey, byte[] auth, ECParameters? senderKey = null, byte[]? salt = null)
    {
        using var sender = senderKey is { } given ? ECDiffieHellman.Create(given) : ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var browser = ECDiffieHellman.Create(Public(browserKey));
        var senderPoint = Point(sender.ExportParameters(false).Q);
        salt ??= RandomNumberGenerator.GetBytes(16);

        static byte[] Mac(byte[] key, params byte[][] parts) => HMACSHA256.HashData(key, parts.SelectMany(p => p).ToArray());
        static byte[] Label(string text) => Encoding.ASCII.GetBytes(text + "\0");
        // HMAC of the shared secret keyed with the browser's secret.
        var combined = sender.DeriveKeyFromHmac(browser.PublicKey, HashAlgorithmName.SHA256, auth);
        var input = Mac(combined, Label("WebPush: info"), browserKey, senderPoint, [1]);
        var key = Mac(salt, input);
        var contentKey = Mac(key, Label("Content-Encoding: aes128gcm"), [1])[..16];
        var nonce = Mac(key, Label("Content-Encoding: nonce"), [1])[..12];

        byte[] plain = [.. message, 2]; // 2 marks the last (here the only) record
        var encrypted = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(contentKey, tag.Length)) aes.Encrypt(nonce, plain, encrypted, tag);
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size, 4096);
        return [.. salt, .. size, (byte)senderPoint.Length, .. senderPoint, .. encrypted, .. tag];
    }
}
