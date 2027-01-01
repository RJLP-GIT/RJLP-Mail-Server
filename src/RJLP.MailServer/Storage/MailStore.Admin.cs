namespace RJLP.MailServer.Storage;

/// <summary>An administrator's two-factor state. Secret is empty while two-factor sign-in is off.</summary>
public sealed record AdminSecurity(string Secret, long LastStep, List<string> RecoveryHashes);

/// <summary>Two-factor authentication and small persistent values.</summary>
public sealed partial class MailStore
{
    private void CreateAdminSchema()
    {
        var columns = _db.Query("SELECT name FROM pragma_table_info('admins')", r => r.Text(0));
        if (!columns.Contains("totp_secret")) _db.Script("ALTER TABLE admins ADD COLUMN totp_secret TEXT NOT NULL DEFAULT ''");
        if (!columns.Contains("totp_step")) _db.Script("ALTER TABLE admins ADD COLUMN totp_step INTEGER NOT NULL DEFAULT 0");
        if (!columns.Contains("recovery")) _db.Script("ALTER TABLE admins ADD COLUMN recovery TEXT NOT NULL DEFAULT ''");
        _db.Script("CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        // Identifies this line of history; a differential backup is only valid against a full one from the same line.
        _db.Execute("INSERT OR IGNORE INTO meta(key, value) VALUES('generation', ?)", Guid.NewGuid().ToString("N"));
    }

    /// <summary>Two-factor state of an administrator.</summary>
    public AdminSecurity Security(string name) => _db.Query(
            "SELECT totp_secret, totp_step, recovery FROM admins WHERE name=?",
            r => new AdminSecurity(r.Text(0), r.Long(1), r.Text(2).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList()), Norm(name))
        .FirstOrDefault() ?? new AdminSecurity("", 0, []);

    /// <summary>Turns two-factor sign-in on (with a secret) or off (empty secret).</summary>
    public void SetTotp(string name, string secret, long lastStep, IEnumerable<string> recoveryHashes) => _db.Execute(
        "UPDATE admins SET totp_secret=?, totp_step=?, recovery=? WHERE name=?", secret, lastStep, string.Join(',', recoveryHashes), Norm(name));

    /// <summary>Marks a time step as used. False if it, or a later one, was used already.</summary>
    public bool UseTotpStep(string name, long step) =>
        _db.Execute("UPDATE admins SET totp_step=? WHERE name=? AND totp_step<?", step, Norm(name), step) > 0;

    /// <summary>Consumes a recovery code. False if it is not one of this administrator's unused codes.</summary>
    public bool UseRecoveryCode(string name, string hash) => _db.Transaction(() =>
    {
        var state = Security(name);
        if (!state.RecoveryHashes.Remove(hash)) return false;
        SetTotp(name, state.Secret, state.LastStep, state.RecoveryHashes);
        return true;
    });

    /// <summary>Makes every device start synchronizing from the beginning, as after a restore.</summary>
    public void ForgetSyncStates() => _db.Execute("DELETE FROM sync_states");

    /// <summary>The version of the SQLite in use, such as 3.50.4.</summary>
    public string SqliteVersion() => _db.Query("SELECT sqlite_version()", r => r.Text(0))[0];

    /// <summary>A stored value, or null.</summary>
    public string? GetMeta(string key) => _db.Query("SELECT value FROM meta WHERE key=?", r => r.Text(0), key).FirstOrDefault();

    /// <summary>Stores a value.</summary>
    public void SetMeta(string key, string value) => _db.Execute(
        "INSERT INTO meta(key, value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
}
