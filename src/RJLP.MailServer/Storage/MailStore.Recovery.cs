namespace RJLP.MailServer.Storage;

/// <summary>Something permanently deleted that can still be brought back.</summary>
public sealed record DeletedEntry(long Id, string Kind, int FolderType, string Folder, string Title, long DeletedTicks, int Size);

/// <summary>Recovery of deleted items, mail rules and quota warnings.</summary>
public sealed partial class MailStore
{
    /// <summary>How long deleted things are kept. 0 switches recovery off.</summary>
    public int RecoveryDays { get; set; } = 14;

    private void CreateRecoverySchema()
    {
        Column("users", "rules", "TEXT NOT NULL DEFAULT ''");
        Column("users", "quota_warned", "INTEGER NOT NULL DEFAULT 0");
        _db.Script("""
            CREATE TABLE IF NOT EXISTS deleted(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              kind TEXT NOT NULL, folder_type INTEGER NOT NULL, folder TEXT NOT NULL, title TEXT NOT NULL,
              deleted INTEGER NOT NULL, data BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS deleted_user ON deleted(user_id, deleted);
            """);
    }

    // Drafts are saved and discarded constantly by mail programs; keeping each version would only be noise.
    private void Keep(long userId, long messageId)
    {
        if (RecoveryDays <= 0 && !IsHeld(userId)) return;
        _db.Execute("INSERT INTO deleted(user_id, kind, folder_type, folder, title, deleted, data) " +
                    "SELECT m.user_id, 'mail', f.type, f.name, m.subject, ?, m.raw FROM messages m JOIN folders f ON f.id=m.folder_id " +
                    "WHERE m.user_id=? AND m.id=? AND f.type NOT IN (3,6) AND (m.iflags & 4)=0",
            DateTime.UtcNow.Ticks, userId, messageId);
    }

    private void KeepIfHeld(long userId, long messageId)
    {
        if (IsHeld(userId)) Keep(userId, messageId);
    }

    private void KeepItem(long userId, long itemId)
    {
        if (RecoveryDays <= 0 && !IsHeld(userId) || GetItem(userId, itemId) is not { } item || GetFolder(userId, item.FolderId) is not { } folder) return;
        var fields = Eas.PimData.Parse(item.Data);
        var title = fields.FirstOrDefault(f => f.Name is "Calendar:Subject" or "Tasks:Subject" or "Notes:Subject" or "Contacts:FileAs")?.Value;
        _db.Execute("INSERT INTO deleted(user_id, kind, folder_type, folder, title, deleted, data) VALUES(?,'item',?,?,?,?,?)",
            userId, folder.Type, folder.Name, title ?? "", DateTime.UtcNow.Ticks, item.Data);
    }

    private void Purge(long userId) => _db.Execute(
        "DELETE FROM deleted WHERE user_id=? AND deleted<? AND NOT EXISTS(SELECT 1 FROM users u WHERE u.id=deleted.user_id AND u.hold<>0)",
        userId, DateTime.UtcNow.AddDays(-Math.Max(0, RecoveryDays)).Ticks);

    /// <summary>What can be recovered, newest first.</summary>
    public List<DeletedEntry> Deleted(long userId)
    {
        Purge(userId);
        return _db.Query("SELECT id, kind, folder_type, folder, title, deleted, length(data) FROM deleted WHERE user_id=? ORDER BY deleted DESC LIMIT 500",
            r => new DeletedEntry(r.Long(0), r.Text(1), r.Int(2), r.Text(3), r.Text(4), r.Long(5), r.Int(6)), userId);
    }

    /// <summary>Puts something back in the folder it came from, or the standard folder of its kind.</summary>
    public bool Restore(long userId, long id)
    {
        Purge(userId);
        var found = _db.Query("SELECT kind, folder_type, folder, data FROM deleted WHERE user_id=? AND id=?",
            r => ((string, int, string, byte[])?)(r.Text(0), r.Int(1), r.Text(2), r.Blob(3)), userId, id).FirstOrDefault();
        if (found is not { } entry) return false;
        var (kind, type, name, data) = entry;
        var target = Folders(userId).FirstOrDefault(f => f.Name == name && FolderType.KindOf(f.Type) == FolderType.KindOf(type) &&
                                                         f.Type != FolderType.Deleted);
        var fallback = FolderType.KindOf(type) switch
        {
            FolderKind.Calendar => FolderType.Calendar, FolderKind.Contacts => FolderType.Contacts,
            FolderKind.Tasks => FolderType.Tasks, FolderKind.Notes => FolderType.Notes, _ => FolderType.Inbox
        };
        var folder = target ?? FolderOfType(userId, fallback);
        if (kind == "mail") AddMessage(userId, folder.Id, data, read: true);
        else AddItem(userId, folder.Id, data);
        _db.Execute("DELETE FROM deleted WHERE user_id=? AND id=?", userId, id);
        return true;
    }

    /// <summary>Removes one entry for good, or all of them.</summary>
    public void Forget(long userId, long? id)
    {
        if (IsHeld(userId)) throw new ArgumentException("This mailbox is on legal hold, so deleted things cannot be removed.");
        _db.Execute("DELETE FROM deleted WHERE user_id=?1 AND (?2=0 OR id=?2)", userId, id ?? 0L);
    }

    /// <summary>The stored rules (JSON), or empty.</summary>
    public string Rules(long userId) => _db.Query("SELECT rules FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() ?? "";
    /// <summary>Stores rules.</summary>
    public void SetRules(long userId, string json) => _db.Execute("UPDATE users SET rules=? WHERE id=?", json, userId);

    /// <summary>True once a week for a mailbox, so the warning about space is not repeated with every message.</summary>
    public bool MarkQuotaWarned(long userId) => _db.Execute("UPDATE users SET quota_warned=? WHERE id=? AND quota_warned<?",
        DateTime.UtcNow.Ticks, userId, DateTime.UtcNow.AddDays(-7).Ticks) > 0;
}
