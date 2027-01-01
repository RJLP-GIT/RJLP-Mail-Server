namespace RJLP.MailServer.Storage;

/// <summary>A mailbox owner's webmail two-factor state. Tries counts sign-ins spent without finishing setup.</summary>
public sealed record WebmailSecurity(string Secret, long LastStep, List<string> RecoveryHashes, int Tries);

/// <summary>A message as IMAP sees it.</summary>
public sealed record ImapMessage(long Id, long Uid, bool Read, bool Flagged, int Flags, long ReceivedTicks, int Size, long ModSeq = 1)
{
    /// <summary>Bit of <see cref="Flags"/> for \Deleted.</summary>
    public const int Deleted = 1;
    /// <summary>Bit of <see cref="Flags"/> for \Answered.</summary>
    public const int Answered = 2;
    /// <summary>Bit of <see cref="Flags"/> for \Draft.</summary>
    public const int Draft = 4;
}

/// <summary>Webmail sign-in, out-of-office, certificates and IMAP numbering.</summary>
public sealed partial class MailStore
{
    private void CreateFeatureSchema()
    {
        CreateComposeSchema();
        CreateGuardSchema();
        CreatePushSchema();
        CreateMapiSchema();
        Column("users", "web_secret", "TEXT NOT NULL DEFAULT ''");
        Column("users", "web_step", "INTEGER NOT NULL DEFAULT 0");
        Column("users", "web_recovery", "TEXT NOT NULL DEFAULT ''");
        Column("users", "web_tries", "INTEGER NOT NULL DEFAULT 0");
        Column("users", "oof", "TEXT NOT NULL DEFAULT ''");
        Column("users", "certificate", "TEXT NOT NULL DEFAULT ''");
        Column("messages", "iflags", "INTEGER NOT NULL DEFAULT 0");
        Column("messages", "revised", "INTEGER NOT NULL DEFAULT 0");
        // IMAP numbers must rise within each folder, including for messages moved there, so triggers assign them.
        Column("folders", "uidnext", "INTEGER NOT NULL DEFAULT 1");
        Column("messages", "uid", "INTEGER NOT NULL DEFAULT 0", """
            UPDATE messages SET uid=id;
            UPDATE folders SET uidnext=COALESCE((SELECT MAX(uid)+1 FROM messages WHERE folder_id=folders.id), 1);
            """);
        _db.Script("""
            CREATE TRIGGER IF NOT EXISTS messages_uid_new AFTER INSERT ON messages BEGIN
              UPDATE messages SET uid=(SELECT uidnext FROM folders WHERE id=NEW.folder_id) WHERE id=NEW.id;
              UPDATE folders SET uidnext=uidnext+1 WHERE id=NEW.folder_id;
            END;
            CREATE TRIGGER IF NOT EXISTS messages_uid_moved AFTER UPDATE OF folder_id ON messages WHEN NEW.folder_id<>OLD.folder_id BEGIN
              UPDATE messages SET uid=(SELECT uidnext FROM folders WHERE id=NEW.folder_id) WHERE id=NEW.id;
              UPDATE folders SET uidnext=uidnext+1 WHERE id=NEW.folder_id;
            END;
            CREATE TABLE IF NOT EXISTS imap_sequence(id INTEGER PRIMARY KEY, value INTEGER NOT NULL);
            INSERT OR IGNORE INTO imap_sequence VALUES(1, 1);
            CREATE TABLE IF NOT EXISTS oof_sent(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              address TEXT NOT NULL, sent INTEGER NOT NULL, PRIMARY KEY(user_id, address));
            """);
        CreateModSeqSchema();
    }

    // Every change to what IMAP shows of a message or folder takes the next number (CONDSTORE, RFC 7162), so that
    // a program can ask for only what changed since it last looked.
    private void CreateModSeqSchema()
    {
        Column("messages", "modseq", "INTEGER NOT NULL DEFAULT 1");
        Column("folders", "modseq", "INTEGER NOT NULL DEFAULT 1");
        const string next = "UPDATE imap_sequence SET value=value+1 WHERE id=1;";
        const string now = "(SELECT value FROM imap_sequence WHERE id=1)";
        _db.Script($"""
            CREATE TRIGGER IF NOT EXISTS messages_modseq_new AFTER INSERT ON messages BEGIN
              {next}
              UPDATE messages SET modseq={now} WHERE id=NEW.id;
              UPDATE folders SET modseq={now} WHERE id=NEW.folder_id;
            END;
            CREATE TRIGGER IF NOT EXISTS messages_modseq_changed AFTER UPDATE OF is_read, flagged, iflags, folder_id, uid ON messages
              WHEN OLD.is_read<>NEW.is_read OR OLD.flagged<>NEW.flagged OR OLD.iflags<>NEW.iflags OR
                   OLD.folder_id<>NEW.folder_id OR OLD.uid<>NEW.uid BEGIN
              {next}
              UPDATE messages SET modseq={now} WHERE id=NEW.id;
              UPDATE folders SET modseq={now} WHERE id IN (OLD.folder_id, NEW.folder_id);
            END;
            CREATE TRIGGER IF NOT EXISTS messages_modseq_gone AFTER DELETE ON messages BEGIN
              {next}
              UPDATE folders SET modseq={now} WHERE id=OLD.folder_id;
            END;
            """);
    }

    /// <summary>The connection, for copying the database to a standby server.</summary>
    internal SqliteDb Database => _db;

    /// <summary>The number of the latest change to a message, or 0 if it is gone.</summary>
    public long MessageModSeq(long userId, long id) =>
        _db.Query("SELECT modseq FROM messages WHERE user_id=? AND id=?", r => r.Long(0), userId, id).FirstOrDefault();

    /// <summary>The number of the latest change in a folder.</summary>
    public long HighestModSeq(long folderId) =>
        _db.Query("SELECT modseq FROM folders WHERE id=?", r => r.Long(0), folderId).FirstOrDefault() is > 0 and var value ? value : 1;

    /// <summary>Adds a column missing from an older database.</summary>
    private void Column(string table, string column, string definition, string? then = null)
    {
        if (_db.Query($"SELECT name FROM pragma_table_info('{table}')", r => r.Text(0)).Contains(column)) return;
        _db.Script($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        if (then is not null) _db.Script(then);
    }

    // ---- webmail two-factor ----

    /// <summary>Two-factor state of a mailbox owner.</summary>
    public WebmailSecurity Webmail(long userId) => _db.Query(
        "SELECT web_secret, web_step, web_recovery, web_tries FROM users WHERE id=?",
        r => new WebmailSecurity(r.Text(0), r.Long(1), r.Text(2).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(), r.Int(3)), userId)
        .FirstOrDefault() ?? new WebmailSecurity("", 0, [], 0);

    /// <summary>Turns two-factor on with a secret.</summary>
    public void SetWebmailTotp(long userId, string secret, long step, IEnumerable<string> recovery) => _db.Execute(
        "UPDATE users SET web_secret=?, web_step=?, web_recovery=?, web_tries=0 WHERE id=?", secret, step, string.Join(',', recovery), userId);

    /// <summary>Administrator reset: removes the authenticator and gives a fresh set of setup chances.</summary>
    public void ResetWebmailTotp(long userId)
    {
        DeletePasskeys(PasskeyOwner(userId));
        SetWebmailTotp(userId, "", 0, []);
    }

    /// <summary>Spends one setup chance. False if none are left.</summary>
    public bool UseSetupChance(long userId, int limit) =>
        _db.Execute("UPDATE users SET web_tries=web_tries+1 WHERE id=? AND web_tries<?", userId, limit) > 0;

    /// <summary>Marks a time step used; false if it or a later one was already.</summary>
    public bool UseWebmailStep(long userId, long step) =>
        _db.Execute("UPDATE users SET web_step=? WHERE id=? AND web_step<?", step, userId, step) > 0;

    /// <summary>Consumes a recovery code.</summary>
    public bool UseWebmailRecovery(long userId, string hash) => _db.Transaction(() =>
    {
        var state = Webmail(userId);
        if (!state.RecoveryHashes.Remove(hash)) return false;
        _db.Execute("UPDATE users SET web_recovery=? WHERE id=?", string.Join(',', state.RecoveryHashes), userId);
        return true;
    });

    // ---- out of office and certificates ----

    /// <summary>The stored out-of-office settings (JSON), or empty.</summary>
    public string OofSettings(long userId) =>
        _db.Query("SELECT oof FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() ?? "";

    /// <summary>Saves out-of-office settings and forgets who has been answered, so a new message reaches them.</summary>
    public void SetOofSettings(long userId, string json)
    {
        _db.Execute("UPDATE users SET oof=? WHERE id=?", json, userId);
        _db.Execute("DELETE FROM oof_sent WHERE user_id=?", userId);
    }

    /// <summary>Records an automatic reply; false if this address already had one within the interval.</summary>
    public bool MarkAnswered(long userId, string address, TimeSpan interval) => _db.Execute(
        "INSERT INTO oof_sent(user_id, address, sent) VALUES(?,?,?) " +
        "ON CONFLICT(user_id, address) DO UPDATE SET sent=excluded.sent WHERE oof_sent.sent<?",
        userId, Norm(address), DateTime.UtcNow.Ticks, (DateTime.UtcNow - interval).Ticks) > 0;

    /// <summary>A mailbox's public S/MIME certificate (DER), or null.</summary>
    public byte[]? Certificate(long userId) =>
        _db.Query("SELECT certificate FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() is { Length: > 0 } text
            ? Convert.FromBase64String(text) : null;

    /// <summary>Stores or removes (null) a public certificate.</summary>
    public void SetCertificate(long userId, byte[]? der) =>
        _db.Execute("UPDATE users SET certificate=? WHERE id=?", der is null ? "" : Convert.ToBase64String(der), userId);

    // ---- IMAP ----

    /// <summary>The messages of a folder in IMAP order.</summary>
    public List<ImapMessage> ImapMessages(long userId, long folderId) => _db.Query(
        "SELECT id, uid, is_read, flagged, iflags, received, size, modseq FROM messages WHERE user_id=? AND folder_id=? ORDER BY uid",
        r => new ImapMessage(r.Long(0), r.Long(1), r.Int(2) != 0, r.Int(3) != 0, r.Int(4), r.Long(5), r.Int(6), r.Long(7)), userId, folderId);

    /// <summary>The next IMAP number of a folder.</summary>
    public long UidNext(long folderId) =>
        _db.Query("SELECT uidnext FROM folders WHERE id=?", r => r.Long(0), folderId).FirstOrDefault();

    /// <summary>Sets all IMAP flags of a message at once.</summary>
    public void SetImapFlags(long userId, long id, bool read, bool flagged, int flags)
    {
        if (_db.Execute("UPDATE messages SET is_read=?, flagged=?, iflags=? WHERE user_id=? AND id=?", read, flagged, flags, userId, id) > 0)
            Notify(userId);
    }

    /// <summary>
    /// Replaces the content of a stored message (a draft being edited). It gets a new IMAP number, as IMAP
    /// content may never change, and is marked so that differential backups include it.
    /// </summary>
    public void ReplaceMessage(long userId, long id, byte[] raw, string subject, string to, string body)
    {
        _db.Transaction(() =>
        {
            KeepIfHeld(userId, id);
            if (_db.Execute("UPDATE messages SET raw=?, size=?, subject=?, recipients=?, body_text=?, revised=?, " +
                            "uid=(SELECT uidnext FROM folders WHERE id=messages.folder_id) WHERE user_id=? AND id=?",
                    raw, raw.Length, subject, to, body, DateTime.UtcNow.Ticks, userId, id) > 0)
                _db.Execute("UPDATE folders SET uidnext=uidnext+1 WHERE id=(SELECT folder_id FROM messages WHERE id=?)", id);
        });
        Notify(userId);
    }
}
