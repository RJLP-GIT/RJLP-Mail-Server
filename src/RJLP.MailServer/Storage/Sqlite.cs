using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace RJLP.MailServer.Storage;

/// <summary>A failed SQLite call.</summary>
public sealed class SqliteException(int code, string message) : Exception($"SQLite error {code}: {message}")
{
    /// <summary>The SQLite result code.</summary>
    public int Code { get; } = code;
}

/// <summary>
/// Minimal binding to SQLite: the SQLite3 Multiple Ciphers library shipped with the server, which can encrypt a
/// database, or failing that the operating system's own. One connection, serialized by a lock.
/// </summary>
public sealed class SqliteDb : IDisposable
{
    private const string Lib = "sqlite3";
    private const int Ok = 0, Row = 100, Done = 101;
    private static readonly IntPtr Transient = new(-1);

    private readonly Lock _gate = new();
    private IntPtr _db;
    private int _txDepth;

    static SqliteDb() => NativeLibrary.SetDllImportResolver(typeof(SqliteDb).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        // Found through the program's own list of libraries, so it works published or not.
        if (NativeLibrary.TryLoad("sqlite3mc", assembly, null, out var bundled)) return bundled;
        string[] candidates = OperatingSystem.IsWindows() ? ["winsqlite3.dll", "sqlite3.dll"]
            : OperatingSystem.IsMacOS() ? ["libsqlite3.dylib"]
            : ["libsqlite3.so.0", "libsqlite3.so"];
        foreach (var c in candidates)
            if (NativeLibrary.TryLoad(c, assembly, DllImportSearchPath.System32 | DllImportSearchPath.ApplicationDirectory, out var handle))
                return handle;
        throw new DllNotFoundException("SQLite library not found. On Linux install the 'libsqlite3-0' (or 'sqlite-libs') package.");
    }

    /// <summary>Opens or creates a database file. With a key (32 bytes) the file is encrypted.</summary>
    public SqliteDb(string file, byte[]? key = null)
    {
        var rc = sqlite3_open_v2(Utf8(file), out _db, 0x2 | 0x4 | 0x10000, IntPtr.Zero); // readwrite, create, fullmutex
        if (rc != Ok) throw new SqliteException(rc, $"cannot open {file}");
        // A database that cannot be used is closed again, so that nothing keeps hold of the file.
        try
        {
            sqlite3_busy_timeout(_db, 10_000);
            if (key is not null)
            {
                Check(sqlite3_key(_db, KeyText(key), KeyText(key).Length));
                // Nothing is read until asked for, so ask now: a wrong key should fail here and say so.
                try { Script("SELECT count(*) FROM sqlite_master"); }
                catch (SqliteException e) { throw new SqliteException(e.Code, $"cannot read {file}: the key is wrong or the file is damaged"); }
            }
            Script("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // The key is already random, so it is used as it is rather than stretched like a passphrase.
    private static byte[] KeyText(byte[] key) => key.Length == 32
        ? Encoding.ASCII.GetBytes($"raw:{Convert.ToHexString(key)}")
        : throw new ArgumentException("A database key is 32 bytes.");

    /// <summary>
    /// Encrypts a database that is not encrypted, in place. Nothing else may have it open, and the caller keeps a
    /// copy until this has succeeded.
    /// </summary>
    public static void Encrypt(string file, byte[] key)
    {
        using var db = new SqliteDb(file);
        db.Script("PRAGMA journal_mode=DELETE");
        db.Check(sqlite3_rekey(db._db, KeyText(key), KeyText(key).Length));
        db.Script("PRAGMA journal_mode=WAL");
    }

    /// <summary>Changes the key of an encrypted database that nothing else has open.</summary>
    public static void Rekey(string file, byte[] from, byte[] to)
    {
        using var db = new SqliteDb(file, from);
        db.Script("PRAGMA journal_mode=DELETE");
        db.Check(sqlite3_rekey(db._db, KeyText(to), KeyText(to).Length));
    }

    /// <summary>Whether a file is a database that is not encrypted.</summary>
    public static bool IsPlain(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Span<byte> start = stackalloc byte[16];
        return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && start.SequenceEqual("SQLite format 3\0"u8);
    }

    /// <summary>The key to open a copy with: none for one made before the site's database was encrypted.</summary>
    public static byte[]? KeyFor(string file, byte[]? key) => File.Exists(file) && IsPlain(file) ? null : key;

    /// <summary>Runs work while nothing else can use the connection.</summary>
    public T Locked<T>(Func<T> work)
    {
        lock (_gate) return work();
    }

    /// <summary>Runs one or more statements without parameters.</summary>
    public void Script(string sql)
    {
        lock (_gate) Check(sqlite3_exec(_db, Utf8(sql), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    }

    /// <summary>Runs a statement and returns the number of rows changed.</summary>
    public int Execute(string sql, params object?[] args)
    {
        lock (_gate)
        {
            var stmt = Prepare(sql, args);
            try
            {
                int rc;
                while ((rc = sqlite3_step(stmt)) == Row) { }
                if (rc != Done) Check(rc);
                return sqlite3_changes(_db);
            }
            finally { sqlite3_finalize(stmt); }
        }
    }

    /// <summary>Runs an INSERT and returns the new row id.</summary>
    public long Insert(string sql, params object?[] args)
    {
        lock (_gate)
        {
            Execute(sql, args);
            return sqlite3_last_insert_rowid(_db);
        }
    }

    /// <summary>Runs a query, mapping each row.</summary>
    public List<T> Query<T>(string sql, Func<SqliteRow, T> map, params object?[] args)
    {
        lock (_gate)
        {
            var stmt = Prepare(sql, args);
            try
            {
                var list = new List<T>();
                int rc;
                while ((rc = sqlite3_step(stmt)) == Row) list.Add(map(new SqliteRow(stmt)));
                if (rc != Done) Check(rc);
                return list;
            }
            finally { sqlite3_finalize(stmt); }
        }
    }

    /// <summary>Runs work atomically; nested calls join the outer transaction.</summary>
    public T Transaction<T>(Func<T> work)
    {
        lock (_gate)
        {
            if (_txDepth > 0) return work();
            Script("BEGIN IMMEDIATE");
            _txDepth++;
            try
            {
                var result = work();
                Script("COMMIT");
                return result;
            }
            catch
            {
                Script("ROLLBACK");
                throw;
            }
            finally { _txDepth--; }
        }
    }

    /// <summary>Runs work atomically.</summary>
    public void Transaction(Action work) => Transaction(() => { work(); return true; });

    private IntPtr Prepare(string sql, object?[] args)
    {
        ObjectDisposedException.ThrowIf(_db == IntPtr.Zero, this);
        Check(sqlite3_prepare_v2(_db, Utf8(sql), -1, out var stmt, IntPtr.Zero));
        for (var i = 0; i < args.Length; i++)
        {
            var n = i + 1;
            var rc = args[i] switch
            {
                null => sqlite3_bind_null(stmt, n),
                string s => BindText(stmt, n, s),
                byte[] b => sqlite3_bind_blob(stmt, n, b, b.Length, Transient),
                bool b => sqlite3_bind_int64(stmt, n, b ? 1 : 0),
                long l => sqlite3_bind_int64(stmt, n, l),
                int v => sqlite3_bind_int64(stmt, n, v),
                _ => throw new ArgumentException($"Unsupported parameter type {args[i]!.GetType()}")
            };
            if (rc != Ok)
            {
                sqlite3_finalize(stmt);
                Check(rc);
            }
        }
        return stmt;
    }

    private static int BindText(IntPtr stmt, int n, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        // An empty array may marshal as a null pointer, which would bind NULL.
        return sqlite3_bind_text(stmt, n, bytes.Length == 0 ? [0] : bytes, bytes.Length, Transient);
    }

    private void Check(int rc)
    {
        if (rc != Ok) throw new SqliteException(rc, Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "unknown");
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    /// <summary>Closes the database.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
        }
    }

    [DllImport(Lib)] private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_key(IntPtr db, byte[] key, int bytes);
    [DllImport(Lib)] private static extern int sqlite3_rekey(IntPtr db, byte[] key, int bytes);
    [DllImport(Lib)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr arg, IntPtr err);
    [DllImport(Lib)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_changes(IntPtr db);
    [DllImport(Lib)] private static extern long sqlite3_last_insert_rowid(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_bind_null(IntPtr stmt, int index);
    [DllImport(Lib)] private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
    [DllImport(Lib)] private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int bytes, IntPtr destructor);
    [DllImport(Lib)] private static extern int sqlite3_bind_blob(IntPtr stmt, int index, byte[] value, int bytes, IntPtr destructor);

    /// <summary>The current row of a query. Valid only inside the mapping function.</summary>
    public readonly struct SqliteRow(IntPtr stmt)
    {
        /// <summary>A 64-bit integer column.</summary>
        public long Long(int i) => sqlite3_column_int64(stmt, i);
        /// <summary>A 32-bit integer column.</summary>
        public int Int(int i) => (int)sqlite3_column_int64(stmt, i);
        /// <summary>A text column; empty string for NULL.</summary>
        public string Text(int i)
        {
            var p = sqlite3_column_text(stmt, i);
            var len = sqlite3_column_bytes(stmt, i);
            return p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p, len);
        }
        /// <summary>A blob column.</summary>
        public byte[] Blob(int i)
        {
            var p = sqlite3_column_blob(stmt, i);
            var len = sqlite3_column_bytes(stmt, i);
            var result = new byte[len];
            if (len > 0) Marshal.Copy(p, result, 0, len);
            return result;
        }

        [DllImport(Lib)] private static extern long sqlite3_column_int64(IntPtr stmt, int i);
        [DllImport(Lib)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
        [DllImport(Lib)] private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int i);
        [DllImport(Lib)] private static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    }
}
