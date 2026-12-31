using System.Collections.Concurrent;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Backup;

/// <summary>What to look for in backups. Empty fields match everything; * and ? are wildcards.</summary>
public sealed record BackupQuery(string? From, string? To, string? Mailbox, string? Folder, string? Words,
    string? Sender, string? Recipient, DateTime? Since, DateTime? Until, bool MissingOnly, string? Passphrase);

/// <summary>A message held by one backup.</summary>
public sealed record BackupRef(string Backup, long Id);

/// <summary>
/// A message found in backups. <paramref name="Backup"/> and <paramref name="Id"/> name the newest copy;
/// <paramref name="First"/> and <paramref name="Last"/> are when the oldest and newest backups holding it were made,
/// and <paramref name="Present"/> is the folder it is in now, or null if the mailbox no longer has it.
/// </summary>
public sealed record FoundMail(string Backup, long Id, string Mailbox, string Folder, string Subject, string Sender,
    string Recipients, DateTime Received, int Size, int Copies, DateTime First, DateTime Last, string? Present);

/// <summary>The outcome of a search; <paramref name="Problems"/> names backups that could not be read.</summary>
public sealed record BackupSearchResult(List<FoundMail> Messages, bool Truncated, List<string> Problems);

/// <summary>What putting things back did.</summary>
public sealed record RestoreOutcome(int Restored, int AlreadyThere, int Items, List<string> Problems);

/// <summary>A message read out of a backup.</summary>
public sealed record BackupMail(string Mailbox, List<(string Name, int Type)> Path, byte[] Raw, bool Read, bool Flagged, DateTime Received);

/// <summary>
/// Looks inside backups without restoring them: searches the mail they hold, reads single messages and puts
/// chosen ones back into the live mailbox. The database of a backup is unpacked into the data directory while
/// it is in use, and removed again after half an hour of not being used, and when the server stops or starts.
/// </summary>
public sealed class BackupBrowser(ServerOptions options, MailStore store, BackupService backups, ILogger<BackupBrowser> log)
    : BackgroundService
{
    /// <summary>The folder unpacked backups are kept in, inside the data directory.</summary>
    public const string FolderName = "backup-view";
    private const int Shown = 500, PerBackup = 20_000;
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);

    private sealed record Open(SqliteDb Db, BackupManifest Manifest, bool HasBase, string Folder)
    {
        public DateTime Used { get; set; } = DateTime.UtcNow;
    }

    private readonly ConcurrentDictionary<string, Open> _open = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string Root => Path.Combine(options.DataDirectory, FolderName);

    /// <summary>Runs work that reads backups; one at a time, as unpacked databases are shared.</summary>
    public async Task<T> UseAsync<T>(Func<T> work, CancellationToken stop)
    {
        await _gate.WaitAsync(stop);
        try { return await Task.Run(work, stop); }
        finally { _gate.Release(); }
    }

    private Open Get(string name, string? passphrase)
    {
        var path = backups.PathOf(name); // also refuses a backup that has been deleted since it was unpacked
        if (_open.TryGetValue(name, out var open))
        {
            open.Used = DateTime.UtcNow;
            return open;
        }
        var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var secret = string.IsNullOrEmpty(passphrase) ? options.Backup.Passphrase : passphrase;
        try
        {
            var manifest = Restore.Extract(path, secret, folder, out var carried, databaseOnly: true);
            var key = carried ?? options.DatabaseKey;
            var database = Path.Combine(folder, "mail.db");
            if (!File.Exists(database)) throw new InvalidDataException("It does not hold mailboxes.");
            var hasBase = manifest.Base is not null;
            if (hasBase)
            {
                // A differential backup leaves out the content of older messages; that is read from its full one.
                var full = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(manifest.Base!));
                if (!File.Exists(full)) throw new InvalidDataException($"It also needs {manifest.Base}, which is not there.");
                var baseManifest = Restore.Extract(full, secret, Path.Combine(folder, "base"), out _, databaseOnly: true);
                if (baseManifest.Generation != manifest.Generation || baseManifest.Base is not null)
                    throw new InvalidDataException("Its full backup does not match it.");
            }
            Sites.SiteDatabase.EnsureReadable(database, key);
            var db = new SqliteDb(database, SqliteDb.KeyFor(database, key));
            if (hasBase) db.Execute("ATTACH DATABASE ? AS base", Path.Combine(folder, "base", "mail.db"));
            return _open[name] = new Open(db, manifest, hasBase, folder);
        }
        catch
        {
            Remove(folder);
            throw;
        }
    }

    // A message's content and searchable text, wherever they are kept.
    private static (string Join, string Raw, string Body) Content(Open open) => !open.HasBase
        ? ("", "m.raw", "m.body_text")
        : ("LEFT JOIN base.messages b ON b.id=m.id AND length(m.raw)=0", "COALESCE(b.raw, m.raw)", "COALESCE(b.body_text, m.body_text)");

    private sealed record Row(long Id, long UserId, long FolderId, string Mailbox, string Folder, string Subject, string Sender,
        string Recipients, long Received, int Size);

    private static List<Row> Rows(Open open, BackupQuery query)
    {
        var (join, _, body) = Content(open);
        var where = new List<string> { "1=1" };
        var args = new List<object?>();
        void Add(string condition, object value)
        {
            args.Add(value);
            where.Add(condition.Replace("?", "?" + args.Count));
        }
        void Text(string condition, string? term)
        {
            if (!string.IsNullOrWhiteSpace(term)) Add(condition, MailStore.LikePattern(term));
        }
        Text(@"u.email LIKE ? ESCAPE '\'", query.Mailbox);
        Text(@"f.name LIKE ? ESCAPE '\'", query.Folder);
        Text(@"m.sender LIKE ? ESCAPE '\'", query.Sender);
        Text(@"m.recipients LIKE ? ESCAPE '\'", query.Recipient);
        Text($@"(m.subject LIKE ? ESCAPE '\' OR m.sender LIKE ? ESCAPE '\' OR m.recipients LIKE ? ESCAPE '\' OR {body} LIKE ? ESCAPE '\')", query.Words);
        if (query.Since is { } since) Add("m.received>=?", since.ToUniversalTime().Ticks);
        if (query.Until is { } until) Add("m.received<=?", until.ToUniversalTime().Ticks);
        return open.Db.Query(
            "SELECT m.id, m.user_id, m.folder_id, u.email, f.name, m.subject, m.sender, m.recipients, m.received, m.size " +
            $"FROM messages m JOIN users u ON u.id=m.user_id JOIN folders f ON f.id=m.folder_id {join} " +
            $"WHERE {string.Join(" AND ", where)} ORDER BY m.received DESC LIMIT {PerBackup}",
            r => new Row(r.Long(0), r.Long(1), r.Long(2), r.Text(3), r.Text(4), r.Text(5), r.Text(6), r.Text(7), r.Long(8), r.Int(9)), [.. args]);
    }

    // What makes two copies the same message. Database numbers start again after a restore, so not those.
    private static (string, long, int, string, string) Key(string mailbox, long received, int size, string subject, string sender) =>
        (mailbox.ToLowerInvariant(), received, size, subject, sender);

    // Where each message of a live mailbox is now.
    private Dictionary<(string, long, int, string, string), string> Live(string mailbox)
    {
        var found = new Dictionary<(string, long, int, string, string), string>();
        if (store.FindUser(mailbox) is not { } user) return found;
        foreach (var folder in store.Folders(user.Id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail))
            foreach (var m in store.Messages(user.Id, folder.Id))
                found[Key(mailbox, m.Received.Ticks, m.Size, m.Subject, m.From)] = folder.Name;
        return found;
    }

    /// <summary>The backups between two of them, oldest first. Either end may be left open.</summary>
    private List<BackupFile> Span(string? from, string? to)
    {
        var all = backups.List().AsEnumerable().Reverse().ToList();
        var first = all.FindIndex(b => b.Name == from);
        var last = all.FindIndex(b => b.Name == to);
        if (first < 0) first = 0;
        if (last < 0) last = all.Count - 1;
        if (first > last) (first, last) = (last, first);
        return all.Count == 0 ? [] : all[first..(last + 1)];
    }

    /// <summary>Searches the backups in the span, showing each message once.</summary>
    public BackupSearchResult Search(BackupQuery query)
    {
        var found = new Dictionary<(string, long, int, string, string), FoundMail>();
        var problems = new List<string>();
        var truncated = false;
        foreach (var backup in Span(query.From, query.To))
        {
            List<Row> rows;
            try { rows = Rows(Get(backup.Name, query.Passphrase), query); }
            catch (Exception ex) when (Unreadable(ex))
            {
                problems.Add($"{backup.Name}: {ex.Message}");
                continue;
            }
            truncated |= rows.Count == PerBackup;
            foreach (var row in rows)
            {
                var key = Key(row.Mailbox, row.Received, row.Size, row.Subject, row.Sender);
                // Oldest first, so what is put here last describes the newest copy.
                var earlier = found.GetValueOrDefault(key);
                found[key] = new FoundMail(backup.Name, row.Id, row.Mailbox, row.Folder, row.Subject, row.Sender, row.Recipients,
                    new DateTime(row.Received, DateTimeKind.Utc), row.Size, (earlier?.Copies ?? 0) + 1,
                    earlier?.First ?? backup.Created, backup.Created, null);
            }
        }
        var live = new Dictionary<string, Dictionary<(string, long, int, string, string), string>>(StringComparer.OrdinalIgnoreCase);
        var messages = new List<FoundMail>();
        foreach (var (key, mail) in found.OrderByDescending(f => f.Value.Received))
        {
            if (!live.TryGetValue(mail.Mailbox, out var now)) live[mail.Mailbox] = now = Live(mail.Mailbox);
            var present = now.GetValueOrDefault(key);
            if (query.MissingOnly && present is not null) continue;
            if (messages.Count == Shown)
            {
                truncated = true;
                break;
            }
            messages.Add(mail with { Present = present });
        }
        return new BackupSearchResult(messages, truncated, problems);
    }

    private static bool Unreadable(Exception ex) => ex is InvalidDataException or ArgumentException or IOException or
        SqliteException or System.Security.Cryptography.CryptographicException;

    // The folders from the top of the mailbox down to the one with this number.
    private static List<(string Name, int Type)> PathTo(Open open, long folderId)
    {
        var path = new List<(string, int)>();
        while (folderId != 0 && path.Count < 50)
        {
            var row = open.Db.Query("SELECT parent_id, name, type FROM folders WHERE id=?",
                r => ((long, string, int)?)(r.Long(0), r.Text(1), r.Int(2)), folderId).FirstOrDefault();
            if (row is not { } folder) break;
            path.Insert(0, (folder.Item2, folder.Item3));
            folderId = folder.Item1;
        }
        return path;
    }

    /// <summary>One message out of one backup.</summary>
    public BackupMail Read(BackupRef reference, string? passphrase)
    {
        var open = Get(reference.Backup, passphrase);
        var (join, raw, _) = Content(open);
        var found = open.Db.Query(
            $"SELECT u.email, m.folder_id, {raw}, m.is_read, m.flagged, m.received FROM messages m JOIN users u ON u.id=m.user_id {join} WHERE m.id=?",
            r => (Mailbox: r.Text(0), Folder: r.Long(1), Raw: r.Blob(2), Read: r.Int(3) != 0, Flagged: r.Int(4) != 0, Received: r.Long(5)),
            reference.Id);
        if (found.Count == 0) throw new ArgumentException("That message is not in the backup.");
        var message = found[0];
        if (message.Raw.Length == 0) throw new InvalidDataException("The backup does not hold the content of that message.");
        return new BackupMail(message.Mailbox, PathTo(open, message.Folder), message.Raw, message.Read, message.Flagged,
            new DateTime(message.Received, DateTimeKind.Utc));
    }

    // The folder in the live mailbox that stands for one in a backup, made if it is not there.
    private long Target(long userId, List<(string Name, int Type)> path, bool separate)
    {
        if (separate) path = [("Restored from backup", FolderType.UserMail), .. path.Select(p => (p.Name, FolderType.UserMail))];
        long parent = 0;
        foreach (var (name, type) in path)
        {
            var folders = store.Folders(userId);
            // Restoring into the Outbox would look like mail waiting to leave.
            var wanted = type == FolderType.Outbox ? FolderType.Drafts : type;
            var match = wanted != FolderType.UserMail ? folders.FirstOrDefault(f => f.Type == wanted)
                : folders.FirstOrDefault(f => f.ParentId == parent && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            parent = match?.Id ?? store.CreateFolder(userId, parent, name);
        }
        return parent == 0 ? store.FolderOfType(userId, FolderType.Inbox).Id : parent;
    }

    private bool Put(BackupMail mail, User user, bool separate, Dictionary<(string, long, int, string, string), string> live)
    {
        var folder = Target(user.Id, mail.Path, separate);
        var id = store.AddMessage(user.Id, folder, mail.Raw, mail.Read, mail.Received);
        var added = store.GetMessage(user.Id, id)!;
        var key = Key(mail.Mailbox, added.Received.Ticks, added.Size, added.Subject, added.From);
        if (live.ContainsKey(key))
        {
            store.DiscardMessage(user.Id, id);
            return false;
        }
        live[key] = "restored";
        if (mail.Flagged) store.SetFlagged(user.Id, id, true);
        return true;
    }

    /// <summary>Puts chosen messages back in the mailboxes they came from; what is still there is left alone.</summary>
    public RestoreOutcome RestoreMessages(IReadOnlyList<BackupRef> chosen, bool separate, string? passphrase)
    {
        var (restored, there) = (0, 0);
        var problems = new List<string>();
        var live = new Dictionary<string, Dictionary<(string, long, int, string, string), string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in chosen)
        {
            try
            {
                var mail = Read(reference, passphrase);
                if (store.FindUser(mail.Mailbox) is not { } user)
                {
                    problems.Add($"There is no mailbox {mail.Mailbox} now. Create it, then restore again.");
                    continue;
                }
                if (!live.TryGetValue(user.Email, out var now)) live[user.Email] = now = Live(user.Email);
                if (Put(mail, user, separate, now)) restored++;
                else there++;
            }
            catch (Exception ex) when (Unreadable(ex)) { problems.Add($"{reference.Backup}: {ex.Message}"); }
        }
        return new RestoreOutcome(restored, there, 0, [.. problems.Distinct()]);
    }

    /// <summary>Puts back everything of one mailbox that a backup holds and the mailbox no longer has.</summary>
    public RestoreOutcome RestoreMailbox(string backup, string mailbox, bool separate, string? passphrase)
    {
        var open = Get(backup, passphrase);
        if (store.FindUser(mailbox) is not { } user) throw new ArgumentException($"There is no mailbox {mailbox} now. Create it first.");
        var owner = open.Db.Query("SELECT id FROM users WHERE email=? COLLATE NOCASE", r => (long?)r.Long(0), user.Email).FirstOrDefault()
            ?? throw new ArgumentException("That backup does not hold this mailbox.");
        var ids = open.Db.Query("SELECT id FROM messages WHERE user_id=? ORDER BY received", r => r.Long(0), owner);
        var mail = RestoreMessages([.. ids.Select(id => new BackupRef(backup, id))], separate, passphrase);

        // Contacts, appointments, tasks and notes: those not already there, byte for byte.
        var have = store.Folders(user.Id).Where(f => FolderType.KindOf(f.Type) != FolderKind.Mail)
            .SelectMany(f => store.ItemVersions(user.Id, f.Id))
            .Select(i => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(store.GetItem(user.Id, i.Id)!.Data))).ToHashSet();
        var items = 0;
        foreach (var (folderId, data) in open.Db.Query("SELECT folder_id, data FROM items WHERE user_id=? ORDER BY id",
                     r => (r.Long(0), r.Blob(1)), owner))
        {
            if (!have.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)))) continue;
            var path = PathTo(open, folderId);
            if (path.Count == 0) continue;
            var (name, type) = path[^1];
            var folders = store.Folders(user.Id);
            var target = folders.FirstOrDefault(f => f.Type == type && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?.Id ?? store.CreateFolder(user.Id, 0, name, type);
            store.AddItem(user.Id, target, data);
            items++;
        }
        return mail with { Items = items };
    }

    private void Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not remove the unpacked backup {Folder}: {Error}", folder, ex.Message);
        }
    }

    /// <summary>Closes and removes unpacked backups that have not been used since the given time.</summary>
    private async Task CloseAsync(DateTime before)
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var (name, open) in _open.Where(o => o.Value.Used < before).ToList())
            {
                open.Db.Dispose();
                _open.TryRemove(name, out _);
                Remove(open.Folder);
            }
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Remove(Root); // left over from a server that did not stop cleanly
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) await CloseAsync(DateTime.UtcNow - Idle);
        }
        catch (OperationCanceledException) { }
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await CloseAsync(DateTime.MaxValue);
        Remove(Root);
    }
}
