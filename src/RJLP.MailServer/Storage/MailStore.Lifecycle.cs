namespace RJLP.MailServer.Storage;

/// <summary>A file offered for download by link instead of being attached.</summary>
public sealed record FileLink(long Id, long UserId, string TokenHash, string Name, long Size, long CreatedTicks, long ExpiresTicks, int Downloads);

/// <summary>Automatic emptying of Deleted Items and Junk, rooms and equipment, and files sent as links.</summary>
public sealed partial class MailStore
{
    private void CreateLifecycleSchema()
    {
        Column("users", "resource", "TEXT NOT NULL DEFAULT ''");
        // -1 follows the server's setting, 0 keeps everything.
        Column("users", "trash_days", "INTEGER NOT NULL DEFAULT -1");
        Column("users", "junk_days", "INTEGER NOT NULL DEFAULT -1");
        const string now = "(CAST(strftime('%s','now') AS INTEGER)*10000000+621355968000000000)";
        foreach (var table in new[] { "messages", "items" })
        {
            // When something arrived in the folder it is in. What was there before this was recorded counts from now,
            // so that upgrading never empties a folder at once.
            Column(table, "filed", "INTEGER NOT NULL DEFAULT 0", $"UPDATE {table} SET filed={now}");
            _db.Script($"""
                CREATE TRIGGER IF NOT EXISTS {table}_filed AFTER INSERT ON {table}
                BEGIN UPDATE {table} SET filed={now} WHERE id=NEW.id; END;
                CREATE TRIGGER IF NOT EXISTS {table}_refiled AFTER UPDATE OF folder_id ON {table} WHEN NEW.folder_id<>OLD.folder_id
                BEGIN UPDATE {table} SET filed={now} WHERE id=NEW.id; END;
                """);
        }
        _db.Script("""
            CREATE TABLE IF NOT EXISTS links(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              token_hash TEXT NOT NULL UNIQUE, name TEXT NOT NULL, size INTEGER NOT NULL,
              created INTEGER NOT NULL, expires INTEGER NOT NULL, downloads INTEGER NOT NULL DEFAULT 0);
            """);
    }

    // ---- rooms and equipment ----

    /// <summary>Makes a mailbox a room or a piece of equipment that books itself, or an ordinary mailbox again ("").</summary>
    public void SetResource(long userId, string resource)
    {
        if (resource is not ("" or "room" or "equipment")) throw new ArgumentException("A mailbox is a person, a room or equipment.");
        _db.Execute("UPDATE users SET resource=? WHERE id=?", resource, userId);
    }

    // ---- automatic emptying ----

    /// <summary>A mailbox's own choice of days for Deleted Items and Junk: -1 follows the server, 0 keeps everything.</summary>
    public (int Deleted, int Junk) CleanupDays(long userId) =>
        _db.Query("SELECT trash_days, junk_days FROM users WHERE id=?", r => (r.Int(0), r.Int(1)), userId).FirstOrDefault((-1, -1));

    /// <summary>Stores a mailbox's choice.</summary>
    public void SetCleanupDays(long userId, int deleted, int junk) => _db.Execute("UPDATE users SET trash_days=?, junk_days=? WHERE id=?",
        Math.Clamp(deleted, -1, 3650), Math.Clamp(junk, -1, 3650), userId);

    /// <summary>
    /// Deletes what has been in a folder since before a time. It can be recovered for as long as anything else
    /// that is deleted. Returns how many things went.
    /// </summary>
    public int EmptyOlder(long userId, long folderId, DateTime before)
    {
        var messages = _db.Query("SELECT id FROM messages WHERE user_id=? AND folder_id=? AND filed<?", r => r.Long(0), userId, folderId, before.Ticks);
        foreach (var id in messages) DeleteMessage(userId, id);
        var items = _db.Query("SELECT id FROM items WHERE user_id=? AND folder_id=? AND filed<?", r => r.Long(0), userId, folderId, before.Ticks);
        foreach (var id in items) DeleteItem(userId, id);
        return messages.Count + items.Count;
    }

    // ---- files sent as links ----

    private const string LinkCols = "id, user_id, token_hash, name, size, created, expires, downloads";
    private static FileLink MapLink(SqliteDb.SqliteRow r) =>
        new(r.Long(0), r.Long(1), r.Text(2), r.Text(3), r.Long(4), r.Long(5), r.Long(6), r.Int(7));

    /// <summary>Records a stored file.</summary>
    public void AddLink(long userId, string tokenHash, string name, long size, DateTime expires) => _db.Execute(
        "INSERT INTO links(user_id, token_hash, name, size, created, expires) VALUES(?,?,?,?,?,?)",
        userId, tokenHash, name, size, DateTime.UtcNow.Ticks, expires.Ticks);

    /// <summary>A mailbox's links that still work.</summary>
    public List<FileLink> Links(long userId) => _db.Query(
        $"SELECT {LinkCols} FROM links WHERE user_id=? AND expires>? ORDER BY created DESC", MapLink, userId, DateTime.UtcNow.Ticks);

    /// <summary>The link with this token hash, if it still works.</summary>
    public FileLink? FindLink(string tokenHash) => _db.Query(
        $"SELECT {LinkCols} FROM links WHERE token_hash=? AND expires>?", MapLink, tokenHash, DateTime.UtcNow.Ticks).FirstOrDefault();

    /// <summary>Counts a download.</summary>
    public void CountDownload(long id) => _db.Execute("UPDATE links SET downloads=downloads+1 WHERE id=?", id);

    /// <summary>Stops a link of a mailbox from working.</summary>
    public bool DeleteLink(long userId, long id) => _db.Execute("DELETE FROM links WHERE user_id=? AND id=?", userId, id) > 0;

    /// <summary>Forgets expired links and returns the token hashes of all that remain.</summary>
    public HashSet<string> PruneLinks()
    {
        _db.Execute("DELETE FROM links WHERE expires<=?", DateTime.UtcNow.Ticks);
        return _db.Query("SELECT token_hash FROM links", r => r.Text(0)).ToHashSet();
    }
}
