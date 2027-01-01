using System.Net;
using System.Text.RegularExpressions;

namespace RJLP.MailServer.Storage;

/// <summary>
/// A blocked or allowed address. Kind is "ip" (an address or CIDR range) or "sender" (an address, or @domain).
/// UserId is 0 for a rule of the whole server.
/// </summary>
public sealed record BlockRule(long Id, long UserId, string Kind, string Value, bool Allow, string Note);

/// <summary>
/// One thing that happened to a message. Direction is "incoming", "outgoing" or "internal", and Ip is where the
/// sender connected from. What was not recorded (by older versions) or can no longer be decrypted is null.
/// </summary>
public sealed record TraceEntry(long Ticks, string Sender, string Recipient, string MessageId, string Outcome, string Detail,
    IReadOnlyList<string>? Files, long Size, string? Subject, string? Ip, string Direction);

/// <summary>What the trace keeps about a message itself. Files and Subject are null if they could not be read.</summary>
public sealed record TraceMessage(string Id, IReadOnlyList<string>? Files, long Size, string? Subject = null);

/// <summary>
/// What to look for in the trace; empty fields match everything. In the text fields * stands for any characters
/// and ? for one, and the pattern must then fit the whole value. Without them the text may appear anywhere in it.
/// Ip may also be one whole address or a range such as 203.0.113.0/24.
/// </summary>
public sealed record TraceQuery(string? From = null, string? To = null, string? Attachment = null, bool? HasAttachments = null,
    string? Outcome = null, DateTime? Since = null, DateTime? Until = null, string? MessageId = null, string? Detail = null,
    string? Subject = null, string? Ip = null, string? Direction = null);

/// <summary>A sign-in of the installed web app.</summary>
public sealed record AppSession(long Id, long UserId, string Stamp, long Created, long Used, string Label);

/// <summary>Send limits, block and allow lists, message trace and long-lived app sign-ins.</summary>
public sealed partial class MailStore
{
    private const int TraceDays = 30;

    private void CreateGuardSchema()
    {
        _db.Script("""
            CREATE TABLE IF NOT EXISTS sends(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              time INTEGER NOT NULL, recipients INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS sends_user ON sends(user_id, time);
            CREATE TABLE IF NOT EXISTS blocks(id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INTEGER NOT NULL,
              kind TEXT NOT NULL, value TEXT NOT NULL, allow INTEGER NOT NULL, note TEXT NOT NULL, UNIQUE(user_id, kind, value));
            CREATE TABLE IF NOT EXISTS trace(time INTEGER NOT NULL, sender TEXT NOT NULL, recipient TEXT NOT NULL,
              message_id TEXT NOT NULL, outcome TEXT NOT NULL, detail TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS trace_time ON trace(time);
            CREATE TABLE IF NOT EXISTS app_sessions(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, token TEXT NOT NULL UNIQUE,
              stamp TEXT NOT NULL, created INTEGER NOT NULL, used INTEGER NOT NULL, label TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS web_sessions(token TEXT PRIMARY KEY, area TEXT NOT NULL, subject TEXT NOT NULL,
              stamp TEXT NOT NULL, expires INTEGER NOT NULL);
            """);
        Column("web_sessions", "created", "INTEGER NOT NULL DEFAULT 0");
        // 0 follows the server's limit, -1 is no limit.
        Column("users", "send_limit", "INTEGER NOT NULL DEFAULT 0");
        // Attachment names, one a line; null in entries from before they were recorded.
        Column("trace", "files", "TEXT");
        Column("trace", "size", "INTEGER NOT NULL DEFAULT 0");
        Column("trace", "subject", "TEXT");
        Column("trace", "ip", "TEXT");
        Column("trace", "direction", "TEXT NOT NULL DEFAULT ''");
        Column("queue", "origin", "TEXT NOT NULL DEFAULT ''");
        Column("queue", "notify", "INTEGER NOT NULL DEFAULT 0");
        Column("queue", "warned", "INTEGER NOT NULL DEFAULT 0");
    }

    // ---- send limits ----

    /// <summary>A mailbox's own daily recipient limit: 0 follows the server, -1 none.</summary>
    public int SendLimit(long userId) => _db.Query("SELECT send_limit FROM users WHERE id=?", r => r.Int(0), userId).FirstOrDefault();

    /// <summary>Sets a mailbox's own daily recipient limit.</summary>
    public void SetSendLimit(long userId, int limit) => _db.Execute("UPDATE users SET send_limit=? WHERE id=?", limit, userId);

    /// <summary>Recipients this mailbox has sent to since a time.</summary>
    public long SentSince(long userId, DateTime since) =>
        _db.Query("SELECT COALESCE(SUM(recipients),0) FROM sends WHERE user_id=? AND time>=?", r => r.Long(0), userId, since.Ticks)[0];

    /// <summary>Counts a send, unless it would pass a limit (0 or less means no limit). False if refused.</summary>
    public bool CountSend(long userId, int recipients, int perHour, int perDay) => _db.Transaction(() =>
    {
        var now = DateTime.UtcNow;
        _db.Execute("DELETE FROM sends WHERE user_id=? AND time<?", userId, now.AddDays(-1).Ticks);
        if (perHour > 0 && SentSince(userId, now.AddHours(-1)) + recipients > perHour) return false;
        if (perDay > 0 && SentSince(userId, now.AddDays(-1)) + recipients > perDay) return false;
        _db.Execute("INSERT INTO sends(user_id, time, recipients) VALUES(?,?,?)", userId, now.Ticks, recipients);
        return true;
    });

    // ---- block and allow lists ----

    private static BlockRule MapBlock(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Text(2), r.Text(3), r.Int(4) != 0, r.Text(5));

    /// <summary>The rules of one mailbox, or of the server (0).</summary>
    public List<BlockRule> Blocks(long userId) => _db.Query(
        "SELECT id, user_id, kind, value, allow, note FROM blocks WHERE user_id=? ORDER BY kind, value", MapBlock, userId);

    /// <summary>Adds or changes a rule. Throws if the value is not an address, range or domain.</summary>
    public void SaveBlock(long userId, string kind, string value, bool allow, string note)
    {
        value = value.Trim().ToLowerInvariant();
        if (kind == "ip") value = ParseNetwork(value)?.ToString() ?? throw new ArgumentException("Not an IP address or range.");
        else if (kind != "sender" || value.Length > 254 || !value.Contains('@') || value.EndsWith('@') || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("Enter an email address, or @domain for a whole domain.");
        _db.Execute("INSERT INTO blocks(user_id, kind, value, allow, note) VALUES(?,?,?,?,?) " +
                    "ON CONFLICT(user_id, kind, value) DO UPDATE SET allow=excluded.allow, note=excluded.note",
            userId, kind, value, allow, note);
    }

    /// <summary>Removes a rule.</summary>
    public void DeleteBlock(long userId, long id) => _db.Execute("DELETE FROM blocks WHERE user_id=? AND id=?", userId, id);

    private static IPNetwork? ParseNetwork(string text)
    {
        var slash = text.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? text : text[..slash], out var address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bits = address.GetAddressBytes().Length * 8;
        var length = bits;
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], out length) || length < 0 || length > bits)) return null;
        // The bits past the length are cleared, as a network requires.
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xFF << (8 - Math.Clamp(length - i * 8, 0, 8)));
        return new IPNetwork(new IPAddress(bytes), length);
    }

    /// <summary>True if the address is allowed, false if blocked, null if no rule names it. Allowing wins.</summary>
    public bool? IpRule(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var matches = Blocks(0).Where(b => b.Kind == "ip" && ParseNetwork(b.Value)?.Contains(address) == true).ToList();
        return matches.Count == 0 ? null : matches.Any(b => b.Allow);
    }

    /// <summary>As <see cref="IpRule"/> for a sender address, against the server's rules or one mailbox's.</summary>
    public bool? SenderRule(long userId, string sender)
    {
        sender = sender.Trim().ToLowerInvariant();
        var at = sender.LastIndexOf('@');
        if (at < 0) return null;
        var matches = Blocks(userId).Where(b => b.Kind == "sender" && (b.Value == sender || b.Value == sender[at..])).ToList();
        // An exact address says more than its domain.
        var chosen = matches.FirstOrDefault(b => b.Value == sender) ?? matches.FirstOrDefault();
        return chosen?.Allow;
    }

    // ---- message trace ----

    /// <summary>
    /// Records what happened to a message. The subject, attachment names and the sender's IP address are kept
    /// encrypted; the contents are never recorded.
    /// </summary>
    public void Trace(string sender, string recipient, TraceMessage message, string outcome, string detail = "", string direction = "") =>
        _db.Execute(
            "INSERT INTO trace(time, sender, recipient, message_id, outcome, detail, files, size, subject, ip, direction) " +
            "VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            DateTime.UtcNow.Ticks, Short(sender), Short(recipient), Short(message.Id), outcome, Short(detail),
            message.Files is null ? null : _secrets.Seal(string.Join('\n', message.Files.Take(50).Select(Short))), message.Size,
            message.Subject is null ? null : _secrets.Seal(Short(message.Subject)),
            // Mail the server writes itself has no sender address to speak of.
            _secrets.Seal(sender.Length == 0 ? "" : TraceOrigin.Address), direction);

    private static string Short(string text) => new(text.Where(c => !char.IsControl(c)).Take(300).ToArray());

    /// <summary>Removes entries older than the time they are kept.</summary>
    public void PruneTrace() => _db.Execute("DELETE FROM trace WHERE time<?", DateTime.UtcNow.AddDays(-TraceDays).Ticks);

    /// <summary>Entries matching every field given, newest first.</summary>
    public List<TraceEntry> SearchTrace(TraceQuery query, int limit)
    {
        var where = new List<string>();
        var args = new List<object?>();
        void Add(string condition, object value)
        {
            args.Add(value);
            where.Add(condition.Replace("?", "?" + args.Count));
        }
        void Text(string column, string? term)
        {
            if (!string.IsNullOrWhiteSpace(term)) Add(column + @" LIKE ? ESCAPE '\'", LikePattern(term));
        }
        Text("sender", query.From);
        Text("recipient", query.To);
        Text("message_id", query.MessageId);
        Text("detail", query.Detail);
        if (!string.IsNullOrWhiteSpace(query.Outcome)) Add("outcome=?", query.Outcome);
        if (!string.IsNullOrWhiteSpace(query.Direction)) Add("direction=?", query.Direction);
        if (query.Since is { } since) Add("time>=?", since.ToUniversalTime().Ticks);
        if (query.Until is { } until) Add("time<=?", until.ToUniversalTime().Ticks);
        if (query.HasAttachments is { } has) where.Add(has ? "files<>''" : "files=''");

        // Encrypted fields cannot be searched by the database, so they are checked here once decrypted.
        var subject = Matcher(query.Subject);
        var attachment = Matcher(query.Attachment);
        var ip = AddressMatcher(query.Ip);
        bool Wanted(TraceEntry e) =>
            (subject is null || e.Subject is { } s && subject(s)) &&
            (attachment is null || e.Files?.Any(attachment) == true) &&
            (ip is null || e.Ip is { Length: > 0 } address && ip(address));

        // Read newest first in pieces, each starting after the last entry of the one before.
        var first = args.Count;
        var sql = "SELECT time, sender, recipient, message_id, outcome, detail, files, size, subject, ip, direction, rowid, " +
            "files IS NULL, subject IS NULL, ip IS NULL FROM trace WHERE " + string.Join(" AND ",
                where.Append($"(time<?{first + 1} OR (time=?{first + 1} AND rowid<?{first + 2}))")) +
            " ORDER BY time DESC, rowid DESC LIMIT 1000";
        var found = new List<TraceEntry>();
        var (time, row) = (long.MaxValue, long.MaxValue);
        while (found.Count < limit)
        {
            var rows = _db.Query(sql, r => (Row: r.Long(11), Entry: new TraceEntry(r.Long(0), r.Text(1), r.Text(2), r.Text(3),
                    r.Text(4), r.Text(5), r.Long(12) == 1 ? null : _secrets.Open(r.Text(6))?.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                    r.Long(7), r.Long(13) == 1 ? null : _secrets.Open(r.Text(8)), r.Long(14) == 1 ? null : _secrets.Open(r.Text(9)), r.Text(10))),
                [.. args, time, row]);
            found.AddRange(rows.Select(x => x.Entry).Where(Wanted).Take(limit - found.Count));
            if (rows.Count < 1000) break;
            (time, row) = (rows[^1].Entry.Ticks, rows[^1].Row);
        }
        return found;
    }

    // The same rules as the database searches use, for text that is checked here.
    private static Func<string, bool>? Matcher(string? term)
    {
        if (string.IsNullOrWhiteSpace(term)) return null;
        term = term.Trim();
        if (term.AsSpan().IndexOfAny('*', '?') < 0) return value => value.Contains(term, StringComparison.OrdinalIgnoreCase);
        var pattern = new Regex($"^{Regex.Escape(term).Replace(@"\*", ".*").Replace(@"\?", ".")}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        return pattern.IsMatch;
    }

    private static Func<string, bool>? AddressMatcher(string? term)
    {
        term = term?.Trim();
        if (string.IsNullOrEmpty(term)) return null;
        if (term.Contains('/'))
        {
            var range = ParseNetwork(term);
            return value => range is { } network && IPAddress.TryParse(value, out var address) && network.Contains(address);
        }
        // A whole address means that one only: 10.0.0.1 is not 10.0.0.11.
        return IPAddress.TryParse(term, out var one) && term.Count(c => c == '.') is 0 or 3
            ? value => IPAddress.TryParse(value, out var address) && address.Equals(one)
            : Matcher(term);
    }

    internal static string LikePattern(string term)
    {
        term = term.Trim();
        var escaped = term.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
        return term.AsSpan().IndexOfAny('*', '?') >= 0 ? escaped.Replace('*', '%').Replace('?', '_') : $"%{escaped}%";
    }

    /// <summary>The oldest time a message has been waiting to leave, or null.</summary>
    public DateTime? OldestQueued() =>
        _db.Query("SELECT COALESCE(MIN(created),0) FROM queue", r => r.Long(0))[0] is > 0 and var ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;

    // ---- installed app sign-ins ----

    private const string AppCols = "id, user_id, stamp, created, used, label";
    private static AppSession MapApp(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Text(2), r.Long(3), r.Long(4), r.Text(5));

    /// <summary>Remembers a sign-in by the hash of its token.</summary>
    public void AddAppSession(long userId, string tokenHash, string stamp, string label) => _db.Execute(
        "INSERT INTO app_sessions(user_id, token, stamp, created, used, label) VALUES(?,?,?,?,?,?)",
        userId, tokenHash, stamp, DateTime.UtcNow.Ticks, DateTime.UtcNow.Ticks, Short(label));

    /// <summary>The sign-in with this token hash, or null.</summary>
    public AppSession? FindAppSession(string tokenHash) =>
        _db.Query($"SELECT {AppCols} FROM app_sessions WHERE token=?", MapApp, tokenHash).FirstOrDefault();

    /// <summary>A mailbox's app sign-ins.</summary>
    public List<AppSession> AppSessions(long userId) =>
        _db.Query($"SELECT {AppCols} FROM app_sessions WHERE user_id=? ORDER BY used DESC", MapApp, userId);

    /// <summary>Notes that a sign-in was used.</summary>
    public void TouchAppSession(long id) => _db.Execute("UPDATE app_sessions SET used=? WHERE id=?", DateTime.UtcNow.Ticks, id);

    /// <summary>Ends one sign-in, or all of a mailbox's (null).</summary>
    public void DeleteAppSession(long userId, long? id)
    {
        if (id is null) _db.Execute("DELETE FROM app_sessions WHERE user_id=?", userId);
        else _db.Execute("DELETE FROM app_sessions WHERE user_id=? AND id=?", userId, id);
    }
}
