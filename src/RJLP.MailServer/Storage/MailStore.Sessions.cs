namespace RJLP.MailServer.Storage;

/// <summary>A sign-in to the web pages that is to last longer than the usual half hour, kept over restarts.</summary>
public sealed record WebSession(string Subject, DateTime Created, DateTime Expires);

public sealed partial class MailStore
{
    /// <summary>Remembers a sign-in by the hash of its token, clearing out those that have run out.</summary>
    public void AddWebSession(string tokenHash, string area, string subject, string stamp, DateTime expires)
    {
        _db.Execute("DELETE FROM web_sessions WHERE expires<?", DateTime.UtcNow.Ticks);
        _db.Execute("INSERT INTO web_sessions(token, area, subject, stamp, expires, created) VALUES(?,?,?,?,?,?)",
            tokenHash, area, subject, stamp, expires.Ticks, DateTime.UtcNow.Ticks);
    }

    /// <summary>The live sign-in with this token hash and the stamp it was made with, or null.</summary>
    public (WebSession Session, string Stamp)? FindWebSession(string tokenHash, string area)
    {
        var found = _db.Query("SELECT subject, expires, stamp, created FROM web_sessions WHERE token=? AND area=? AND expires>?",
            r => (new WebSession(r.Text(0), new DateTime(r.Long(3), DateTimeKind.Utc), new DateTime(r.Long(1), DateTimeKind.Utc)), r.Text(2)), tokenHash, area, DateTime.UtcNow.Ticks);
        return found.Count > 0 ? found[0] : null;
    }

    /// <summary>Ends one sign-in.</summary>
    public void DeleteWebSession(string tokenHash) => _db.Execute("DELETE FROM web_sessions WHERE token=?", tokenHash);

    /// <summary>Ends every sign-in of one person, but for one of them, which takes the new stamp.</summary>
    public void DeleteWebSessions(string area, string subject, string? keepHash, string stamp)
    {
        _db.Execute("DELETE FROM web_sessions WHERE area=? AND subject=? AND token<>?", area, subject, keepHash ?? "");
        if (keepHash is not null) _db.Execute("UPDATE web_sessions SET stamp=? WHERE token=?", stamp, keepHash);
    }
}
