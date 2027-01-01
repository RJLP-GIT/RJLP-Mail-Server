using MimeKit;

namespace RJLP.MailServer.Storage;

/// <summary>Folder type numbers defined by ActiveSync (MS-ASCMD, FolderSync).</summary>
public static class FolderType
{
    /// <summary>Received mail.</summary>
    public const int Inbox = 2;
    /// <summary>Unsent drafts.</summary>
    public const int Drafts = 3;
    /// <summary>Deleted Items.</summary>
    public const int Deleted = 4;
    /// <summary>Sent Items.</summary>
    public const int Sent = 5;
    /// <summary>Outbox.</summary>
    public const int Outbox = 6;
    /// <summary>The default calendar.</summary>
    public const int Calendar = 8;
    /// <summary>The default task list.</summary>
    public const int Tasks = 7;
    /// <summary>The default notes folder.</summary>
    public const int Notes = 10;
    /// <summary>An additional task list.</summary>
    public const int UserTasks = 15;
    /// <summary>An additional notes folder.</summary>
    public const int UserNotes = 17;
    /// <summary>The default contact list.</summary>
    public const int Contacts = 9;
    /// <summary>A mail folder created by a user (or shared).</summary>
    public const int UserMail = 12;
    /// <summary>An additional or shared calendar.</summary>
    public const int UserCalendar = 13;
    /// <summary>An additional or shared contact list.</summary>
    public const int UserContacts = 14;

    /// <summary>What kind of items a folder of this type holds.</summary>
    public static FolderKind KindOf(int type) => type switch
    {
        Calendar or UserCalendar => FolderKind.Calendar,
        Contacts or UserContacts => FolderKind.Contacts,
        Tasks or UserTasks => FolderKind.Tasks,
        Notes or UserNotes => FolderKind.Notes,
        _ => FolderKind.Mail
    };

    /// <summary>True for folders a user created, which may therefore be renamed or deleted.</summary>
    public static bool IsUserCreated(int type) => type is UserMail or UserCalendar or UserContacts or UserTasks or UserNotes;
}

/// <summary>Kinds of folder content.</summary>
public enum FolderKind
{
    /// <summary>Email messages.</summary>
    Mail,
    /// <summary>Calendar events.</summary>
    Calendar,
    /// <summary>Contacts.</summary>
    Contacts,
    /// <summary>To-do items.</summary>
    Tasks,
    /// <summary>Notes.</summary>
    Notes
}

/// <summary>A mailbox account. A QuotaMb of 0 means unlimited.</summary>
public sealed record User(long Id, string Email, string DisplayName, string PasswordHash, bool Enabled = true, int QuotaMb = 0,
    Protocol Blocked = 0, bool AppPasswordOnly = false, bool Directory = false, string Resource = "")
{
    /// <summary>True if the mailbox is enabled and this way in has not been switched off.</summary>
    public bool Allows(Protocol protocol) => Enabled && (Blocked & protocol) == 0;
}
/// <summary>A stored folder.</summary>
public sealed record Folder(long Id, long UserId, long ParentId, string Name, int Type);

/// <summary>Message metadata; the MIME content is loaded separately.</summary>
public sealed record MessageInfo(long Id, long FolderId, string Subject, string From, string To, long ReceivedTicks, bool Read, bool Flagged, int Size,
    string Start = "")
{
    /// <summary>When the message arrived (UTC).</summary>
    public DateTime Received => new(ReceivedTicks, DateTimeKind.Utc);
}

/// <summary>A phone or other client that has connected.</summary>
public sealed record Device(long UserId, string DeviceId, string DeviceType, long PolicyKey, long PendingPolicyKey, bool WipeRequested, long LastSeenTicks, bool Approved);
/// <summary>A message waiting to be sent to one recipient.</summary>
public sealed record QueueItem(long Id, string Sender, string Recipient, byte[] Raw, int Attempts, long CreatedTicks, string Origin,
    Mail.Notify Asked = Mail.Notify.Default, bool Warned = false);

/// <summary>All persistent state: accounts, folders, messages, device sync state and the outbound queue.</summary>
public sealed partial class MailStore : IDisposable
{
    private readonly SqliteDb _db;
    private readonly TraceCipher _secrets;

    /// <summary>Raised with the user id whenever that user's folders or messages change.</summary>
    public event Action<long>? Changed;

    /// <summary>Opens (creating or upgrading) the database.</summary>
    public MailStore(string file, byte[]? key = null)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _db = new SqliteDb(file, key);
        _secrets = new TraceCipher(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, TraceCipher.FileName));
        _db.Script("""
            CREATE TABLE IF NOT EXISTS users(id INTEGER PRIMARY KEY AUTOINCREMENT, email TEXT NOT NULL UNIQUE,
              display_name TEXT NOT NULL, password_hash TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS aliases(address TEXT PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS folders(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, parent_id INTEGER NOT NULL, name TEXT NOT NULL,
              type INTEGER NOT NULL, UNIQUE(user_id, parent_id, name));
            CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
              subject TEXT NOT NULL, sender TEXT NOT NULL, recipients TEXT NOT NULL, body_text TEXT NOT NULL,
              received INTEGER NOT NULL, is_read INTEGER NOT NULL, flagged INTEGER NOT NULL, size INTEGER NOT NULL, raw BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS messages_folder ON messages(user_id, folder_id, received);
            CREATE TABLE IF NOT EXISTS devices(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              device_id TEXT NOT NULL, device_type TEXT NOT NULL, policy_key INTEGER NOT NULL DEFAULT 0,
              pending_key INTEGER NOT NULL DEFAULT 0, wipe INTEGER NOT NULL DEFAULT 0, last_seen INTEGER NOT NULL,
              PRIMARY KEY(user_id, device_id));
            CREATE TABLE IF NOT EXISTS sync_states(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              device_id TEXT NOT NULL, collection TEXT NOT NULL, sync_key INTEGER NOT NULL, state TEXT NOT NULL,
              PRIMARY KEY(user_id, device_id, collection, sync_key));
            CREATE TABLE IF NOT EXISTS queue(id INTEGER PRIMARY KEY AUTOINCREMENT, sender TEXT NOT NULL, recipient TEXT NOT NULL,
              raw BLOB NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, next_attempt INTEGER NOT NULL, created INTEGER NOT NULL,
              last_error TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS admins(name TEXT PRIMARY KEY, password_hash TEXT NOT NULL);
            """);
        // Columns added after the first schema; older databases are upgraded in place.
        var columns = _db.Query("SELECT name FROM pragma_table_info('users')", r => r.Text(0));
        if (!columns.Contains("enabled")) _db.Script("ALTER TABLE users ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1");
        if (!columns.Contains("quota_mb")) _db.Script("ALTER TABLE users ADD COLUMN quota_mb INTEGER NOT NULL DEFAULT 0");
        CreateCollaborationSchema();
        CreateAdminSchema();
        CreateFeatureSchema();
        CreateAccessSchema();
        CreateRecoverySchema();
        CreateDavSchema();
        CreateLifecycleSchema();
        CreateOrganizationSchema();
        CreateListSchema();
        CreateRoleSchema();
        CreateSignInSchema();
        CreatePasskeySchema();
        CreateLaterSchema();
        CreateRetentionSchema();
        CreateGreylistSchema();
        CreateExtrasSchema();
        CreateAccountSchema();
        CreateTlsSchema();
        CreateSearchIndex();
        // Mailboxes made before a standard folder existed get it now.
        foreach (var id in _db.Query("SELECT id FROM users", r => r.Long(0))) EnsureStandardFolders(id);
    }

    /// <inheritdoc/>
    public void Dispose() => _db.Dispose();

    private void Notify(long userId) => Changed?.Invoke(userId);
    /// <summary>Says why an address may not be given out here, or null. Keeps each site to its own domains.</summary>
    public Func<string, string?>? AddressRefused { get; set; }

    private void Allowed(string address)
    {
        if (AddressRefused?.Invoke(Norm(address)) is { } problem) throw new ArgumentException(problem);
    }

    private static string Norm(string address) => address.Trim().ToLowerInvariant();

    // ---- users ----

    private const string UserCols = "id, email, display_name, password_hash, enabled, quota_mb, blocked, app_only, directory, resource";
    private static User MapUser(SqliteDb.SqliteRow r) => new(r.Long(0), r.Text(1), r.Text(2), r.Text(3), r.Int(4) != 0, r.Int(5),
        (Protocol)r.Int(6), r.Int(7) != 0, r.Int(8) != 0, r.Text(9));

    /// <summary>Creates a mailbox with its standard folders.</summary>
    public User CreateUser(string email, string displayName, string passwordHash)
    {
        email = Norm(email);
        if (!MailboxAddress.TryParse(email, out var parsed) || parsed.Address != email || email.Count(c => c == '@') != 1)
            throw new ArgumentException("Not a valid email address.");
        return _db.Transaction(() =>
        {
            if (AddressInUse(email)) throw new ArgumentException("Address already in use.");
            Allowed(email);
            var id = _db.Insert("INSERT INTO users(email, display_name, password_hash) VALUES(?,?,?)",
                email, string.IsNullOrWhiteSpace(displayName) ? email : displayName, passwordHash);
            foreach (var (name, type) in new[] { ("Inbox", FolderType.Inbox), ("Drafts", FolderType.Drafts),
                         ("Deleted Items", FolderType.Deleted), ("Sent Items", FolderType.Sent),
                         ("Outbox", FolderType.Outbox), ("Junk Email", FolderType.UserMail) })
                _db.Execute("INSERT INTO folders(user_id, parent_id, name, type) VALUES(?,0,?,?)", id, name, type);
            EnsureStandardFolders(id);
            return new User(id, email, displayName, passwordHash);
        });
    }

    /// <summary>A mailbox by primary address.</summary>
    public User? FindUser(string email) =>
        _db.Query($"SELECT {UserCols} FROM users WHERE email=?", MapUser, Norm(email)).FirstOrDefault();

    /// <summary>Resolves a delivery address, following aliases.</summary>
    public User? FindRecipient(string address) => FindUser(address) ??
        _db.Query($"SELECT {UserCols} FROM users WHERE id=(SELECT user_id FROM aliases WHERE address=?)", MapUser, Norm(address)).FirstOrDefault();

    /// <summary>True if any mailbox or alias is in this domain.</summary>
    public bool HasDomain(string domain) => _db.Query(
        "SELECT 1 FROM users WHERE substr(email, instr(email,'@')+1)=?1 UNION ALL SELECT 1 FROM aliases WHERE substr(address, instr(address,'@')+1)=?1 " +
        "UNION ALL SELECT 1 FROM groups WHERE substr(address, instr(address,'@')+1)=?1 LIMIT 1",
        r => r.Int(0), Norm(domain)).Count > 0;

    /// <summary>All mailboxes.</summary>
    public List<User> Users() => _db.Query($"SELECT {UserCols} FROM users ORDER BY email", MapUser);
    /// <summary>Replaces a password hash.</summary>
    public void SetPassword(long userId, string hash) => _db.Execute("UPDATE users SET password_hash=? WHERE id=?", hash, userId);
    /// <summary>Deletes a mailbox and everything in it.</summary>
    public void DeleteUser(long userId)
    {
        if (IsHeld(userId)) throw new ArgumentException("This mailbox is on legal hold. Lift the hold before deleting it.");
        var members = SharedWith(userId);
        _db.Transaction(() =>
        {
            if (GetUser(userId) is { } user) _db.Execute("DELETE FROM group_members WHERE address=?", user.Email);
            DeletePasskeys(PasskeyOwner(userId));
            _db.Execute("DELETE FROM users WHERE id=?", userId);
        });
        foreach (var member in members) Notify(member);
    }

    /// <summary>A mailbox by id.</summary>
    public User? GetUser(long id) => _db.Query($"SELECT {UserCols} FROM users WHERE id=?", MapUser, id).FirstOrDefault();

    /// <summary>Changes account settings. A quota of 0 means unlimited.</summary>
    public void UpdateUser(long userId, string displayName, bool enabled, int quotaMb) => _db.Execute(
        "UPDATE users SET display_name=?, enabled=?, quota_mb=? WHERE id=?", displayName, enabled, Math.Max(0, quotaMb), userId);

    /// <summary>Message count and total size of a mailbox.</summary>
    public (long Messages, long Bytes) Usage(long userId) => _db.Query(
        "SELECT COUNT(*), COALESCE(SUM(size),0) FROM messages WHERE user_id=?", r => (r.Long(0), r.Long(1)), userId)[0];

    /// <summary>True once a mailbox has reached its storage limit.</summary>
    public bool IsOverQuota(User user) => user.QuotaMb > 0 && Usage(user.Id).Bytes >= user.QuotaMb * 1024L * 1024L;

    // ---- administrators ----

    /// <summary>True once any web administrator exists.</summary>
    public bool HasAdmins() => _db.Query("SELECT 1 FROM admins LIMIT 1", r => r.Int(0)).Count > 0;
    /// <summary>Password hash of an administrator, or null.</summary>
    public string? AdminHash(string name) =>
        _db.Query("SELECT password_hash FROM admins WHERE name=?", r => r.Text(0), Norm(name)).FirstOrDefault();
    /// <summary>Administrator names.</summary>
    public List<string> Admins() => _db.Query("SELECT name FROM admins ORDER BY name", r => r.Text(0));
    /// <summary>Creates an administrator or replaces their password.</summary>
    public void SetAdmin(string name, string hash) => _db.Execute(
        "INSERT INTO admins(name, password_hash) VALUES(?,?) ON CONFLICT(name) DO UPDATE SET password_hash=excluded.password_hash",
        Norm(name), hash);
    /// <summary>Removes an administrator.</summary>
    public bool DeleteAdmin(string name)
    {
        DeletePasskeys(PasskeyOwner(name));
        return _db.Execute("DELETE FROM admins WHERE name=?", Norm(name)) > 0;
    }

    /// <summary>Writes a consistent copy of the database, safe while the server is running.</summary>
    public void Backup(string file) => _db.Execute("VACUUM INTO ?", file);

    /// <summary>Adds another address for a mailbox.</summary>
    public void AddAlias(string alias, long userId) => _db.Transaction(() =>
    {
        if (AddressInUse(alias)) throw new ArgumentException("Address already in use.");
        Allowed(alias);
        _db.Execute("INSERT INTO aliases(address, user_id) VALUES(?,?)", Norm(alias), userId);
    });
    /// <summary>Removes an alias.</summary>
    public bool DeleteAlias(string alias) => _db.Execute("DELETE FROM aliases WHERE address=?", Norm(alias)) > 0;
    /// <summary>All aliases with the mailbox each delivers to.</summary>
    public List<(string Alias, string Email)> Aliases() => _db.Query(
        "SELECT a.address, u.email FROM aliases a JOIN users u ON u.id=a.user_id ORDER BY a.address", r => (r.Text(0), r.Text(1)));

    // ---- folders ----

    private const string FolderCols = "id, user_id, parent_id, name, type";
    private static Folder MapFolder(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Long(2), r.Text(3), r.Int(4));

    /// <summary>A mailbox's own folders.</summary>
    public List<Folder> Folders(long userId) => _db.Query($"SELECT {FolderCols} FROM folders WHERE user_id=? ORDER BY id", MapFolder, userId);
    /// <summary>One of a mailbox's own folders.</summary>
    public Folder? GetFolder(long userId, long id) =>
        _db.Query($"SELECT {FolderCols} FROM folders WHERE user_id=? AND id=?", MapFolder, userId, id).FirstOrDefault();
    /// <summary>The first folder of a standard type, such as the Inbox.</summary>
    public Folder FolderOfType(long userId, int type) =>
        _db.Query($"SELECT {FolderCols} FROM folders WHERE user_id=? AND type=? ORDER BY id LIMIT 1", MapFolder, userId, type).First();

    /// <summary>True if a sibling folder already has this name.</summary>
    public bool FolderNameTaken(long userId, long parentId, string name, long exceptId = 0) => _db.Query(
        "SELECT id FROM folders WHERE user_id=? AND parent_id=? AND name=? COLLATE NOCASE AND id<>?",
        r => r.Long(0), userId, parentId, name, exceptId).Count > 0;

    /// <summary>Creates a folder and returns its id.</summary>
    public long CreateFolder(long userId, long parentId, string name, int type = FolderType.UserMail)
    {
        var id = _db.Insert("INSERT INTO folders(user_id, parent_id, name, type) VALUES(?,?,?,?)", userId, parentId, name, type);
        Notify(userId);
        return id;
    }

    /// <summary>Renames or moves a folder.</summary>
    public void UpdateFolder(long userId, long id, long parentId, string name)
    {
        _db.Execute("UPDATE folders SET parent_id=?, name=? WHERE user_id=? AND id=?", parentId, name, userId, id);
        Notify(userId);
    }

    /// <summary>Deletes a folder, its subfolders and their messages.</summary>
    public void DeleteFolder(long userId, long id)
    {
        _db.Transaction(() =>
        {
            foreach (var child in Folders(userId).Where(f => f.ParentId == id)) DeleteFolder(userId, child.Id);
            foreach (var message in Messages(userId, id)) Keep(userId, message.Id);
            foreach (var (item, _) in ItemVersions(userId, id)) KeepItem(userId, item);
            _db.Execute("DELETE FROM folders WHERE user_id=? AND id=?", userId, id);
        });
        Notify(userId);
    }

    /// <summary>True if folderId is ancestorId or lies beneath it; used to prevent cycles.</summary>
    public bool IsDescendant(long userId, long folderId, long ancestorId)
    {
        var parents = Folders(userId).ToDictionary(f => f.Id, f => f.ParentId);
        for (var i = 0; i <= parents.Count && folderId != 0; i++)
        {
            if (folderId == ancestorId) return true;
            folderId = parents.GetValueOrDefault(folderId);
        }
        return false;
    }

    // ---- messages ----

    private const string MsgCols = "id, folder_id, subject, sender, recipients, received, is_read, flagged, size, substr(body_text,1,400)";
    private static MessageInfo MapMessage(SqliteDb.SqliteRow r) =>
        new(r.Long(0), r.Long(1), r.Text(2), r.Text(3), r.Text(4), r.Long(5), r.Int(6) != 0, r.Int(7) != 0, r.Int(8), r.Text(9));

    /// <summary>Stores a message, indexing its headers and text for search.</summary>
    public long AddMessage(long userId, long folderId, byte[] raw, bool read = false, DateTime? received = null)
    {
        string subject = "", from = "", to = "", body = "", attached = "";
        try
        {
            using var mime = MimeMessage.Load(new MemoryStream(raw));
            subject = mime.Subject ?? "";
            from = mime.From.ToString();
            to = string.Join(", ", new[] { mime.To.ToString(), mime.Cc.ToString() }.Where(s => s.Length > 0));
            body = mime.TextBody ?? mime.HtmlBody ?? "";
            attached = Mail.AttachmentText.Of(mime);
        }
        catch (FormatException)
        {
            // Unparseable mail is still stored so nothing accepted over SMTP is lost.
        }
        if (body.Length > 100_000) body = body[..100_000];
        var id = _db.Insert(
            "INSERT INTO messages(user_id, folder_id, subject, sender, recipients, body_text, received, is_read, flagged, size, raw, attach_text) VALUES(?,?,?,?,?,?,?,?,0,?,?,?)",
            userId, folderId, subject, from, to, body, (received ?? DateTime.UtcNow).Ticks, read, raw.Length, raw, attached);
        Notify(userId);
        return id;
    }

    /// <summary>Messages in a folder, newest first.</summary>
    public List<MessageInfo> Messages(long userId, long folderId, DateTime? since = null) => _db.Query(
        $"SELECT {MsgCols} FROM messages WHERE user_id=? AND folder_id=? AND received>=? ORDER BY received DESC, id DESC",
        MapMessage, userId, folderId, since?.Ticks ?? 0L);

    /// <summary>A message of a mailbox.</summary>
    public MessageInfo? GetMessage(long userId, long id) =>
        _db.Query($"SELECT {MsgCols} FROM messages WHERE user_id=? AND id=?", MapMessage, userId, id).FirstOrDefault();

    /// <summary>The full MIME source of a message.</summary>
    public byte[]? GetRaw(long userId, long id) =>
        _db.Query("SELECT raw FROM messages WHERE user_id=? AND id=?", r => r.Blob(0), userId, id).FirstOrDefault();

    /// <summary>Marks a message read or unread.</summary>
    public void SetRead(long userId, long id, bool read)
    {
        if (_db.Execute("UPDATE messages SET is_read=? WHERE user_id=? AND id=?", read, userId, id) > 0) Notify(userId);
    }

    /// <summary>Sets or clears the follow-up flag.</summary>
    public void SetFlagged(long userId, long id, bool flagged)
    {
        if (_db.Execute("UPDATE messages SET flagged=? WHERE user_id=? AND id=?", flagged, userId, id) > 0) Notify(userId);
    }

    /// <summary>Moves a message, possibly into a folder of another (shared) mailbox.</summary>
    public bool MoveMessage(long userId, long id, long folderId)
    {
        if (FolderOwner(folderId) is { } target && target != userId) KeepIfHeld(userId, id);
        if (FolderOwner(folderId) is not { } owner ||
            _db.Execute("UPDATE messages SET folder_id=?, user_id=? WHERE user_id=? AND id=?", folderId, owner, userId, id) == 0)
            return false;
        Notify(userId);
        if (owner != userId) Notify(owner);
        return true;
    }

    /// <summary>Permanently deletes a message.</summary>
    public void DeleteMessage(long userId, long id)
    {
        var gone = _db.Transaction(() =>
        {
            Keep(userId, id);
            Purge(userId);
            return _db.Execute("DELETE FROM messages WHERE user_id=? AND id=?", userId, id) > 0;
        });
        if (gone) Notify(userId);
    }

    /// <summary>Removes a message that was never wanted, such as an imported duplicate, without keeping it for recovery.</summary>
    public void DiscardMessage(long userId, long id)
    {
        var gone = _db.Transaction(() =>
        {
            KeepIfHeld(userId, id);
            return _db.Execute("DELETE FROM messages WHERE user_id=? AND id=?", userId, id) > 0;
        });
        if (gone) Notify(userId);
    }

    /// <summary>Case-insensitive text search of headers and bodies.</summary>
    public List<MessageInfo> Search(long userId, string text, long? folderId, int limit)
    {
        var like = "%" + text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
        // Three characters are the least the index can look for.
        if (SearchIndexReady && text.EnumerateRunes().Count() >= 3)
            return _db.Query($"""
                SELECT {MsgCols} FROM messages WHERE user_id=?1 AND (?2=0 OR folder_id=?2) AND
                  id IN (SELECT rowid FROM message_words WHERE message_words MATCH ?3)
                ORDER BY received DESC LIMIT ?4
                """, MapMessage, userId, folderId ?? 0L, "\"" + text.Replace("\"", "\"\"") + "\"", limit);
        return _db.Query($"""
            SELECT {MsgCols} FROM messages WHERE user_id=?1 AND (?2=0 OR folder_id=?2) AND
              (subject LIKE ?3 ESCAPE '\' OR sender LIKE ?3 ESCAPE '\' OR recipients LIKE ?3 ESCAPE '\' OR body_text LIKE ?3 ESCAPE '\' OR attach_text LIKE ?3 ESCAPE '\')
            ORDER BY received DESC LIMIT ?4
            """, MapMessage, userId, folderId ?? 0L, like, limit);
    }

    // ---- devices and sync state ----

    private const string DeviceCols = "user_id, device_id, device_type, policy_key, pending_key, wipe, last_seen, approved";
    private static Device MapDevice(SqliteDb.SqliteRow r) =>
        new(r.Long(0), r.Text(1), r.Text(2), r.Long(3), r.Long(4), r.Int(5) != 0, r.Long(6), r.Int(7) != 0);

    /// <summary>Records that a device connected, creating it the first time.</summary>
    public Device TouchDevice(long userId, string deviceId, string deviceType, bool allowNew = true) => _db.Transaction(() =>
    {
        _db.Execute("""
            INSERT INTO devices(user_id, device_id, device_type, last_seen, approved) VALUES(?,?,?,?,?)
            ON CONFLICT(user_id, device_id) DO UPDATE SET device_type=excluded.device_type, last_seen=excluded.last_seen
            """, userId, deviceId, deviceType, DateTime.UtcNow.Ticks, allowNew);
        return _db.Query($"SELECT {DeviceCols} FROM devices WHERE user_id=? AND device_id=?", MapDevice, userId, deviceId)[0];
    });

    /// <summary>The devices of a mailbox.</summary>
    public List<Device> Devices(long userId) => _db.Query($"SELECT {DeviceCols} FROM devices WHERE user_id=?", MapDevice, userId);
    /// <summary>Stores the current and pending provisioning keys.</summary>
    public void SetPolicyKeys(long userId, string deviceId, long key, long pending) =>
        _db.Execute("UPDATE devices SET policy_key=?, pending_key=? WHERE user_id=? AND device_id=?", key, pending, userId, deviceId);
    /// <summary>Requests or cancels a remote wipe.</summary>
    public bool SetWipe(long userId, string deviceId, bool wipe) =>
        _db.Execute("UPDATE devices SET wipe=? WHERE user_id=? AND device_id=?", wipe, userId, deviceId) > 0;

    /// <summary>Forgets a device and its sync state.</summary>
    public bool RemoveDevice(long userId, string deviceId) => _db.Transaction(() =>
    {
        _db.Execute("DELETE FROM sync_states WHERE user_id=? AND device_id=?", userId, deviceId);
        return _db.Execute("DELETE FROM devices WHERE user_id=? AND device_id=?", userId, deviceId) > 0;
    });

    /// <summary>The sync state saved under a particular key, or null.</summary>
    public string? LoadState(long userId, string deviceId, string collection, long syncKey) => _db.Query(
        "SELECT state FROM sync_states WHERE user_id=? AND device_id=? AND collection=? AND sync_key=?",
        r => r.Text(0), userId, deviceId, collection, syncKey).FirstOrDefault();

    /// <summary>The newest saved sync state.</summary>
    public (long Key, string State)? LatestState(long userId, string deviceId, string collection) => _db.Query(
        "SELECT sync_key, state FROM sync_states WHERE user_id=? AND device_id=? AND collection=? ORDER BY sync_key DESC LIMIT 1",
        r => ((long, string)?)(r.Long(0), r.Text(1)), userId, deviceId, collection).FirstOrDefault();

    /// <summary>
    /// Stores the state for <paramref name="syncKey"/>, keeping only the immediately preceding one
    /// so a client that lost our response can retry.
    /// </summary>
    public void SaveState(long userId, string deviceId, string collection, long syncKey, string state) => _db.Transaction(() =>
    {
        _db.Execute("DELETE FROM sync_states WHERE user_id=? AND device_id=? AND collection=? AND (sync_key<? OR sync_key>=?)",
            userId, deviceId, collection, syncKey - 1, syncKey);
        _db.Execute("INSERT INTO sync_states(user_id, device_id, collection, sync_key, state) VALUES(?,?,?,?,?)",
            userId, deviceId, collection, syncKey, state);
    });

    /// <summary>Forgets a folder's sync state, as when a device starts again.</summary>
    public void ResetStates(long userId, string deviceId, string collection) =>
        _db.Execute("DELETE FROM sync_states WHERE user_id=? AND device_id=? AND collection=?", userId, deviceId, collection);

    // ---- outbound queue ----

    /// <summary>Queues a message for delivery elsewhere.</summary>
    public void Enqueue(string sender, string recipient, byte[] raw)
    {
        var now = DateTime.UtcNow.Ticks;
        _db.Execute("INSERT INTO queue(sender, recipient, raw, next_attempt, created, origin, notify) VALUES(?,?,?,?,?,?,?)",
            sender, recipient, raw, now, now, _secrets.Seal(TraceOrigin.Address),
            sender.Length == 0 ? 0 : (int)Mail.DeliveryRequest.For(recipient));
    }

    /// <summary>Queued messages whose next attempt is due.</summary>
    public List<QueueItem> DueQueue(int limit) => _db.Query(
        "SELECT id, sender, recipient, raw, attempts, created, origin, notify, warned FROM queue WHERE next_attempt<=? ORDER BY next_attempt LIMIT ?",
        r => new QueueItem(r.Long(0), r.Text(1), r.Text(2), r.Blob(3), r.Int(4), r.Long(5), _secrets.Open(r.Text(6)) ?? "", (Mail.Notify)r.Int(7), r.Int(8) != 0),
        DateTime.UtcNow.Ticks, limit);

    /// <summary>Notes that the sender has been told a message is delayed, so that they are told only once.</summary>
    public void MarkQueueWarned(long id) => _db.Execute("UPDATE queue SET warned=1 WHERE id=?", id);

    /// <summary>The queue without message contents.</summary>
    public List<(long Id, string Sender, string Recipient, int Attempts, string Error)> QueueSummary() => _db.Query(
        "SELECT id, sender, recipient, attempts, last_error FROM queue ORDER BY id",
        r => (r.Long(0), r.Text(1), r.Text(2), r.Int(3), r.Text(4)));

    /// <summary>Records a failed attempt and when to try again.</summary>
    public void Reschedule(long id, TimeSpan delay, string error) => _db.Execute(
        "UPDATE queue SET attempts=attempts+1, next_attempt=?, last_error=? WHERE id=?", DateTime.UtcNow.Add(delay).Ticks, error, id);

    /// <summary>Makes a queued message due immediately.</summary>
    public void RetryNow(long id) => _db.Execute("UPDATE queue SET next_attempt=? WHERE id=?", DateTime.UtcNow.Ticks, id);
    /// <summary>Removes a queued message.</summary>
    public void Dequeue(long id) => _db.Execute("DELETE FROM queue WHERE id=?", id);
}
