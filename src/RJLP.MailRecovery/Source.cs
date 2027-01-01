using System.IO.Compression;
using System.Security.Cryptography;
using MimeKit;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Sites;
using RJLP.MailServer.Storage;

namespace RJLP.MailRecovery;

/// <summary>What the user gives to open: a database or a backup, and what unlocks it.</summary>
public sealed record OpenRequest(string? File, string? Password, string? Key, string? KeyFile);

/// <summary>
/// A database or backup opened for recovery. Everything is read from a private copy in a temporary folder,
/// so the file the user chose is never written to. The copy is removed when it is closed.
/// </summary>
public sealed class Source : IDisposable
{
    private const string Prefix = "rjlp-mail-recovery-";
    private const string LockName = "in-use.lock";
    private readonly FileStream _lock;
    private readonly string _database;
    private readonly byte[]? _key;

    public MailStore Store { get; }
    public string Folder { get; }
    public object Summary { get; }

    private Source(string folder, FileStream inUse, string database, byte[]? key, MailStore store, object summary)
    {
        (Folder, _lock, _database, _key, Store, Summary) = (folder, inUse, database, key, store, summary);
    }

    /// <summary>
    /// What it takes to open a file, told before anything is asked for: "password" (a protected backup, which
    /// carries the database key), "key" (an encrypted database, or a backup without a password: the recovery key
    /// or a key file) or "nothing".
    /// </summary>
    public static string Needs(string? chosen)
    {
        var file = Resolve(chosen);
        try
        {
            if (!IsBackup(file)) return SqliteDb.IsPlain(file) ? "nothing" : "key";
            if (BackupCrypto.IsEncrypted(file)) return "password";
            using var zip = ZipFile.OpenRead(file);
            if (zip.GetEntry("keys/database.key") is not null) return "nothing";
            if (zip.GetEntry("database/mail.db") is not { } database) throw new ArgumentException("This backup does not hold the mail database.");
            using var start = database.Open();
            Span<byte> header = stackalloc byte[16];
            return start.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                   header.SequenceEqual("SQLite format 3\0"u8) ? "nothing" : "key";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ArgumentException($"The file cannot be read: {e.Message}");
        }
    }

    // The file meant by what was typed or picked; a data folder stands for the database in it.
    private static string Resolve(string? chosen)
    {
        var file = (chosen ?? "").Trim().Trim('"');
        if (Directory.Exists(file)) file = Path.Combine(file, "mail.db");
        return File.Exists(file) ? file : throw new ArgumentException("There is no such file.");
    }

    public static Source Open(OpenRequest request)
    {
        var file = Resolve(request.File);

        var folder = Directory.CreateTempSubdirectory(Prefix).FullName;
        FileStream? inUse = null;
        try
        {
            inUse = new FileStream(Path.Combine(folder, LockName), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var database = Path.Combine(folder, "mail.db");
                        var isBackup = IsBackup(file);
            var password = request.Password ?? "";
            BackupManifest? manifest = null;
            byte[]? carried = null;

            if (isBackup)
            {
                manifest = Unpack(file, password, folder, out carried);
                if (!File.Exists(database)) throw new ArgumentException("This backup does not hold the mail database.");
            }
            else
            {
                CopyShared(file, database);
                // Mail received shortly before a crash can still be in the log beside the database.
                if (File.Exists(file + "-wal")) CopyShared(file + "-wal", database + "-wal");
            }

            var key = Unlock(database, request, carried);
            if (manifest?.Base is { } needed)
            {
                var basePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, Path.GetFileName(needed));
                if (!File.Exists(basePath) && File.Exists(basePath + ".enc")) basePath += ".enc";
                if (!File.Exists(basePath))
                    throw new ArgumentException($"This is a differential backup. Put its full backup, {needed}, in the same folder.");
                var full = Path.Combine(folder, "base");
                var baseManifest = Unpack(basePath, password, full, out _);
                if (baseManifest.Generation != manifest.Generation || baseManifest.Base is not null)
                    throw new ArgumentException("The full backup does not match this differential one.");
                Restore.Combine(database, Path.Combine(full, "mail.db"), manifest.MaxMessageId, key);
                Directory.Delete(full, recursive: true);
            }

            var store = new MailStore(database, key);
            var summary = new
            {
                file,
                kind = manifest is null ? "Database" : manifest.Base is null ? "Full backup" : "Differential backup",
                created = manifest?.Created,
                server = manifest?.Hostname,
                site = manifest?.Site?.Domain,
                encrypted = key is not null,
                keepsMailPrivate = store.PrivacyLocked
            };
            return new Source(folder, inUse, database, key, store, summary);
        }
        catch
        {
            inUse?.Dispose();
            Remove(folder);
            throw;
        }
    }

    // Told by the first bytes (a zip archive, or a protected backup), whatever the file is called.
    private static bool IsBackup(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> start = stackalloc byte[5];
        var read = input.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        return read == 5 && (start.SequenceEqual("ASBK1"u8) || start.StartsWith("PK\u0003\u0004"u8));
    }

    // A server that is still running has the file open for writing, which File.Copy would not accept.
    private static void CopyShared(string from, string to)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output, 1 << 20);
    }

    private static BackupManifest Unpack(string file, string password, string folder, out byte[]? key)
    {
        try { return Restore.Extract(file, password, folder, out key, databaseOnly: true); }
        catch (CryptographicException) { throw new ArgumentException("The backup password is wrong, or the backup is damaged."); }
        catch (InvalidDataException e) { throw new ArgumentException($"The backup cannot be read: {e.Message}"); }
    }

    // The key may travel in the backup, be typed in from the recovery key, or come from a key file.
    private static byte[]? Unlock(string database, OpenRequest request, byte[]? carried)
    {
        if (SqliteDb.IsPlain(database)) return null;
        var keys = new List<byte[]>();
        if (carried is not null) keys.Add(carried);
        if (!string.IsNullOrWhiteSpace(request.Key))
            keys.Add(SiteKeys.FromRecovery(request.Key) ??
                     throw new ArgumentException("That is not a recovery key. It is 64 characters of 0-9 and A-F, with or without dashes."));
        if (!string.IsNullOrWhiteSpace(request.KeyFile)) keys.Add(ReadKeyFile(request.KeyFile.Trim().Trim('"')));
        if (keys.Count == 0) throw new ArgumentException("This database is encrypted. Enter its recovery key or choose its key file.");
        foreach (var key in keys)
            try
            {
                new SqliteDb(database, key).Dispose();
                return key;
            }
            catch (SqliteException) { }
        throw new ArgumentException("The key does not open this database. Check that it is the key of this site; the file may also be damaged.");
    }

    private static byte[] ReadKeyFile(string file)
    {
        if (!File.Exists(file)) throw new ArgumentException("There is no such key file.");
        if (new FileInfo(file).Length > 4096) throw new ArgumentException("That file is too large to be a key file.");
        var bytes = File.ReadAllBytes(file);
        // A text file holding the recovery key, a key file from Linux, or one sealed by Windows.
        if (SiteKeys.FromRecovery(System.Text.Encoding.UTF8.GetString(bytes).Trim('\uFEFF')) is { } typed) return typed;
        if (bytes.Length == SiteKeys.Length) return bytes;
        if (OperatingSystem.IsWindows())
            try
            {
                var key = ProtectedData.Unprotect(bytes, null, DataProtectionScope.LocalMachine);
                if (key.Length == SiteKeys.Length) return key;
            }
            catch (CryptographicException) { }
        throw new ArgumentException("That key file cannot be read here. A key file made on Windows only works on the computer that made it; use the recovery key instead.");
    }

    /// <summary>Asks the database to check itself.</summary>
    public List<string> Check()
    {
        using var db = new SqliteDb(_database, _key);
        return db.Query("PRAGMA quick_check(100)", r => r.Text(0));
    }

    public User User(long id) => Store.GetUser(id) ?? throw new ArgumentException("No such mailbox.");

    /// <summary>One message as plain text, for looking at.</summary>
    public object Message(long userId, long id)
    {
        var raw = Store.GetRaw(userId, id) ?? throw new ArgumentException("No such message.");
        using var mime = MimeMessage.Load(new MemoryStream(raw));
        var text = mime.TextBody ?? HtmlText.From(mime.HtmlBody) ?? "";
        return new
        {
            subject = mime.Subject,
            from = mime.From.ToString(),
            to = mime.To.ToString(),
            cc = mime.Cc.ToString(),
            date = mime.Date,
            text = text.Length > 200_000 ? text[..200_000] : text,
            attachments = mime.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name ?? "attachment").ToList()
        };
    }

    public void Dispose()
    {
        Store.Dispose();
        _lock.Dispose();
        Remove(Folder);
    }

    private static void Remove(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // removed at the next start
    }

    /// <summary>Removes the copies left behind by a run that was closed abruptly.</summary>
    public static void RemoveLeftovers()
    {
        foreach (var folder in Directory.GetDirectories(Path.GetTempPath(), Prefix + "*"))
        {
            try { new FileStream(Path.Combine(folder, LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; } // in use, or not ours
            Remove(folder);
        }
    }
}
