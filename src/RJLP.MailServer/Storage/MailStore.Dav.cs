namespace RJLP.MailServer.Storage;

/// <summary>
/// A contact, event or task as CalDAV and CardDAV see it. Raw is the text a client stored, and is only
/// present while nothing else has changed the item since.
/// </summary>
public sealed record DavItem(long Id, int Version, string Name, string? Uid, byte[] Data, byte[]? Raw);

/// <summary>What CalDAV and CardDAV need to remember: file names, original text and synchronisation points.</summary>
public sealed partial class MailStore
{
    private void CreateDavSchema()
    {
        Column("items", "dav_name", "TEXT");
        Column("items", "dav_uid", "TEXT");
        Column("items", "dav_raw", "BLOB");
        Column("items", "dav_version", "INTEGER NOT NULL DEFAULT 0");
        _db.Script("""
            CREATE TABLE IF NOT EXISTS dav_sync(id INTEGER PRIMARY KEY AUTOINCREMENT,
              folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE, state TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS dav_sync_folder ON dav_sync(folder_id, id);
            """);
    }

    /// <summary>The items of a folder. <paramref name="extension"/> names those no client has named.</summary>
    public List<DavItem> DavItems(long ownerId, long folderId, string extension) => _db.Query(
        "SELECT id, version, dav_name, dav_uid, data, CASE WHEN dav_version=version THEN dav_raw END " +
        "FROM items WHERE user_id=? AND folder_id=? ORDER BY id",
        r =>
        {
            var raw = r.Blob(5);
            return new DavItem(r.Long(0), r.Int(1), r.Text(2) is { Length: > 0 } name ? name : $"item-{r.Long(0)}{extension}",
                r.Text(3) is { Length: > 0 } uid ? uid : null, r.Blob(4), raw is { Length: > 0 } ? raw : null);
        }, ownerId, folderId);

    /// <summary>Records what a client stored for the item's current version.</summary>
    public void SetDav(long id, string name, string? uid, byte[] raw) =>
        _db.Execute("UPDATE items SET dav_name=?, dav_uid=?, dav_raw=?, dav_version=version WHERE id=?", name, uid, raw, id);

    /// <summary>
    /// A number standing for the folder's present content. It only changes when the content does, and the
    /// last twenty are kept so that a client can ask what happened since one of them.
    /// </summary>
    public long DavSyncPoint(long folderId, string state) => _db.Transaction(() =>
    {
        var latest = _db.Query("SELECT id, state FROM dav_sync WHERE folder_id=? ORDER BY id DESC LIMIT 1",
            r => ((long, string)?)(r.Long(0), r.Text(1)), folderId).FirstOrDefault();
        if (latest is { } found && found.Item2 == state) return found.Item1;
        var id = _db.Insert("INSERT INTO dav_sync(folder_id, state) VALUES(?,?)", folderId, state);
        _db.Execute("DELETE FROM dav_sync WHERE folder_id=?1 AND id NOT IN " +
                    "(SELECT id FROM dav_sync WHERE folder_id=?1 ORDER BY id DESC LIMIT 20)", folderId);
        return id;
    });

    /// <summary>The content at an earlier synchronisation point, or null if it is not known any more.</summary>
    public string? DavState(long folderId, long point) =>
        _db.Query("SELECT state FROM dav_sync WHERE folder_id=? AND id=?", r => r.Text(0), folderId, point).FirstOrDefault();
}
