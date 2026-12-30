namespace RJLP.MailServer.Storage;

/// <summary>A signature or a saved reply. Kind is "signature" or "template".</summary>
public sealed record Snippet(long Id, string Kind, string Name, string Subject, string Html);

/// <summary>Which signature new messages and replies start with; 0 is none.</summary>
public sealed record SignatureChoice(long New, long Reply);

/// <summary>
/// A message waiting to be sent. It is kept in the Outbox of the person who wrote it (ActorId); FromId is the
/// mailbox it is sent as, which differs when writing as a shared mailbox.
/// </summary>
public sealed record ScheduledSend(long Id, long ActorId, long FromId, long MessageId, long SendTicks);

/// <summary>Signatures, templates and messages waiting to be sent.</summary>
public sealed partial class MailStore
{
    private const string SnippetCols = "id, kind, name, subject, html";
    private const string ScheduledCols = "id, actor_id, from_id, message_id, send_at";

    private void CreateComposeSchema()
    {
        _db.Script("""
            CREATE TABLE IF NOT EXISTS snippets(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              kind TEXT NOT NULL, name TEXT NOT NULL, subject TEXT NOT NULL, html TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS scheduled(id INTEGER PRIMARY KEY AUTOINCREMENT,
              actor_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              from_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              message_id INTEGER NOT NULL, send_at INTEGER NOT NULL);
            """);
        Column("users", "signature_new", "INTEGER NOT NULL DEFAULT 0");
        Column("users", "signature_reply", "INTEGER NOT NULL DEFAULT 0");
        // Older databases held one signature per mailbox; it becomes the first of the list.
        if (_db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name='signatures'", r => r.Text(0)).Count == 0) return;
        _db.Transaction(() =>
        {
            foreach (var (user, html, onReplies) in _db.Query("SELECT user_id, html, on_replies FROM signatures WHERE html<>''",
                         r => (r.Long(0), r.Text(1), r.Int(2) != 0)))
            {
                var id = SaveSnippet(user, 0, "signature", "Signature", "", html);
                SetSignatureChoice(user, new SignatureChoice(id, onReplies ? id : 0));
            }
            _db.Script("DROP TABLE signatures");
        });
    }

    private static Snippet MapSnippet(SqliteDb.SqliteRow r) => new(r.Long(0), r.Text(1), r.Text(2), r.Text(3), r.Text(4));

    /// <summary>A mailbox's signatures and templates, by name.</summary>
    public List<Snippet> Snippets(long userId) =>
        _db.Query($"SELECT {SnippetCols} FROM snippets WHERE user_id=? ORDER BY kind, name, id", MapSnippet, userId);

    /// <summary>Adds (id 0) or changes a signature or template. Returns its id, or 0 if there is no such one.</summary>
    public long SaveSnippet(long userId, long id, string kind, string name, string subject, string html)
    {
        if (id == 0)
            return _db.Insert("INSERT INTO snippets(user_id, kind, name, subject, html) VALUES(?,?,?,?,?)", userId, kind, name, subject, html);
        return _db.Execute("UPDATE snippets SET name=?, subject=?, html=? WHERE user_id=? AND id=? AND kind=?",
            name, subject, html, userId, id, kind) > 0 ? id : 0;
    }

    /// <summary>Removes a signature or template, and any choice of it.</summary>
    public void DeleteSnippet(long userId, long id) => _db.Transaction(() =>
    {
        _db.Execute("DELETE FROM snippets WHERE user_id=? AND id=?", userId, id);
        _db.Execute("UPDATE users SET signature_new=0 WHERE id=? AND signature_new=?", userId, id);
        _db.Execute("UPDATE users SET signature_reply=0 WHERE id=? AND signature_reply=?", userId, id);
    });

    /// <summary>The signatures new messages and replies start with.</summary>
    public SignatureChoice SignatureChoice(long userId) =>
        _db.Query("SELECT signature_new, signature_reply FROM users WHERE id=?", r => new SignatureChoice(r.Long(0), r.Long(1)), userId)
            .FirstOrDefault() ?? new SignatureChoice(0, 0);

    /// <summary>Chooses the signatures new messages and replies start with.</summary>
    public void SetSignatureChoice(long userId, SignatureChoice choice) =>
        _db.Execute("UPDATE users SET signature_new=?, signature_reply=? WHERE id=?", choice.New, choice.Reply, userId);

    private static ScheduledSend MapScheduled(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Long(2), r.Long(3), r.Long(4));

    /// <summary>Records that a message in an Outbox is to be sent at a time.</summary>
    public long Schedule(long actorId, long fromId, long messageId, DateTime sendAt) =>
        _db.Insert("INSERT INTO scheduled(actor_id, from_id, message_id, send_at) VALUES(?,?,?,?)", actorId, fromId, messageId, sendAt.Ticks);

    /// <summary>What one person has waiting, soonest first.</summary>
    public List<ScheduledSend> Scheduled(long actorId) =>
        _db.Query($"SELECT {ScheduledCols} FROM scheduled WHERE actor_id=? ORDER BY send_at, id", MapScheduled, actorId);

    /// <summary>Messages whose time has come.</summary>
    public List<ScheduledSend> DueScheduled(int limit) =>
        _db.Query($"SELECT {ScheduledCols} FROM scheduled WHERE send_at<=? ORDER BY send_at, id LIMIT ?", MapScheduled, DateTime.UtcNow.Ticks, limit);

    /// <summary>Takes a waiting message off the list. Only one caller succeeds, so it is sent or cancelled, never both.</summary>
    public bool Unschedule(long id) => _db.Execute("DELETE FROM scheduled WHERE id=?", id) > 0;
}
