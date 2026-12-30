using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using RJLP.MailServer.Storage;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mapi;

/// <summary>Whether a mailbox's Outlook traffic is being recorded, and what has been.</summary>
public sealed record TraceState(bool Recording, DateTime? Until, long Size, int Requests);

/// <summary>
/// Records what Outlook and the server say to each other for one mailbox, so a problem can be looked at
/// elsewhere. An administrator switches it on; it stops by itself. Passwords, cookies and other sign-in headers
/// are never written. Request and answer bodies are, and those can hold the mail itself.
/// </summary>
public sealed class MapiTrace(ServerOptions options, MailStore store)
{
    /// <summary>How long a recording runs unless stopped.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromHours(1);
    private const long MaxFile = 20 * 1024 * 1024;
    private const int MaxBody = 256 * 1024;

    private sealed class Recording
    {
        public DateTime Until;
        public int Requests;
    }

    private readonly ConcurrentDictionary<long, Recording> _active = new();
    private readonly Lock _write = new();

    private string File(long userId) => Path.Combine(options.DataDirectory, "traces", $"outlook-{userId}.txt");

    /// <summary>The recording of a mailbox.</summary>
    public TraceState State(long userId)
    {
        var file = new FileInfo(File(userId));
        var on = _active.TryGetValue(userId, out var recording) && recording.Until > DateTime.UtcNow;
        return new TraceState(on, on ? recording!.Until : null, file.Exists ? file.Length : 0, recording?.Requests ?? 0);
    }

    /// <summary>Starts a new recording, discarding any earlier one.</summary>
    public void Start(long userId)
    {
        lock (_write)
        {
            PrivateFile.Write(File(userId), Encoding.UTF8.GetBytes(
                $"Outlook trace of mailbox {userId}, started {DateTime.UtcNow:u}. MAPI over HTTP is {(options.Mapi.Enabled ? "on" : "OFF")}.\n" +
                "Sign-in headers and cookies are left out. Bodies may contain mail.\n"));
            _active[userId] = new Recording { Until = DateTime.UtcNow + Duration };
        }
    }

    /// <summary>Stops recording; what was recorded stays.</summary>
    public void Stop(long userId)
    {
        if (_active.TryGetValue(userId, out var recording)) recording.Until = DateTime.MinValue;
    }

    /// <summary>What was recorded, or null.</summary>
    public byte[]? Read(long userId)
    {
        lock (_write) return System.IO.File.Exists(File(userId)) ? System.IO.File.ReadAllBytes(File(userId)) : null;
    }

    /// <summary>Removes a recording.</summary>
    public void Delete(long userId)
    {
        lock (_write)
        {
            _active.TryRemove(userId, out _);
            System.IO.File.Delete(File(userId));
        }
    }

    private static bool Watched(PathString path) => path.StartsWithSegments("/autodiscover", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/mapi", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/ews", StringComparison.OrdinalIgnoreCase);

    private bool Recorded(string? address, out long userId)
    {
        userId = 0;
        if (string.IsNullOrWhiteSpace(address)) return false;
        var name = address[(address.LastIndexOf('\\') + 1)..].Trim();
        if (!name.Contains('@') && options.Domains.Count > 0) name = $"{name}@{options.Domains[0]}";
        if (store.FindRecipient(name) is not { } user) return false;
        userId = user.Id;
        return _active.TryGetValue(user.Id, out var recording) && recording.Until > DateTime.UtcNow;
    }

    // Only the name is taken from the header; the password is not kept anywhere.
    private static string? SignInName(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var colon = decoded.IndexOf(':');
            return colon > 0 ? decoded[..colon] : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>Middleware: passes the request on, recording it if its mailbox is being traced.</summary>
    public async Task Invoke(HttpContext http, RequestDelegate next)
    {
        if (_active.IsEmpty || !Watched(http.Request.Path))
        {
            await next(http);
            return;
        }
        // Outlook's first Autodiscover request carries no sign-in, only the address inside.
        http.Request.EnableBuffering();
        var request = await ReadAsync(http.Request.Body, http.RequestAborted);
        http.Request.Body.Position = 0;
        var name = SignInName(http.Request);
        if (name is null && http.Request.Path.StartsWithSegments("/autodiscover", StringComparison.OrdinalIgnoreCase))
            name = System.Text.RegularExpressions.Regex.Match(Encoding.UTF8.GetString(request.Bytes), "<(?:\\w+:)?EMailAddress>([^<]{3,254})<").Groups[1].Value;
        if (!Recorded(name, out var userId))
        {
            await next(http);
            return;
        }
        var original = http.Response.Body;
        var copy = new Tee(original);
        http.Response.Body = copy;
        var started = DateTime.UtcNow;
        try { await next(http); }
        finally
        {
            http.Response.Body = original;
            Append(userId, http, started, request, copy);
        }
    }

    private static async Task<(byte[] Bytes, long Length)> ReadAsync(Stream body, CancellationToken ct)
    {
        var kept = new MemoryStream();
        var buffer = new byte[8192];
        long length = 0;
        int read;
        while (length <= 2 * MaxBody && (read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (kept.Length < MaxBody) kept.Write(buffer, 0, (int)Math.Min(read, MaxBody - kept.Length));
            length += read;
        }
        return (kept.ToArray(), length);
    }

    private void Append(long userId, HttpContext http, DateTime started, (byte[] Bytes, long Length) request, Tee answer)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"\n===== {started:HH:mm:ss.fff}Z {http.Request.Method} {http.Request.Path}{http.Request.QueryString} from {http.Connection.RemoteIpAddress}\n");
        Headers(text, "> ", http.Request.Headers);
        Body(text, request.Bytes, request.Length);
        text.Append(CultureInfo.InvariantCulture, $"----- {http.Response.StatusCode} after {(DateTime.UtcNow - started).TotalMilliseconds:0} ms\n");
        Headers(text, "< ", http.Response.Headers);
        Body(text, answer.Kept.ToArray(), answer.Written);
        lock (_write)
        {
            var file = new FileInfo(File(userId));
            if (!file.Exists || !_active.TryGetValue(userId, out var recording)) return;
            recording.Requests++;
            if (file.Length > MaxFile)
            {
                recording.Until = DateTime.MinValue;
                System.IO.File.AppendAllText(file.FullName, "\n[The recording reached its size limit and stopped.]\n");
            }
            else System.IO.File.AppendAllText(file.FullName, text.ToString());
        }
    }

    private static void Headers(StringBuilder text, string mark, IHeaderDictionary headers)
    {
        foreach (var (name, value) in headers)
        {
            var secret = name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Contains("Cookie", StringComparison.OrdinalIgnoreCase);
            // Which kind of sign-in was tried matters; what was sent with it does not leave the server.
            var shown = secret ? name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? value.ToString().Split(' ')[0] + " (hidden)" : "(hidden)"
                : ServerHost.Printable(value.ToString());
            text.Append(mark).Append(name).Append(": ").Append(shown).Append('\n');
        }
    }

    // XML and other text as it is; MAPI's binary bodies as base64.
    private static void Body(StringBuilder text, byte[] body, long length)
    {
        if (length == 0) return;
        var readable = body.Take(512).All(b => b is >= 0x20 or (byte)'\r' or (byte)'\n' or (byte)'\t');
        if (readable) text.Append(Encoding.UTF8.GetString(body));
        else text.Append("[base64] ").Append(Convert.ToBase64String(body));
        if (length > body.Length) text.Append(CultureInfo.InvariantCulture, $"\n[{length} bytes; only the first {body.Length} are shown]");
        text.Append('\n');
    }

    // Writes through to the real response while keeping the beginning of it.
    private sealed class Tee(Stream inner) : Stream
    {
        public MemoryStream Kept { get; } = new();
        public long Written { get; private set; }

        private void Keep(ReadOnlySpan<byte> data)
        {
            Written += data.Length;
            if (Kept.Length < MaxBody) Kept.Write(data[..(int)Math.Min(data.Length, MaxBody - Kept.Length)]);
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Write asynchronously.");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Keep(buffer.Span);
            return inner.WriteAsync(buffer, ct);
        }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
