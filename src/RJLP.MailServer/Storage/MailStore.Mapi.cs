using MimeKit;

namespace RJLP.MailServer.Storage;

public sealed partial class MailStore
{
    // Kinds of numbered object.
    public const int MapiMessageKind = 0, MapiItemKind = 1, MapiFolderKind = 2, MapiSettingKind = 3;

    private void CreateMapiSchema()
    {
        _db.Script("""
            CREATE TABLE IF NOT EXISTS mapi_names(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, name TEXT NOT NULL, UNIQUE(user_id, name));
            CREATE TABLE IF NOT EXISTS mapi_seq(name TEXT PRIMARY KEY, n INTEGER NOT NULL);
            INSERT OR IGNORE INTO mapi_seq VALUES('change', 1), ('id', 0);
            CREATE TABLE IF NOT EXISTS mapi_changes(kind INTEGER NOT NULL, id INTEGER NOT NULL, cn INTEGER NOT NULL,
              read_cn INTEGER NOT NULL, PRIMARY KEY(kind, id));
            CREATE TABLE IF NOT EXISTS mapi_ids(kind INTEGER NOT NULL, id INTEGER NOT NULL, counter INTEGER NOT NULL UNIQUE,
              PRIMARY KEY(kind, id));
            CREATE TABLE IF NOT EXISTS mapi_settings(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, folder INTEGER NOT NULL, data BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS mapi_settings_folder ON mapi_settings(user_id, folder);
            CREATE TABLE IF NOT EXISTS mapi_props(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              folder INTEGER NOT NULL, prop INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY(user_id, folder, prop));
            """);
        // Triggers number each change, however it was made: by a phone, IMAP, web mail or arriving mail.
        const string next = "UPDATE mapi_seq SET n=n+1 WHERE name='change';";
        foreach (var (table, kind, columns) in new[] { ("messages", 0, "raw, flagged, folder_id"), ("items", 1, "data, folder_id"), ("folders", 2, "name, parent_id"), ("mapi_settings", 3, "data, folder") })
        {
            var add = $"INSERT OR REPLACE INTO mapi_changes SELECT {kind}, NEW.id, n, n FROM mapi_seq WHERE name='change';";
            var change = $"INSERT INTO mapi_changes SELECT {kind}, NEW.id, n, 1 FROM mapi_seq WHERE name='change' " +
                         "ON CONFLICT(kind, id) DO UPDATE SET cn=excluded.cn;";
            _db.Script($"CREATE TRIGGER IF NOT EXISTS mapi_{table}_added AFTER INSERT ON {table} BEGIN {next} {add} END");
            _db.Script($"CREATE TRIGGER IF NOT EXISTS mapi_{table}_changed AFTER UPDATE OF {columns} ON {table} BEGIN {next} {change} END");
            _db.Script($"CREATE TRIGGER IF NOT EXISTS mapi_{table}_gone AFTER DELETE ON {table} BEGIN DELETE FROM mapi_changes WHERE kind={kind} AND id=OLD.id; DELETE FROM mapi_ids WHERE kind={kind} AND id=OLD.id; END");
        }
        _db.Script($"CREATE TRIGGER IF NOT EXISTS mapi_messages_read AFTER UPDATE OF is_read ON messages WHEN OLD.is_read<>NEW.is_read BEGIN {next} " +
                   "INSERT INTO mapi_changes SELECT 0, NEW.id, 1, n FROM mapi_seq WHERE name='change' ON CONFLICT(kind, id) DO UPDATE SET read_cn=excluded.read_cn; END");
    }

    // Outlook's own settings messages (views and the like), kept per folder. The folder is Outlook's number for it.

    public List<long> Settings(long userId, long folder) =>
        _db.Query("SELECT id FROM mapi_settings WHERE user_id=? AND folder=? ORDER BY id", r => r.Long(0), userId, folder);

    public (long Folder, byte[] Data)? Setting(long userId, long id) => _db.Query(
        "SELECT folder, data FROM mapi_settings WHERE user_id=? AND id=?", r => ((long, byte[])?)(r.Long(0), r.Blob(1)), userId, id).FirstOrDefault();

    /// <summary>Adds (id 0) or replaces a settings message. Returns 0 when the mailbox holds too many.</summary>
    public long SaveSetting(long userId, long folder, long id, byte[] data)
    {
        if (id != 0)
            return _db.Execute("UPDATE mapi_settings SET data=? WHERE user_id=? AND id=?", data, userId, id) > 0 ? id : 0;
        if (_db.Query("SELECT COUNT(*) FROM mapi_settings WHERE user_id=?", r => r.Int(0), userId).First() >= 500) return 0;
        return _db.Insert("INSERT INTO mapi_settings(user_id, folder, data) VALUES(?,?,?)", userId, folder, data);
    }

    public void DeleteSetting(long userId, long id) => _db.Execute("DELETE FROM mapi_settings WHERE user_id=? AND id=?", userId, id);

    /// <summary>Properties Outlook has set on a folder, or on the mailbox (folder 0).</summary>
    public List<(int Id, byte[] Data)> FolderSettings(long userId, long folder) =>
        _db.Query("SELECT prop, data FROM mapi_props WHERE user_id=? AND folder=?", r => (r.Int(0), r.Blob(1)), userId, folder);

    public void SetFolderSetting(long userId, long folder, int prop, byte[]? data)
    {
        if (data is null) _db.Execute("DELETE FROM mapi_props WHERE user_id=? AND folder=? AND prop=?", userId, folder, prop);
        else if (_db.Query("SELECT COUNT(*) FROM mapi_props WHERE user_id=?", r => r.Int(0), userId).First() < 2000)
            _db.Execute("INSERT OR REPLACE INTO mapi_props(user_id, folder, prop, data) VALUES(?,?,?,?)", userId, folder, prop, data);
    }

    /// <summary>The plain text of a message as stored for searching.</summary>
    public string MessageText(long userId, long id) =>
        _db.Query("SELECT body_text FROM messages WHERE user_id=? AND id=?", r => r.Text(0), userId, id).FirstOrDefault() ?? "";

    /// <summary>The highest change number given so far.</summary>
    public long LastChange() => _db.Query("SELECT n FROM mapi_seq WHERE name='change'", r => r.Long(0)).First();

    /// <summary>The change numbers of the content and the read mark. Things older than the numbering are 1.</summary>
    public (long Change, long Read) ChangeNumbers(int kind, long id) => _db.Query(
        "SELECT cn, read_cn FROM mapi_changes WHERE kind=? AND id=?", r => ((long, long)?)(r.Long(0), r.Long(1)), kind, id).FirstOrDefault() ?? (1, 1);

    /// <summary>Every message and item of a mailbox with its folder and change numbers, to see what has changed.</summary>
    public List<(int Kind, long Id, long Folder, bool Unread, long Change, long Read, long Chosen)> ObjectStates(long userId) => _db.Query("""
        SELECT 0, o.id, o.folder_id, o.is_read=0, COALESCE(c.cn, 1), COALESCE(c.read_cn, 1), COALESCE(i.counter, 0) FROM messages o
          LEFT JOIN mapi_changes c ON c.kind=0 AND c.id=o.id LEFT JOIN mapi_ids i ON i.kind=0 AND i.id=o.id WHERE o.user_id=?
        UNION ALL
        SELECT 1, o.id, o.folder_id, 0, COALESCE(c.cn, 1), COALESCE(c.read_cn, 1), COALESCE(i.counter, 0) FROM items o
          LEFT JOIN mapi_changes c ON c.kind=1 AND c.id=o.id LEFT JOIN mapi_ids i ON i.kind=1 AND i.id=o.id WHERE o.user_id=?
        """, r => (r.Int(0), r.Long(1), r.Long(2), r.Int(3) != 0, r.Long(4), r.Long(5), r.Long(6)), userId, userId);

    /// <summary>Numbers Outlook may give to things it creates.</summary>
    public long ReserveIds(int count) => _db.Query("UPDATE mapi_seq SET n=n+? WHERE name='id' RETURNING n", r => r.Long(0), (long)count).First() - count;

    /// <summary>
    /// Remembers the number Outlook chose for something it created. Only a number this server handed out, and
    /// not yet in use, is taken: otherwise one mailbox could claim what belongs to another.
    /// </summary>
    public void SetOutlookId(int kind, long id, long counter) => _db.Transaction(() =>
    {
        const long first = 0x0300_0000_0000;
        var handedOut = _db.Query("SELECT n FROM mapi_seq WHERE name='id'", r => r.Long(0)).First();
        if (counter < first || counter >= first + handedOut ||
            _db.Query("SELECT 1 FROM mapi_ids WHERE counter=?", r => r.Int(0), counter).Count > 0) return 0;
        return _db.Execute("INSERT OR REPLACE INTO mapi_ids(kind, id, counter) VALUES(?,?,?)", kind, id, counter);
    });

    public long? OutlookId(int kind, long id) =>
        _db.Query("SELECT counter FROM mapi_ids WHERE kind=? AND id=?", r => (long?)r.Long(0), kind, id).FirstOrDefault();

    public (int Kind, long Id)? ByOutlookId(long counter) =>
        _db.Query("SELECT kind, id FROM mapi_ids WHERE counter=?", r => ((int, long)?)(r.Int(0), r.Long(1)), counter).FirstOrDefault();

    /// <summary>A message's time, set when Outlook uploads one it received elsewhere.</summary>
    public void SetReceived(long userId, long id, DateTime utc) =>
        _db.Execute("UPDATE messages SET received=? WHERE user_id=? AND id=?", utc.Ticks, userId, id);

    /// <summary>
    /// The number a mailbox's Outlook uses for a named property, made on first use. Null once the mailbox has
    /// used all the numbers there are.
    /// </summary>
    public int? NamedPropertyId(long userId, string name)
    {
        _db.Execute("INSERT OR IGNORE INTO mapi_names(user_id, name) SELECT ?, ? WHERE (SELECT COUNT(*) FROM mapi_names WHERE user_id=?) < 4000",
            userId, name, userId);
        // Numbered per mailbox from 0x8001 up.
        return _db.Query("SELECT COUNT(*) FROM mapi_names WHERE user_id=? AND id<=(SELECT id FROM mapi_names WHERE user_id=? AND name=?)",
            r => r.Int(0), userId, userId, name).FirstOrDefault() is > 0 and var n ? 0x8000 + n : null;
    }

    /// <summary>True if a number has already been given to this name.</summary>
    public bool HasNamedProperty(long userId, string name) =>
        _db.Query("SELECT 1 FROM mapi_names WHERE user_id=? AND name=?", r => r.Int(0), userId, name).Count > 0;

    /// <summary>The name behind a number given by <see cref="NamedPropertyId"/>.</summary>
    public string? NamedProperty(long userId, int id) => id <= 0x8000 ? null : _db.Query(
        "SELECT name FROM mapi_names WHERE user_id=? ORDER BY id LIMIT 1 OFFSET ?", r => r.Text(0), userId, id - 0x8001).FirstOrDefault();

    /// <summary>Replaces the content of a message, keeping its id, as when a draft is saved again.</summary>
    public bool ReplaceMessage(long userId, long id, byte[] raw)
    {
        using var mime = MimeMessage.Load(new MemoryStream(raw));
        var to = string.Join(", ", new[] { mime.To.ToString(), mime.Cc.ToString() }.Where(s => s.Length > 0));
        var body = mime.TextBody ?? mime.HtmlBody ?? "";
        if (body.Length > 100_000) body = body[..100_000];
        KeepIfHeld(userId, id);
        if (_db.Execute("UPDATE messages SET subject=?, sender=?, recipients=?, body_text=?, size=?, raw=? WHERE user_id=? AND id=?",
                mime.Subject ?? "", mime.From.ToString(), to, body, raw.Length, raw, userId, id) == 0)
            return false;
        Notify(userId);
        return true;
    }
}
