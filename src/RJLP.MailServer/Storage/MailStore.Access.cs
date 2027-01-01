using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer.Storage;

/// <summary>The ways into a mailbox, as bits so that each can be switched off per mailbox.</summary>
[Flags]
public enum Protocol
{
    /// <summary>Phones.</summary>
    ActiveSync = 1,
    /// <summary>IMAP mail programs.</summary>
    Imap = 2,
    /// <summary>The web mail pages.</summary>
    Webmail = 4,
    /// <summary>Sending through the submission port.</summary>
    Smtp = 8,
    /// <summary>CalDAV and CardDAV.</summary>
    Dav = 16,
    /// <summary>POP3 mail programs.</summary>
    Pop3 = 32
}

/// <summary>A separate password for one program or device.</summary>
public sealed record AppPassword(long Id, string Name, long CreatedTicks, long UsedTicks);

/// <summary>Per-mailbox sign-in choices and app passwords.</summary>
public sealed partial class MailStore
{
    private void CreateAccessSchema()
    {
        Column("users", "blocked", "INTEGER NOT NULL DEFAULT 0");
        Column("users", "app_only", "INTEGER NOT NULL DEFAULT 0");
        Column("users", "directory", "INTEGER NOT NULL DEFAULT 0");
        _db.Script("""
            CREATE TABLE IF NOT EXISTS app_passwords(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              name TEXT NOT NULL, hash TEXT NOT NULL, created INTEGER NOT NULL, used INTEGER NOT NULL DEFAULT 0);
            """);
    }

    /// <summary>Which protocols are switched off, and whether the password is checked against the directory.</summary>
    public void SetAccess(long userId, Protocol blocked, bool directory) =>
        _db.Execute("UPDATE users SET blocked=?, directory=? WHERE id=?", (int)blocked, directory, userId);

    /// <summary>Requires programs and phones to use an app password.</summary>
    public void SetAppPasswordOnly(long userId, bool only) => _db.Execute("UPDATE users SET app_only=? WHERE id=?", only, userId);

    // App passwords are long and random, so a fast hash protects them as well as a slow one would.
    private static string AppHash(string password) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(password.Replace(" ", "").Replace("-", "").ToLowerInvariant())));

    /// <summary>Makes a new app password and returns it; only its hash is kept.</summary>
    public string CreateAppPassword(long userId, string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl)) throw new ArgumentException("Name the program or device.");
        if (AppPasswords(userId).Count >= 50) throw new ArgumentException("Remove an app password first.");
        var letters = RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 20);
        var password = string.Join('-', letters.Chunk(5).Select(c => new string(c)));
        _db.Execute("INSERT INTO app_passwords(user_id, name, hash, created) VALUES(?,?,?,?)",
            userId, name, AppHash(password), DateTime.UtcNow.Ticks);
        return password;
    }

    /// <summary>A mailbox's app passwords.</summary>
    public List<AppPassword> AppPasswords(long userId) => _db.Query(
        "SELECT id, name, created, used FROM app_passwords WHERE user_id=? ORDER BY id",
        r => new AppPassword(r.Long(0), r.Text(1), r.Long(2), r.Long(3)), userId);

    /// <summary>Revokes one.</summary>
    public void DeleteAppPassword(long userId, long id) =>
        _db.Execute("DELETE FROM app_passwords WHERE user_id=? AND id=?", userId, id);

    /// <summary>True if this is one of the mailbox's app passwords; notes when it was used.</summary>
    public bool UseAppPassword(long userId, string password) => _db.Execute(
        "UPDATE app_passwords SET used=? WHERE user_id=? AND hash=?", DateTime.UtcNow.Ticks, userId, AppHash(password)) > 0;
}
