namespace RJLP.MailServer.Storage;

/// <summary>
/// Something to do with a message at a later time: bring a snoozed one back ("snooze"), or remind its owner of it
/// ("follow"). <paramref name="Folder"/> is where a snoozed message came from.
/// </summary>
public sealed record Later(long Id, long UserId, long MessageId, string Kind, long Due, long Folder, long Created);

public sealed partial class MailStore
{
    private void CreateLaterSchema() => _db.Script("""
        CREATE TABLE IF NOT EXISTS later(id INTEGER PRIMARY KEY AUTOINCREMENT,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, message_id INTEGER NOT NULL, kind TEXT NOT NULL,
          due INTEGER NOT NULL, folder INTEGER NOT NULL, created INTEGER NOT NULL, UNIQUE(user_id, message_id, kind));
        """);

    private const string LaterCols = "id, user_id, message_id, kind, due, folder, created";
    private static Later MapLater(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Long(2), r.Text(3), r.Long(4), r.Long(5), r.Long(6));

    /// <summary>Sets or changes a time for a message.</summary>
    public void SetLater(long userId, long messageId, string kind, DateTime due, long folder) => _db.Execute(
        "INSERT INTO later(user_id, message_id, kind, due, folder, created) VALUES(?,?,?,?,?,?) " +
        "ON CONFLICT(user_id, message_id, kind) DO UPDATE SET due=excluded.due", userId, messageId, kind, due.Ticks, folder, DateTime.UtcNow.Ticks);

    /// <summary>What a mailbox has waiting.</summary>
    public List<Later> LaterFor(long userId) => _db.Query($"SELECT {LaterCols} FROM later WHERE user_id=? ORDER BY due", MapLater, userId);

    /// <summary>What has come due.</summary>
    public List<Later> DueLater(DateTime now) => _db.Query($"SELECT {LaterCols} FROM later WHERE due<=? ORDER BY due LIMIT 100", MapLater, now.Ticks);

    /// <summary>Removes one; false if it was already gone.</summary>
    public bool DeleteLater(long userId, long id) => _db.Execute("DELETE FROM later WHERE user_id=? AND id=?", userId, id) > 0;
}
