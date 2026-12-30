namespace RJLP.MailServer.Storage;

/// <summary>A personal list of addresses, such as "Family".</summary>
public sealed record ContactGroup(long Id, string Name, string[] Members);

/// <summary>Personal contact groups, recovery addresses and password reset links.</summary>
public sealed partial class MailStore
{
    private void CreateAccountSchema()
    {
        // Devices already connected stay allowed.
        Column("devices", "approved", "INTEGER NOT NULL DEFAULT 1");
        _db.Script("CREATE TABLE IF NOT EXISTS contact_groups(id INTEGER PRIMARY KEY AUTOINCREMENT, " +
                   "user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, name TEXT NOT NULL, members TEXT NOT NULL)");
        _db.Script("CREATE TABLE IF NOT EXISTS resets(hash TEXT PRIMARY KEY, " +
                   "user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, expires INTEGER NOT NULL)");
        Column("users", "recovery", "TEXT NOT NULL DEFAULT ''");
        // Empty for NULL means not looked at yet: mail from before this is read in the background.
        Column("messages", "attach_text", "TEXT");
    }

    /// <summary>Indexes the attachments of up to this many older messages. Returns how many it did.</summary>
    public int IndexAttachments(int most)
    {
        var waiting = _db.Query("SELECT id FROM messages WHERE attach_text IS NULL AND length(raw)>0 ORDER BY id DESC LIMIT ?", r => r.Long(0), most);
        foreach (var id in waiting)
        {
            if (_db.Query("SELECT raw FROM messages WHERE id=?", r => r.Blob(0), id).FirstOrDefault() is not { } raw) continue;
            var text = "";
            try
            {
                using var mime = MimeKit.MimeMessage.Load(new MemoryStream(raw));
                text = Mail.AttachmentText.Of(mime);
            }
            catch (FormatException) { }
            _db.Execute("UPDATE messages SET attach_text=? WHERE id=?", text, id);
        }
        return waiting.Count;
    }

    /// <summary>Allows a device that was waiting.</summary>
    public bool ApproveDevice(long userId, string deviceId) =>
        _db.Execute("UPDATE devices SET approved=1 WHERE user_id=? AND device_id=?", userId, deviceId) > 0;

    /// <summary>A mailbox's contact groups.</summary>
    public List<ContactGroup> ContactGroups(long userId) => _db.Query(
        "SELECT id, name, members FROM contact_groups WHERE user_id=? ORDER BY name COLLATE NOCASE",
        r => new ContactGroup(r.Long(0), r.Text(1), r.Text(2).Split('\n', StringSplitOptions.RemoveEmptyEntries)), userId);

    /// <summary>Makes a group (id 0) or changes one. False if there is no such group.</summary>
    public bool SaveContactGroup(long userId, long id, string name, IEnumerable<string> members)
    {
        var text = string.Join('\n', members);
        if (id == 0) _db.Insert("INSERT INTO contact_groups(user_id, name, members) VALUES(?,?,?)", userId, name, text);
        else if (_db.Execute("UPDATE contact_groups SET name=?, members=? WHERE user_id=? AND id=?", name, text, userId, id) == 0) return false;
        return true;
    }

    /// <summary>Removes a group.</summary>
    public void DeleteContactGroup(long userId, long id) => _db.Execute("DELETE FROM contact_groups WHERE user_id=? AND id=?", userId, id);

    /// <summary>Where a password reset link is sent; empty if the owner gave none.</summary>
    public string RecoveryAddress(long userId) => _db.Query("SELECT recovery FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() ?? "";

    /// <summary>Sets it. Any link already sent stops working.</summary>
    public void SetRecoveryAddress(long userId, string address)
    {
        _db.Execute("UPDATE users SET recovery=? WHERE id=?", address, userId);
        _db.Execute("DELETE FROM resets WHERE user_id=?", userId);
    }

    /// <summary>Records a reset link by the hash of its secret. A mailbox has one at a time.</summary>
    public void AddReset(long userId, string hash, DateTime expires)
    {
        _db.Execute("DELETE FROM resets WHERE user_id=? OR expires<?", userId, DateTime.UtcNow.Ticks);
        _db.Execute("INSERT INTO resets(hash, user_id, expires) VALUES(?,?,?)", hash, userId, expires.Ticks);
    }

    /// <summary>Whose unexpired link this is.</summary>
    public long? ResetOwner(string hash)
    {
        var found = _db.Query("SELECT user_id FROM resets WHERE hash=? AND expires>?", r => r.Long(0), hash, DateTime.UtcNow.Ticks);
        return found.Count > 0 ? found[0] : null;
    }

    /// <summary>Uses a link up. False if it was used already.</summary>
    public bool UseReset(string hash) => _db.Execute("DELETE FROM resets WHERE hash=?", hash) > 0;
}
