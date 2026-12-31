namespace RJLP.MailServer.Storage;

/// <summary>
/// A mailbox's booking page. Days is a bit per weekday, bit 0 Sunday; From and To are minutes past midnight
/// in TimeZone; Minutes is how long an appointment lasts.
/// </summary>
public sealed record BookingPage(bool Enabled, string Slug, string Title, int Days, int From, int To, int Minutes, int Ahead, string TimeZone);

/// <summary>Something booked through a booking page. Sent is when the owner last sent the invitation again, in ticks.</summary>
public sealed record BookingRequest(long UserId, string Uid, string Guest, string Title, byte[] Data, long Sent);

/// <summary>A calendar kept up to date from a web address. Error is empty when the last attempt worked.</summary>
public sealed record Subscription(long FolderId, long UserId, string Url, long Refreshed, string Error);
/// <summary>A calendar others may read through a secret link.</summary>
public sealed record Publication(long FolderId, long UserId, string Token, bool BusyOnly);

/// <summary>Colour categories of messages, and what a migration has already copied.</summary>
public sealed partial class MailStore
{
    /// <summary>The colours a message or appointment can be tagged with.</summary>
    public static readonly string[] CategoryNames = ["Red", "Orange", "Yellow", "Green", "Blue", "Purple"];

    private void CreateExtrasSchema()
    {
        Column("messages", "categories", "TEXT NOT NULL DEFAULT ''");
        _db.Script("CREATE TABLE IF NOT EXISTS migrated(user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, " +
                   "key TEXT NOT NULL, PRIMARY KEY(user_id, key))");
        _db.Script("CREATE TABLE IF NOT EXISTS subscriptions(folder_id INTEGER PRIMARY KEY REFERENCES folders(id) ON DELETE CASCADE, " +
                   "user_id INTEGER NOT NULL, url TEXT NOT NULL, refreshed INTEGER NOT NULL DEFAULT 0, error TEXT NOT NULL DEFAULT '')");
        _db.Script("CREATE TABLE IF NOT EXISTS booking(user_id INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE, " +
                   "enabled INTEGER NOT NULL, slug TEXT NOT NULL UNIQUE, title TEXT NOT NULL, days INTEGER NOT NULL, from_minute INTEGER NOT NULL, " +
                   "to_minute INTEGER NOT NULL, minutes INTEGER NOT NULL, ahead INTEGER NOT NULL, zone TEXT NOT NULL)");
        // What was booked, so that the owner can send the invitation again. Only a hash of the link's code is kept.
        _db.Script("CREATE TABLE IF NOT EXISTS booking_requests(token TEXT PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE, " +
                   "uid TEXT NOT NULL, guest TEXT NOT NULL, title TEXT NOT NULL, data BLOB NOT NULL, sent INTEGER NOT NULL DEFAULT 0)");
        _db.Script("CREATE TABLE IF NOT EXISTS publications(folder_id INTEGER PRIMARY KEY REFERENCES folders(id) ON DELETE CASCADE, " +
                   "user_id INTEGER NOT NULL, token TEXT NOT NULL UNIQUE, busy_only INTEGER NOT NULL DEFAULT 0)");
    }

    /// <summary>The categories of the tagged messages of a folder.</summary>
    public Dictionary<long, string[]> Categories(long userId, long folderId) => _db.Query(
        "SELECT id, categories FROM messages WHERE user_id=? AND folder_id=? AND categories<>''",
        r => (Id: r.Long(0), Names: r.Text(1)), userId, folderId).ToDictionary(r => r.Id, r => r.Names.Split(','));

    /// <summary>Tags a message; unknown names are dropped. False if there is no such message.</summary>
    public bool SetCategories(long userId, long messageId, IEnumerable<string> names)
    {
        var kept = string.Join(',', CategoryNames.Where(names.Contains));
        if (_db.Execute("UPDATE messages SET categories=? WHERE user_id=? AND id=?", kept, userId, messageId) == 0) return false;
        Notify(userId);
        return true;
    }

    private static Subscription MapSubscription(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Text(2), r.Long(3), r.Text(4));

    /// <summary>The subscribed calendars, of one mailbox or of all.</summary>
    public List<Subscription> Subscriptions(long? userId = null) => _db.Query(
        "SELECT folder_id, user_id, url, refreshed, error FROM subscriptions WHERE ?=0 OR user_id=? ORDER BY folder_id",
        MapSubscription, userId ?? 0, userId ?? 0);

    /// <summary>Records that a calendar folder follows a web address.</summary>
    public void AddSubscription(long userId, long folderId, string url) =>
        _db.Execute("INSERT INTO subscriptions(folder_id, user_id, url) VALUES(?,?,?)", folderId, userId, url);

    /// <summary>Records how the last refresh went.</summary>
    public void Refreshed(long folderId, string error) =>
        _db.Execute("UPDATE subscriptions SET refreshed=?, error=? WHERE folder_id=?", DateTime.UtcNow.Ticks, error, folderId);

    /// <summary>The shared links of a mailbox.</summary>
    public List<Publication> Publications(long userId) => _db.Query(
        "SELECT folder_id, user_id, token, busy_only FROM publications WHERE user_id=?",
        r => new Publication(r.Long(0), r.Long(1), r.Text(2), r.Int(3) != 0), userId);

    /// <summary>The calendar a secret link leads to.</summary>
    public Publication? PublicationOf(string token) => _db.Query(
        "SELECT folder_id, user_id, token, busy_only FROM publications WHERE token=?",
        r => new Publication(r.Long(0), r.Long(1), r.Text(2), r.Int(3) != 0), token).FirstOrDefault();

    /// <summary>Shares a calendar by link. A new link replaces the old one.</summary>
    public void Publish(long userId, long folderId, string token, bool busyOnly) => _db.Execute(
        "INSERT OR REPLACE INTO publications(folder_id, user_id, token, busy_only) VALUES(?,?,?,?)", folderId, userId, token, busyOnly);

    /// <summary>Stops sharing it.</summary>
    public void Unpublish(long userId, long folderId) => _db.Execute("DELETE FROM publications WHERE user_id=? AND folder_id=?", userId, folderId);

    private const string BookingCols = "enabled, slug, title, days, from_minute, to_minute, minutes, ahead, zone";
    private static BookingPage MapBooking(SqliteDb.SqliteRow r) =>
        new(r.Int(0) != 0, r.Text(1), r.Text(2), r.Int(3), r.Int(4), r.Int(5), r.Int(6), r.Int(7), r.Text(8));

    /// <summary>Keeps what was booked. The title is the one the person who booked is sent.</summary>
    public void AddBookingRequest(string token, long userId, string uid, string guest, string title, byte[] data) => _db.Execute(
        "INSERT INTO booking_requests(token, user_id, uid, guest, title, data) VALUES(?,?,?,?,?,?)", token, userId, uid, guest, title, data);

    /// <summary>A booking by the hash of its link's code.</summary>
    public BookingRequest? BookingRequest(string token) => _db.Query(
        "SELECT user_id, uid, guest, title, data, sent FROM booking_requests WHERE token=?",
        r => new BookingRequest(r.Long(0), r.Text(1), r.Text(2), r.Text(3), r.Blob(4), r.Long(5)), token).FirstOrDefault();

    /// <summary>Notes when the invitation was last sent again.</summary>
    public void BookingSent(string token) => _db.Execute("UPDATE booking_requests SET sent=? WHERE token=?", DateTime.UtcNow.Ticks, token);

    /// <summary>A mailbox's booking page, if it has set one up.</summary>
    public BookingPage? BookingOf(long userId) => _db.Query($"SELECT {BookingCols} FROM booking WHERE user_id=?", MapBooking, userId).FirstOrDefault();

    /// <summary>Whose booking page an address is.</summary>
    public (long UserId, BookingPage Page)? BookingAt(string slug)
    {
        var owner = _db.Query("SELECT user_id FROM booking WHERE slug=?", r => r.Long(0), slug);
        return owner.Count == 0 ? null : (owner[0], BookingOf(owner[0])!);
    }

    /// <summary>Saves a booking page.</summary>
    public void SaveBooking(long userId, BookingPage page) => _db.Execute(
        $"INSERT OR REPLACE INTO booking(user_id, {BookingCols}) VALUES(?,?,?,?,?,?,?,?,?,?)", userId, page.Enabled, page.Slug, page.Title,
        page.Days, page.From, page.To, page.Minutes, page.Ahead, page.TimeZone);

    /// <summary>Whether a message of another server has been copied here before.</summary>
    public bool WasMigrated(long userId, string key) => _db.Query("SELECT 1 FROM migrated WHERE user_id=? AND key=?", r => r.Int(0), userId, key).Count > 0;

    /// <summary>Remembers that it has.</summary>
    public void MarkMigrated(long userId, string key) => _db.Execute("INSERT OR IGNORE INTO migrated(user_id, key) VALUES(?,?)", userId, key);
}
