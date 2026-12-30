using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// MAPI over HTTP (MS-OXCMAPIHTTP), the way Outlook for Windows talks to an Exchange server. Each request is a
/// POST naming what it is; a mailbox session is held between requests and found again by its cookie.
/// </summary>
public sealed class MapiEndpoint : IDisposable
{
    public const string MailboxPath = "/mapi/emsmdb", AddressBookPath = "/mapi/nspi";

    private const string Cookie = "MapiContext", SequenceCookie = "MapiSequence";
    private const int MaxSessionsPerUser = 32, MaxRequestBytes = 512 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);

    private sealed class Session(long userId, RopProcessor processor)
    {
        public long UserId => userId;
        public RopProcessor Processor => processor;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
        public TaskCompletionSource Changed { get; set; } = NewSignal();
        public static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ServerOptions _options;
    private readonly MailStore _store;
    private readonly Authenticator _auth;
    private readonly Delivery _delivery;
    private readonly ILogger<MapiEndpoint> _log;

    public MapiEndpoint(ServerOptions options, MailStore store, Authenticator auth, Delivery delivery, ILogger<MapiEndpoint> log)
    {
        (_options, _store, _auth, _delivery, _log) = (options, store, auth, delivery, log);
        _store.Changed += OnChanged;
    }

    public void Dispose() => _store.Changed -= OnChanged;

    private void OnChanged(long userId)
    {
        // Including sessions that have this mailbox open because it is shared with them.
        foreach (var session in _sessions.Values.Where(s => s.UserId == userId || s.Processor.Shows(userId)))
        {
            session.Processor.MailboxChanged();
            session.Changed.TrySetResult();
        }
    }

    public async Task HandleAsync(HttpContext http)
    {
        var started = DateTime.UtcNow;
        var type = http.Request.Headers["X-RequestType"].ToString();
        var addressBook = http.Request.Path.StartsWithSegments(AddressBookPath);
        if (!_options.Mapi.Enabled)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        if (await EasEndpoint.AuthenticateAsync(http, _options, _auth, Protocol.Imap, "Outlook") is not { } user)
        {
            _log.LogInformation("MAPI {Type} from {Address} ({Agent}): {Outcome}", ServerHost.Printable(type),
                http.Connection.RemoteIpAddress, ServerHost.Printable(http.Request.Headers.UserAgent),
                http.Request.Headers.Authorization.Count == 0 ? "asked to sign in" : "sign-in refused");
            return;
        }
        http.Response.Headers["X-RequestType"] = type;
        http.Response.Headers["X-RequestId"] = http.Request.Headers["X-RequestId"].ToString();
        http.Response.Headers["X-ClientInfo"] = http.Request.Headers["X-ClientInfo"].ToString();
        http.Response.Headers["X-ServerApplication"] = "Exchange/15.00.0847.4040";

        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0 && buffer.Length <= MaxRequestBytes)
            buffer.Write(chunk, 0, read);
        if (buffer.Length > MaxRequestBytes)
        {
            await Refuse(http, 4, "The request is too large.");
            return;
        }

        _log.LogDebug("MAPI {Type} for {Email}", ServerHost.Printable(type), user.Email);
        try
        {
            var request = new MapiReader(buffer.ToArray());
            if (addressBook) await AddressBookAsync(http, user, type, request, started);
            else await MailboxAsync(http, user, type, request, started);
        }
        catch (InvalidDataException e)
        {
            _log.LogWarning("MAPI {Type} from {Email} could not be read: {Reason}", ServerHost.Printable(type), user.Email, e.Message);
            if (!http.Response.HasStarted) await Refuse(http, 4, "The request could not be read.");
        }
    }

    private async Task AddressBookAsync(HttpContext http, User user, string type, MapiReader request, DateTime started)
    {
        var port = http.Request.Host.Port is { } p && p != 443 ? $":{p}" : "";
        var path = type.Equals("GetMailboxUrl", StringComparison.OrdinalIgnoreCase) ? MailboxPath : AddressBookPath;
        var url = $"https://{_options.Hostname}{port}{path}/?MailboxId={user.Id}";
        if (type.Equals("PING", StringComparison.OrdinalIgnoreCase))
        {
            await AnswerAsync(http, [], started);
            return;
        }
        if (Nspi.Execute(type, request, _store, user, url) is not { } body)
        {
            _log.LogWarning("MAPI address book request {Type} from {Email} is not supported", ServerHost.Printable(type), user.Email);
            await Refuse(http, 5, "That request is not supported.");
            return;
        }
        _log.LogDebug("MAPI address book {Type} for {Email}", ServerHost.Printable(type), user.Email);
        if (type.Equals("Bind", StringComparison.OrdinalIgnoreCase))
            SetCookies(http, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), AddressBookPath);
        await AnswerAsync(http, body, started);
    }

    private async Task MailboxAsync(HttpContext http, User user, string type, MapiReader request, DateTime started)
    {
        if (type.Equals("PING", StringComparison.OrdinalIgnoreCase))
        {
            await AnswerAsync(http, [], started);
            return;
        }
        if (type.Equals("Connect", StringComparison.OrdinalIgnoreCase))
        {
            await ConnectAsync(http, user, request, started);
            return;
        }
        var key = http.Request.Cookies[Cookie];
        if (key is null)
        {
            await Refuse(http, 13, "The session cookie is missing.");
            return;
        }
        if (!_sessions.TryGetValue(key, out var session) || session.UserId != user.Id)
        {
            _log.LogDebug("MAPI {Type} from {Email} for a session that has ended", ServerHost.Printable(type), user.Email);
            await Refuse(http, 10, "The session has ended.");
            return;
        }
        session.LastUsed = DateTime.UtcNow;

        switch (type.ToLowerInvariant())
        {
            case "execute":
            {
                request.U32(); // flags
                var operations = RpcBuffer.Unpack(request.Bytes(checked((int)request.U32())));
                var maxOut = (int)Math.Min(request.U32(), int.MaxValue);
                byte[] answer;
                await session.Gate.WaitAsync(http.RequestAborted);
                try { answer = session.Processor.Execute(operations, maxOut - 8); }
                finally { session.Gate.Release(); }
                var framed = RpcBuffer.Pack(answer);
                await AnswerAsync(http, new MapiWriter().U32(0).U32(0).U32(0).U32((uint)framed.Length).Bytes(framed).U32(0).ToArray(), started);
                break;
            }
            case "notificationwait":
            {
                // Held until the mailbox changes, so new mail shows without Outlook asking over and over.
                var signal = session.Changed;
                bool news;
                await session.Gate.WaitAsync(http.RequestAborted);
                try { news = session.Processor.HasNews; }
                finally { session.Gate.Release(); }
                if (!news)
                {
                    try
                    {
                        await signal.Task.WaitAsync(TimeSpan.FromSeconds(50), http.RequestAborted);
                        news = true;
                    }
                    catch (TimeoutException) { }
                }
                if (signal.Task.IsCompleted) session.Changed = Session.NewSignal();
                session.LastUsed = DateTime.UtcNow;
                await AnswerAsync(http, new MapiWriter().U32(0).U32(0).U32(news ? 1u : 0).U32(0).ToArray(), started);
                break;
            }
            case "disconnect":
                _sessions.TryRemove(key, out _);
                _log.LogDebug("MAPI session ended for {Email}", user.Email);
                await AnswerAsync(http, new MapiWriter().U32(0).U32(0).U32(0).ToArray(), started);
                break;
            default:
                await Refuse(http, 5, "That request is not supported.");
                break;
        }
    }

    private async Task ConnectAsync(HttpContext http, User user, MapiReader request, DateTime started)
    {
        var dn = request.Ascii();
        // The name may be of a mailbox shared with this person; which one is opened is settled at sign-in.
        if (MapiMailbox.EmailOfDn(dn) is { } email && !email.Equals(user.Email, StringComparison.OrdinalIgnoreCase) &&
            !(_store.FindUser(email) is { Enabled: true } other && _store.AccessTo(user.Id).ContainsKey(other.Id)))
        {
            _log.LogWarning("MAPI connection by {Email} asked for another mailbox, {Other}", user.Email, ServerHost.Printable(email));
            await AnswerAsync(http, new MapiWriter().U32(0).U32(MapiError.UnknownUser).U32(0).U32(0).U32(0).Ascii("").Unicode("").U32(0).ToArray(), started);
            return;
        }

        foreach (var (old, stale) in _sessions.Where(s => s.Value.LastUsed < DateTime.UtcNow - Idle).ToList())
            _sessions.TryRemove(old, out _);
        var mine = _sessions.Where(s => s.Value.UserId == user.Id).OrderByDescending(s => s.Value.LastUsed).ToList();
        foreach (var extra in mine.Skip(MaxSessionsPerUser - 1)) _sessions.TryRemove(extra.Key, out _);

        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _sessions[key] = new Session(user.Id, new RopProcessor(new MapiMailbox(_store, _options, user), _delivery, _log));
        SetCookies(http, key, MailboxPath);
        http.Response.Headers["X-ExpirationInfo"] = ((int)Idle.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        _log.LogInformation("MAPI session opened for {Email} from {Address} ({Agent})", user.Email,
            http.Connection.RemoteIpAddress, ServerHost.Printable(http.Request.Headers.UserAgent));
        await AnswerAsync(http, new MapiWriter()
            .U32(0).U32(0) // status, error
            .U32(60000) // poll interval
            .U32(6).U32(10000) // retries
            .Ascii("").Unicode(user.DisplayName)
            .U32(0).ToArray(), started);
    }

    private static void SetCookies(HttpContext http, string key, string path)
    {
        var options = new CookieOptions { Path = path, HttpOnly = true, Secure = http.Request.IsHttps };
        http.Response.Cookies.Append(Cookie, key, options);
        http.Response.Cookies.Append(SequenceCookie, Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), options);
    }

    // A refusal at the transport level: the reason is in a header and the body is text.
    private static Task Refuse(HttpContext http, int code, string reason)
    {
        http.Response.Headers["X-ResponseCode"] = code.ToString(CultureInfo.InvariantCulture);
        http.Response.ContentType = "text/html";
        return http.Response.WriteAsync($"<html><body>{reason}</body></html>", http.RequestAborted);
    }

    private static async Task AnswerAsync(HttpContext http, byte[] body, DateTime started)
    {
        http.Response.Headers["X-ResponseCode"] = "0";
        http.Response.ContentType = "application/mapi-http";
        // The answer is preceded by lines saying the server has finished with it.
        var head = Encoding.ASCII.GetBytes(
            $"PROCESSING\r\nDONE\r\nX-ElapsedTime: {(int)(DateTime.UtcNow - started).TotalMilliseconds}\r\n" +
            $"X-StartTime: {started.ToString("R", CultureInfo.InvariantCulture)}\r\n\r\n");
        http.Response.ContentLength = head.Length + body.Length;
        await http.Response.Body.WriteAsync(head, http.RequestAborted);
        await http.Response.Body.WriteAsync(body, http.RequestAborted);
    }
}
