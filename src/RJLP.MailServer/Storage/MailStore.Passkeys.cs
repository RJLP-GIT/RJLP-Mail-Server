namespace RJLP.MailServer.Storage;

/// <summary>A passkey: the public half of a key held by someone's device or security key.</summary>
public sealed record Passkey(long Id, string Owner, string Site, string CredentialId, byte[] PublicKey, int Algorithm,
    long Counter, string Name, long Created, long LastUsed);

public sealed partial class MailStore
{
    private const string PasskeyCols = "id, owner, site, credential, public_key, algorithm, counter, name, created, last_used";

    private void CreatePasskeySchema() => _db.Script("""
        CREATE TABLE IF NOT EXISTS passkeys(id INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT NOT NULL, site TEXT NOT NULL,
          credential TEXT NOT NULL UNIQUE, public_key BLOB NOT NULL, algorithm INTEGER NOT NULL, counter INTEGER NOT NULL,
          name TEXT NOT NULL, created INTEGER NOT NULL, last_used INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS passkeys_owner ON passkeys(owner);
        """);

    private static Passkey MapPasskey(SqliteDb.SqliteRow r) => new(r.Long(0), r.Text(1), r.Text(2), r.Text(3), r.Blob(4), r.Int(5),
        r.Long(6), r.Text(7), r.Long(8), r.Long(9));

    /// <summary>The name a mailbox's passkeys are kept under. Numbers are never given out twice.</summary>
    public static string PasskeyOwner(long userId) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"user:{userId}");

    /// <summary>The name an administrator's passkeys are kept under.</summary>
    public static string PasskeyOwner(string admin) => "admin:" + Norm(admin);

    /// <summary>Keeps a new passkey. False if that key is already registered.</summary>
    public bool AddPasskey(string owner, string site, string credential, byte[] publicKey, int algorithm, long counter, string name) =>
        _db.Execute("INSERT OR IGNORE INTO passkeys(owner, site, credential, public_key, algorithm, counter, name, created) VALUES(?,?,?,?,?,?,?,?)",
            owner, site, credential, publicKey, algorithm, counter, name, DateTime.UtcNow.Ticks) > 0;

    /// <summary>Someone's passkeys.</summary>
    public List<Passkey> Passkeys(string owner) => _db.Query($"SELECT {PasskeyCols} FROM passkeys WHERE owner=? ORDER BY id", MapPasskey, owner);

    /// <summary>The passkey with this credential number.</summary>
    public Passkey? FindPasskey(string credential) =>
        _db.Query($"SELECT {PasskeyCols} FROM passkeys WHERE credential=?", MapPasskey, credential).FirstOrDefault();

    /// <summary>Notes a use of a passkey.</summary>
    public void UsePasskey(long id, long counter) =>
        _db.Execute("UPDATE passkeys SET counter=?, last_used=? WHERE id=?", counter, DateTime.UtcNow.Ticks, id);

    /// <summary>Removes one of someone's passkeys.</summary>
    public bool DeletePasskey(string owner, long id) => _db.Execute("DELETE FROM passkeys WHERE owner=? AND id=?", owner, id) > 0;

    /// <summary>Removes all of someone's passkeys, when their password or second factor is reset for them.</summary>
    public void DeletePasskeys(string owner) => _db.Execute("DELETE FROM passkeys WHERE owner=?", owner);
}
