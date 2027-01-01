using RJLP.MailServer.Storage;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace RJLP.MailServer.Admin;

/// <summary>Signed-in administrators. Held in memory, so a restart signs everyone out.</summary>
public class AdminSessions(MailStore? store = null, ServerOptions? options = null)
{
    /// <summary>The longest these pages allow a sign-in to be kept, in minutes.</summary>
    protected virtual int MaxStayMinutes(SecurityOptions security) => security.MaxStayAdminMinutes;

    // A kept sign-in that is still allowed: lowering the server's longest also ends older, longer ones.
    private (WebSession Session, string Stamp)? Kept(string token) => store?.FindWebSession(Hashed(token), Area) is { } found &&
        (options is null || MaxStayMinutes(options.Security) > StaySignedIn.Choices[0] &&
            DateTime.UtcNow - found.Session.Created < TimeSpan.FromMinutes(MaxStayMinutes(options.Security)))
        ? found : null;

    /// <summary>Which pages these sessions are for.</summary>
    protected virtual string Area => "admin";

    private static string Hashed(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

    // An administrator's longer sign-in ends with their password, and with the account.
    private string Stamp(string subject) => Area == "admin"
        ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(store?.AdminHash(subject) ?? "removed"))) : "";

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, (string Name, DateTime Expires)> _sessions = new();

    /// <summary>Authenticator secrets shown to an administrator but not yet confirmed.</summary>
    public ConcurrentDictionary<string, string> Pending { get; } = new();

    /// <summary>Put before the name of the super administrator working in a further site.</summary>
    public const string Super = "super:";

    /// <summary>Looks for a token signed in elsewhere: a further site asks the first one.</summary>
    public Func<string, string?>? Elsewhere { get; set; }

    /// <summary>
    /// Starts a session and returns its random token. Without a length it ends after 30 minutes without use and
    /// with the server; with one it lasts that long from now, restarts included.
    /// </summary>
    public string Create(string name, TimeSpan? lasting = null)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        if (lasting is { } length && store is not null)
            store.AddWebSession(Hashed(token), Area, name, Stamp(name), DateTime.UtcNow + length);
        else _sessions[token] = (name, DateTime.UtcNow + Idle);
        return token;
    }

    /// <summary>
    /// The administrator name for a live token, or null. Use extends the idle timeout, except for checks a page
    /// makes by itself, which must not keep an unattended sign-in open.
    /// </summary>
    public string? Find(string? token, bool extend = true)
    {
        if (token is null) return null;
        if (!_sessions.TryGetValue(token, out var session))
        {
            if (store is null || Kept(token) is not { } kept) return Elsewhere?.Invoke(token);
            if (kept.Stamp == Stamp(kept.Session.Subject)) return kept.Session.Subject;
            store.DeleteWebSession(Hashed(token));
            return null;
        }
        if (session.Expires < DateTime.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }
        if (extend) _sessions[token] = (session.Name, DateTime.UtcNow + Idle);
        return session.Name;
    }

    /// <summary>Signs one session out.</summary>
    public void Remove(string? token)
    {
        if (token is null) return;
        _sessions.TryRemove(token, out _);
        store?.DeleteWebSession(Hashed(token));
    }

    /// <summary>How much longer a session of a chosen length has, or null for any other.</summary>
    public TimeSpan? Remaining(string? token) => token is not null && Kept(token) is { } kept
        ? kept.Session.Expires - DateTime.UtcNow : null;

    /// <summary>Signs out every session of an administrator, optionally keeping one (after a password change).</summary>
    public void RemoveAll(string name, string? except = null)
    {
        foreach (var s in _sessions.Where(s => s.Value.Name == name && s.Key != except)) _sessions.TryRemove(s.Key, out _);
        store?.DeleteWebSessions(Area, name, except is null ? null : Hashed(except), Stamp(name));
    }
}

/// <summary>Restarts the server to apply settings.</summary>
public sealed class AdminControl(IHostApplicationLifetime lifetime, ServerOptions options)
{
    /// <summary>When this server instance started.</summary>
    public DateTime Started { get; } = DateTime.UtcNow;
    /// <summary>Set when the server should be rebuilt after it stops.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>Restarts the server shortly after the current request completes.</summary>
    public void Restart()
    {
        ConfigFile.PrepareRestart(options.ConfigFile);
        RestartRequested = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500); // let the response reach the browser
            // A service manager only restarts a process that ends abnormally. All state is in SQLite
            // transactions, so ending abruptly loses nothing. From a console, restart in place instead.
            if (WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService()) Environment.Exit(75);
            lifetime.StopApplication();
        });
    }
}

/// <summary>
/// Keeps recent log lines for the web interface. Lines about a mailbox and lines about the server itself are kept
/// apart, so that a busy mail day does not push out the record of what the server did, or the other way round.
/// </summary>
public sealed partial class LogBuffer : ILoggerProvider
{
    private const int Capacity = 3000;
    private readonly ConcurrentQueue<Entry> _mailbox = new(), _system = new();

    /// <summary>The levels that can be chosen, most severe first.</summary>
    public static readonly LogLevel[] Levels = [LogLevel.Error, LogLevel.Warning, LogLevel.Information, LogLevel.Debug];

    /// <summary>The least severe level that is recorded. Can be changed while the server runs.</summary>
    public LogLevel Level { get; set; } = LogLevel.Information;

    private readonly Lock _fileGate = new();
    private StreamWriter? _file;
    private DateTime _fileDay;
    private long _fileBytes;
    private bool _closed;
    private const long MaxFileBytes = 100 * 1024 * 1024;

    /// <summary>Also sends each recorded line elsewhere.</summary>
    public SyslogForwarder? Forwarder { get; set; }

    /// <summary>Where daily log files are written; empty to keep the log in memory only.</summary>
    public string Folder { get; set; } = "";

    /// <summary>How many days of files are kept. 0 writes none.</summary>
    public int KeepDays { get; set; }

    /// <summary>The daily files, newest first.</summary>
    public List<FileInfo> Files() => Folder.Length > 0 && Directory.Exists(Folder)
        ? new DirectoryInfo(Folder).GetFiles("server-*.log").Where(f => FileName().IsMatch(f.Name)).OrderByDescending(f => f.Name).ToList()
        : [];

    /// <summary>Stops writing files and releases the one in use.</summary>
    public void CloseFile()
    {
        lock (_fileGate)
        {
            _closed = true;
            _file?.Dispose();
            _file = null;
        }
    }

    [GeneratedRegex(@"^server-\d{4}-\d{2}-\d{2}\.log$")]
    private static partial Regex FileName();

    private void Write(Entry entry)
    {
        lock (_fileGate)
        {
            if (_closed || KeepDays <= 0 || Folder.Length == 0) return;
            try
            {
                var day = entry.Time.Date;
                if (_file is null || day != _fileDay)
                {
                    _file?.Dispose();
                    _file = null;
                    Directory.CreateDirectory(Folder);
                    foreach (var old in Files().Where(f => string.CompareOrdinal(f.Name, $"server-{day.AddDays(1 - KeepDays):yyyy-MM-dd}.log") < 0))
                        old.Delete();
                    var stream = new FileStream(Path.Combine(Folder, $"server-{day:yyyy-MM-dd}.log"), FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    (_fileBytes, _fileDay, _file) = (stream.Length, day, new StreamWriter(stream) { AutoFlush = true });
                }
                // A flood must not fill the disk that holds the mail.
                if (_fileBytes > MaxFileBytes) return;
                var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}Z\t{entry.Level}\t{entry.Source}\t{entry.Mailbox ?? "-"}\t{entry.Message}";
                _file.WriteLine(line);
                _fileBytes += line.Length + 2;
                if (_fileBytes > MaxFileBytes) _file.WriteLine("Today's log file is full; later lines are only on the Logs page.");
            }
            // Logging must never break what is being logged.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _file?.Dispose();
                _file = null;
            }
        }
    }

    /// <summary>One log line. Mailbox is the address it concerns, or null for a line about the server.</summary>
    public sealed record Entry(DateTime Time, string Level, string Source, string Message, string? Mailbox);

    /// <summary>The retained lines, newest first.</summary>
    /// <param name="kind">"mailbox", "system" or anything else for both.</param>
    /// <param name="level">The least severe level to include.</param>
    /// <param name="text">Text that the message, source or mailbox must contain.</param>
    public List<Entry> Recent(string? kind = null, LogLevel level = LogLevel.Trace, string? text = null)
    {
        IEnumerable<Entry> entries = kind switch
        {
            "mailbox" => _mailbox,
            "system" => _system,
            _ => _mailbox.Concat(_system)
        };
        return entries.Where(e => Enum.Parse<LogLevel>(e.Level) >= level && (string.IsNullOrEmpty(text) ||
                e.Message.Contains(text, StringComparison.OrdinalIgnoreCase) || e.Source.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                e.Mailbox?.Contains(text, StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(e => e.Time).ToList();
    }

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName[(categoryName.LastIndexOf('.') + 1)..]);
    /// <inheritdoc/>
    public void Dispose() { }

    [GeneratedRegex(@"[^\s<>""'(),;:]+@[^\s<>""'(),;:/]+\.[\p{L}\p{N}-]+")]
    private static partial Regex Address();

    // The named value of a message says whom it is about; failing that, any address in the text does.
    private static string? MailboxOf<TState>(TState state, string message)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            foreach (var name in (string[])["User", "Email", "Login", "Recipient", "List", "Sender"])
                foreach (var pair in values)
                    if (pair.Key == name && pair.Value?.ToString() is { } value && value.Contains('@')) return value.ToLowerInvariant();
        return Address().Match(message) is { Success: true } match ? match.Value.ToLowerInvariant() : null;
    }

    private sealed class Logger(LogBuffer buffer, string source) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= buffer.Level && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception) + (exception is null ? "" : $" ({exception.Message})");
            // A line break in a name or address must not look like a second entry in a download.
            message = message.ReplaceLineEndings(" ");
            var mailbox = MailboxOf(state, message);
            var queue = mailbox is null ? buffer._system : buffer._mailbox;
            var entry = new Entry(DateTime.UtcNow, logLevel.ToString(), source, message, mailbox);
            buffer.Write(entry);
            buffer.Forwarder?.Send(entry);
            queue.Enqueue(entry);
            while (queue.Count > Capacity) queue.TryDequeue(out _);
        }
    }
}
