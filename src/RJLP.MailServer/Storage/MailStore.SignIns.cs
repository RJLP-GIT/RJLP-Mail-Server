namespace RJLP.MailServer.Storage;

/// <summary>One place and program somebody has signed in from. Times are UTC ticks.</summary>
public sealed record SignIn(string Address, string Program, long First, long Last, long Count);

public sealed partial class MailStore
{
    /// <summary>How long sign-ins are remembered.</summary>
    public const int SignInDays = 90;

    private void CreateSignInSchema() => _db.Script("""
        CREATE TABLE IF NOT EXISTS signins(who TEXT NOT NULL, address TEXT NOT NULL, network TEXT NOT NULL,
          program TEXT NOT NULL, first INTEGER NOT NULL, last INTEGER NOT NULL, count INTEGER NOT NULL,
          PRIMARY KEY(who, address, program));
        """);

    /// <summary>
    /// Notes a sign-in. True if this person has signed in before, but never from this network with this program.
    /// </summary>
    public bool AddSignIn(string who, string address, string network, string program) => _db.Transaction(() =>
    {
        var now = DateTime.UtcNow.Ticks;
        _db.Execute("DELETE FROM signins WHERE last<?", DateTime.UtcNow.AddDays(-SignInDays).Ticks);
        var unfamiliar =
            _db.Query("SELECT 1 FROM signins WHERE who=? LIMIT 1", r => r.Int(0), who).Count > 0 &&
            _db.Query("SELECT 1 FROM signins WHERE who=? AND network=? AND program=? LIMIT 1", r => r.Int(0), who, network, program).Count == 0;
        _db.Execute("INSERT INTO signins(who, address, network, program, first, last, count) VALUES(?,?,?,?,?,?,1) " +
                    "ON CONFLICT(who, address, program) DO UPDATE SET last=excluded.last, count=count+1", who, address, network, program, now, now);
        return unfamiliar;
    });

    /// <summary>Where somebody has signed in from, most recent first.</summary>
    public List<SignIn> SignIns(string who) => _db.Query(
        "SELECT address, program, first, last, count FROM signins WHERE who=? ORDER BY last DESC LIMIT 100",
        r => new SignIn(r.Text(0), r.Text(1), r.Long(2), r.Long(3), r.Long(4)), who);
}
