namespace RJLP.MailServer.Storage;

/// <summary>A browser that asked to be told of new mail and reminders, also when webmail is closed.</summary>
public sealed record PushSubscriber(long Id, long UserId, string Endpoint, string P256dh, string Auth, string Stamp, int OffsetMinutes, long Used);

/// <summary>Push subscriptions, and what each has already been told.</summary>
public sealed partial class MailStore
{
    private const string PushColumns = "SELECT id, user_id, endpoint, p256dh, auth, stamp, offset_minutes, used FROM push_subs";

    private void CreatePushSchema() => _db.Script("""
        CREATE TABLE IF NOT EXISTS push_subs(id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, endpoint TEXT NOT NULL UNIQUE,
          p256dh TEXT NOT NULL, auth TEXT NOT NULL, stamp TEXT NOT NULL, offset_minutes INTEGER NOT NULL, used INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS push_sent(sub_id INTEGER NOT NULL REFERENCES push_subs(id) ON DELETE CASCADE,
          key TEXT NOT NULL, time INTEGER NOT NULL, PRIMARY KEY(sub_id, key));
        """);

    /// <summary>Adds a browser, or renews it. A browser belongs to whoever signed in on it last; a mailbox keeps ten.</summary>
    public void SavePush(long userId, string endpoint, string p256dh, string auth, string stamp, int offsetMinutes)
    {
        var now = DateTime.UtcNow.Ticks;
        _db.Execute("DELETE FROM push_subs WHERE endpoint=? AND user_id<>?", endpoint, userId);
        _db.Execute("""
            INSERT INTO push_subs(user_id, endpoint, p256dh, auth, stamp, offset_minutes, used) VALUES(?,?,?,?,?,?,?)
            ON CONFLICT(endpoint) DO UPDATE SET p256dh=excluded.p256dh, auth=excluded.auth, stamp=excluded.stamp,
              offset_minutes=excluded.offset_minutes, used=excluded.used
            """, userId, endpoint, p256dh, auth, stamp, offsetMinutes, now);
        _db.Execute("DELETE FROM push_subs WHERE user_id=? AND id NOT IN (SELECT id FROM push_subs WHERE user_id=? ORDER BY used DESC LIMIT 10)",
            userId, userId);
    }

    /// <summary>The browsers of one mailbox, or with no mailbox given, of all.</summary>
    public List<PushSubscriber> PushSubscribers(long? userId = null)
    {
        static PushSubscriber Read(SqliteDb.SqliteRow r) =>
            new(r.Long(0), r.Long(1), r.Text(2), r.Text(3), r.Text(4), r.Text(5), r.Int(6), r.Long(7));
        return userId is { } id ? _db.Query(PushColumns + " WHERE user_id=?", Read, id) : _db.Query(PushColumns, Read);
    }

    /// <summary>Forgets one browser of a mailbox, or all of them.</summary>
    public void DeletePush(long userId, string? endpoint = null)
    {
        if (endpoint is null) _db.Execute("DELETE FROM push_subs WHERE user_id=?", userId);
        else _db.Execute("DELETE FROM push_subs WHERE user_id=? AND endpoint=?", userId, endpoint);
    }

    /// <summary>Notes that a browser was told something; false if it had been already.</summary>
    public bool MarkPushed(long subscriberId, string key)
    {
        if (_db.Query("SELECT 1 FROM push_sent WHERE sub_id=? AND key=?", r => r.Int(0), subscriberId, key).Count > 0) return false;
        _db.Execute("DELETE FROM push_sent WHERE time<?", DateTime.UtcNow.AddDays(-7).Ticks);
        _db.Execute("INSERT OR IGNORE INTO push_sent(sub_id, key, time) VALUES(?,?,?)", subscriberId, key, DateTime.UtcNow.Ticks);
        return true;
    }
}
