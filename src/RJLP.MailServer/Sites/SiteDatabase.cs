using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Sites;

/// <summary>Gives a server's database its key, encrypting one made before the server did that.</summary>
public static class SiteDatabase
{
    /// <summary>The name the first site's key is kept under.</summary>
    public const string FirstSite = "main";

    /// <summary>The copy left behind when a database is encrypted.</summary>
    public const string Before = ".before-encryption";

    /// <summary>Fails with what to do about it when a database in a backup cannot be opened with this server's key.</summary>
    public static void EnsureReadable(string database, byte[]? key)
    {
        if (!File.Exists(database) || SqliteDb.IsPlain(database)) return;
        if (key is not null)
        {
            try { new SqliteDb(database, key).Dispose(); return; }
            catch (SqliteException) { }
        }
        throw new InvalidDataException("This backup's database is encrypted with a different key. Enter the recovery key of " +
            "the server it came from first: rjlp-mail-server sites set-key main <recovery key>");
    }

    /// <summary>
    /// Sets <see cref="ServerOptions.DatabaseKey"/>. A new database is encrypted from the start. With
    /// <paramref name="convert"/>, one that is not encrypted yet is copied aside and encrypted; the caller holds the
    /// data lock, so nothing else has it open.
    /// </summary>
    public static void Protect(ServerOptions options, bool convert, Action<string>? say = null, bool create = true)
    {
        var name = options.IsSite ? options.SiteId : FirstSite;
        var keys = SiteKeys.Folder(options.KeyOptions ?? options);
        var file = ServerHost.DatabaseFile(options);
        var plain = File.Exists(file) && new FileInfo(file).Length > 0 && SqliteDb.IsPlain(file);
        if (!plain)
        {
            var key = SiteKeys.Read(keys, name);
            if (key is null && File.Exists(file) && new FileInfo(file).Length > 0)
                throw new InvalidOperationException($"{file} is encrypted and its key is not in {keys}. " +
                    "Put it back with: rjlp-mail-server sites set-key");
            options.DatabaseKey = key ?? (create ? SiteKeys.ReadOrCreate(keys, name) : null);
            return;
        }
        if (!convert) return;

        // Work on a copy and swap it in only once it reads back whole.
        var made = SiteKeys.ReadOrCreate(keys, name);
        say?.Invoke($"Encrypting the mail database ({new FileInfo(file).Length / 1048576} MB). A large one takes a while.");
        using (var db = new SqliteDb(file)) db.Script("PRAGMA wal_checkpoint(TRUNCATE)");
        var working = file + ".encrypting";
        File.Delete(working);
        var total = new FileInfo(file).Length;
        var told = 0;
        // Each part is followed by the size of the file it is writing.
        void Part(int from, int to, string writing, Action work)
        {
            using var timer = new Timer(_ =>
            {
                try { Tell(from + (int)((to - from) * Math.Min(1.0, (double)new FileInfo(writing).Length / total))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // not there yet
            }, null, 500, 500);
            work();
            Tell(to);
        }
        void Tell(int percent)
        {
            lock (keys)
            {
                if (percent < told + 10 && percent < 100 || percent <= told) return;
                told = percent;
                say?.Invoke($"  Encrypting: {percent}%");
            }
        }
        Part(0, 30, working, () => File.Copy(file, working));
        Part(30, 80, working + "-journal", () => SqliteDb.Encrypt(working, made));
        using (var db = new SqliteDb(working, made))
        {
            if (db.Query("PRAGMA integrity_check", r => r.Text(0))[0] != "ok")
                throw new InvalidOperationException("The encrypted copy of the database did not pass its check.");
            db.Script("PRAGMA wal_checkpoint(TRUNCATE)");
        }
        File.Delete(working + "-wal");
        File.Delete(working + "-shm");
        File.Copy(file, file + Before, overwrite: true);
        File.Delete(file + "-wal");
        File.Delete(file + "-shm");
        File.Move(working, file, overwrite: true);
        Tell(100);
        options.DatabaseKey = made;
        // Differential backups cannot build on a full one made before this.
        using (var store = new MailStore(file, made)) store.SetMeta("generation", Guid.NewGuid().ToString("N"));
        say?.Invoke($"The mail database is now encrypted. A copy from before is in {file + Before}; delete it once you are satisfied.");
    }
}
