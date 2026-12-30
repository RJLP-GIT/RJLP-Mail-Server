namespace RJLP.MailServer.Storage;

/// <summary>Who has tried to deliver before, for greylisting.</summary>
public sealed partial class MailStore
{
    private void CreateGreylistSchema() => _db.Script(
        "CREATE TABLE IF NOT EXISTS greylist(key TEXT PRIMARY KEY, first INTEGER NOT NULL, seen INTEGER NOT NULL)");

    /// <summary>When this combination was first tried; records it as tried now. Old ones are forgotten.</summary>
    public DateTime Greylisted(string key, DateTime now)
    {
        return _db.Transaction(() =>
        {
            // One that never came back is forgotten in a day; one that did, after 36 days of silence.
            _db.Execute("DELETE FROM greylist WHERE seen<? OR (seen<? AND seen-first<?)",
                now.AddDays(-36).Ticks, now.AddDays(-1).Ticks, TimeSpan.FromMinutes(4).Ticks);
            _db.Execute("INSERT INTO greylist(key, first, seen) VALUES(?,?,?) ON CONFLICT(key) DO UPDATE SET seen=excluded.seen",
                key, now.Ticks, now.Ticks);
            return new DateTime(_db.Query("SELECT first FROM greylist WHERE key=?", r => r.Long(0), key)[0], DateTimeKind.Utc);
        });
    }
}
