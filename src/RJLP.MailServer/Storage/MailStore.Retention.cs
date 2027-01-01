namespace RJLP.MailServer.Storage;

/// <summary>A deleted message still held, for exporting.</summary>
public sealed record HeldMessage(long Id, string Folder, string Title, byte[] Raw);

/// <summary>Retention periods, legal hold and shared mailboxes.</summary>
public sealed partial class MailStore
{
    private void CreateRetentionSchema()
    {
        Column("users", "hold", "INTEGER NOT NULL DEFAULT 0");
        // -1 follows the server's setting, 0 keeps mail for ever.
        Column("users", "retention_days", "INTEGER NOT NULL DEFAULT -1");
        Column("users", "shared", "INTEGER NOT NULL DEFAULT 0");
    }

    /// <summary>True while nothing of this mailbox may be removed for good.</summary>
    public bool IsHeld(long userId) => _db.Query("SELECT hold FROM users WHERE id=?", r => r.Int(0), userId).FirstOrDefault() != 0;

    /// <summary>Places or lifts a legal hold.</summary>
    public void SetHold(long userId, bool hold) => _db.Execute("UPDATE users SET hold=? WHERE id=?", hold, userId);

    /// <summary>A mailbox's own retention period in days: -1 follows the server, 0 keeps mail for ever.</summary>
    public int RetentionDays(long userId) =>
        _db.Query("SELECT retention_days FROM users WHERE id=?", r => r.Int(0), userId).FirstOrDefault(-1);

    /// <summary>Stores a mailbox's retention period.</summary>
    public void SetRetentionDays(long userId, int days) =>
        _db.Execute("UPDATE users SET retention_days=? WHERE id=?", Math.Clamp(days, -1, 36500), userId);

    /// <summary>Deletes the mail of a folder that arrived before a time. Returns how many messages went.</summary>
    public int DeleteReceivedBefore(long userId, long folderId, DateTime before)
    {
        var old = _db.Query("SELECT id FROM messages WHERE user_id=? AND folder_id=? AND received<?", r => r.Long(0), userId, folderId, before.Ticks);
        foreach (var id in old) DeleteMessage(userId, id);
        return old.Count;
    }

    /// <summary>The deleted mail a held mailbox still has.</summary>
    public List<HeldMessage> HeldMail(long userId) => !IsHeld(userId) ? [] : _db.Query(
        "SELECT id, folder, title, data FROM deleted WHERE user_id=? AND kind='mail' ORDER BY deleted",
        r => new HeldMessage(r.Long(0), r.Text(1), r.Text(2), r.Blob(3)), userId);

    /// <summary>Whether this is a mailbox nobody signs into, used by its members.</summary>
    public bool IsSharedMailbox(long userId) => _db.Query("SELECT shared FROM users WHERE id=?", r => r.Int(0), userId).FirstOrDefault() != 0;

    /// <summary>
    /// Makes a mailbox nobody signs into and gives its members access to it, all at once: they get its mail,
    /// calendar and contacts at the level chosen.
    /// </summary>
    public User CreateSharedMailbox(string email, string displayName, string passwordHash, IEnumerable<long> members, Access level, bool sendAs) =>
        _db.Transaction(() =>
        {
            var user = CreateUser(email, displayName, passwordHash);
            SetAccess(user.Id, (Protocol)63, directory: false);
            _db.Execute("UPDATE users SET shared=1 WHERE id=?", user.Id);
            foreach (var member in members.Distinct()) SaveShare(user.Id, member, null, level, level, level, sendAs, tasks: level, notes: level);
            return GetUser(user.Id)!;
        });
}
