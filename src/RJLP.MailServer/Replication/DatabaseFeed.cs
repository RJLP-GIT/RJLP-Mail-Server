using System.Buffers.Binary;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Replication;

/// <summary>
/// Follows one database on the main server. SQLite writes every change first to its write-ahead log; this reads
/// the log from where it left off and passes on the pages of each finished transaction. While it is following,
/// only it may fold the log back into the database, so nothing can pass unseen. Pages are already encrypted there,
/// and go to the standby as they are.
/// </summary>
internal sealed class DatabaseFeed(string name, string file, SqliteDb db) : IDisposable
{
    public string Name => name;
    public SqliteDb Database => db;
    public int PageSize { get; private set; }

    // Kept open: closing a handle to a database SQLite has open would drop its file locks on Linux.
    private FileStream? _wal, _main;
    private long _offset;
    private byte[]? _salt;
    private bool _mayRestart;
    private uint _pages;
    private const int CheckpointAfter = 16 * 1024 * 1024;

    private static FileStream Share(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);

    /// <summary>
    /// Starts afresh: folds the log into the database and from then on leaves the database file alone, so that it
    /// can be compared with the standby's while mail goes on arriving. Returns the number of pages.
    /// </summary>
    public uint Freeze()
    {
        for (var attempt = 0; ; attempt++)
        {
            var done = db.Locked(() =>
            {
                db.Script("PRAGMA wal_autocheckpoint=0");
                PageSize = (int)db.Query("PRAGMA page_size", r => r.Long(0))[0];
                return db.Query("PRAGMA wal_checkpoint(TRUNCATE)", r => r.Long(0))[0] == 0;
            });
            if (done) break;
            if (attempt >= 300) throw new IOException($"{name} stayed busy, so it could not be copied.");
            Thread.Sleep(100);
        }
        _offset = 0;
        _salt = null;
        _mayRestart = true;
        _main ??= Share(file);
        return _pages = (uint)(_main.Length / PageSize);
    }

    public void ReadPage(uint number, byte[] into)
    {
        _main!.Position = (long)(number - 1) * PageSize;
        _main.ReadExactly(into);
    }

    /// <summary>
    /// The pages changed since the last call, latest version only, and the length of the database after them.
    /// Null when the log is not the one that was being followed, and the whole database has to be compared again.
    /// </summary>
    public (Dictionary<uint, byte[]> Pages, uint Length)? Changes() => db.Locked<(Dictionary<uint, byte[]>, uint)?>(() =>
    {
        var changed = new Dictionary<uint, byte[]>();
        if (_wal is null)
        {
            if (!File.Exists(file + "-wal")) return (changed, _pages);
            _wal = Share(file + "-wal");
        }
        var length = _wal.Length;
        if (length < 32) return (changed, _pages);
        Span<byte> header = stackalloc byte[32];
        _wal.Position = 0;
        _wal.ReadExactly(header);
        var salt = header.Slice(16, 8);
        if (_salt is null || !salt.SequenceEqual(_salt))
        {
            if (!_mayRestart) return null;
            _salt = salt.ToArray();
            _offset = 32;
        }
        _mayRestart = false;

        var pending = new List<(uint, byte[])>();
        var frame = new byte[24];
        _wal.Position = _offset;
        for (var at = _offset; at + 24 + PageSize <= length; at += 24 + PageSize)
        {
            _wal.ReadExactly(frame);
            if (!frame.AsSpan(8, 8).SequenceEqual(_salt)) break; // left over from an earlier turn of the log
            var page = new byte[PageSize];
            _wal.ReadExactly(page);
            pending.Add((BinaryPrimitives.ReadUInt32BigEndian(frame), page));
            var size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4));
            if (size == 0) continue; // not committed yet
            foreach (var (number, data) in pending) changed[number] = data;
            pending.Clear();
            _pages = size;
            _offset = at + 24 + PageSize;
        }

        // Everything committed has been read, so the log may be folded away.
        if (_offset > CheckpointAfter)
        {
            if (db.Query("PRAGMA wal_checkpoint(TRUNCATE)", r => r.Long(0))[0] == 0) (_offset, _salt) = (0, null);
            _mayRestart = true;
        }
        return (changed, _pages);
    });

    /// <summary>Lets SQLite look after its log again.</summary>
    public void Dispose()
    {
        _wal?.Dispose();
        _main?.Dispose();
        _wal = _main = null;
        try { db.Script("PRAGMA wal_autocheckpoint=1000"); }
        catch (Exception ex) when (ex is ObjectDisposedException or SqliteException) { } // the database is closed
    }
}
