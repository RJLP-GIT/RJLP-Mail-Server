using System.IO.Compression;
using System.Text.Json;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Backup;

/// <summary>
/// Restores a backup in two steps: <see cref="Prepare"/> unpacks and checks it (the server may be running),
/// and <see cref="Apply"/> puts the result in place while the server is stopped. Files that are replaced are
/// kept with the suffix ".before-restore".
/// </summary>
public static class Restore
{
    /// <summary>Held open by a running server, so that a restore cannot change its files underneath it.</summary>
    public static FileStream LockData(ServerOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        try { return new FileStream(Path.Combine(options.DataDirectory, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("The server is running with this data directory. Stop it first."); }
    }

    private static string Staging(ServerOptions options) => Path.Combine(options.DataDirectory, "restore-pending");

    /// <summary>Unpacks a backup, and for a differential one combines it with its full backup.</summary>
    public static BackupManifest Prepare(ServerOptions options, string file, string passphrase, ICollection<string> components)
    {
        var staging = Staging(options);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            var manifest = Extract(file, passphrase, staging, out var carried);
            // A backup that brings its own key opens anywhere, so it is accepted only by the site it was made in.
            var here = options.IsSite ? options.Domains[0] : "";
            if (carried is not null && !string.Equals(manifest.Site?.Domain ?? "", here, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(manifest.Site is { } from
                    ? $"This backup is of the site {from.Domain}. Restore it there."
                    : "This backup is of the first site. Restore it there.");
            var key = carried ?? options.DatabaseKey;
            var staged = Path.Combine(staging, "mail.db");
            var chosen = manifest.Components.Where(components.Contains).ToList();
            if (chosen.Count == 0) throw new ArgumentException("The backup does not contain what was chosen.");

            if (manifest.Base is not null && chosen.Contains("mailboxes"))
            {
                // The base must lie beside the differential; its name comes from the archive, so take no path from it.
                var basePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, Path.GetFileName(manifest.Base));
                // A downloaded copy that was given a password is named .enc.
                if (!File.Exists(basePath) && File.Exists(basePath + ".enc")) basePath += ".enc";
                if (!File.Exists(basePath)) throw new ArgumentException($"This differential backup also needs {manifest.Base} in the same folder.");
                var full = Path.Combine(staging, "base");
                var baseManifest = Extract(basePath, passphrase, full, out _);
                if (baseManifest.Generation != manifest.Generation || baseManifest.Base is not null)
                    throw new ArgumentException("The full backup does not match this differential one.");
                Sites.SiteDatabase.EnsureReadable(staged, key);
                Combine(staged, Path.Combine(full, "mail.db"), manifest.MaxMessageId, key);
                Directory.Delete(full, recursive: true);
            }
            Sites.SiteDatabase.EnsureReadable(staged, key);
            if (carried is not null && chosen.Contains("mailboxes") && File.Exists(staged) && !SqliteDb.IsPlain(staged))
            {
                // This computer keeps its own key; one that has none yet takes the backup's.
                if (options.DatabaseKey is null)
                {
                    Sites.SiteKeys.Write(Sites.SiteKeys.Folder(options.KeyOptions ?? options),
                        options.IsSite ? options.SiteId : Sites.SiteDatabase.FirstSite, carried);
                    options.DatabaseKey = carried;
                }
                else if (!carried.AsSpan().SequenceEqual(options.DatabaseKey)) SqliteDb.Rekey(staged, carried, options.DatabaseKey);
            }
            File.WriteAllText(Path.Combine(staging, "ready.json"), JsonSerializer.Serialize(manifest with { Components = chosen }));
            return manifest;
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    /// <summary>Extracts only the entries a backup is expected to have, under names chosen here.</summary>
    internal static BackupManifest Extract(string file, string passphrase, string folder, out byte[]? key, bool databaseOnly = false)
    {
        key = null;
        Directory.CreateDirectory(folder);
        var archive = file;
        if (BackupCrypto.IsEncrypted(file))
        {
            if (passphrase.Length == 0) throw new ArgumentException("This backup is encrypted. A passphrase is needed.");
            archive = Path.Combine(folder, "decrypted.zip");
            using var input = File.OpenRead(file);
            using var output = File.Create(archive);
            BackupCrypto.Decrypt(input, output, passphrase);
        }
        BackupManifest manifest;
        using (var zip = ZipFile.OpenRead(archive))
        {
            using (var stream = (zip.GetEntry("manifest.json") ?? throw new InvalidDataException("This is not a backup of this server.")).Open())
                manifest = JsonSerializer.Deserialize<BackupManifest>(stream)!;
            zip.GetEntry("database/mail.db")?.ExtractToFile(Path.Combine(folder, "mail.db"));
            if (zip.GetEntry(BackupService.KeyEntry) is { } carried)
            {
                using var reader = new StreamReader(carried.Open());
                key = Sites.SiteKeys.FromRecovery(reader.ReadToEnd());
            }
            foreach (var link in databaseOnly ? [] : zip.Entries.Where(e => e.FullName.StartsWith(BackupService.LinkPrefix, StringComparison.Ordinal)))
            {
                Directory.CreateDirectory(Path.Combine(folder, "links"));
                if (SafeName(link.FullName) is { Length: > 0 } name and not ("." or ".."))
                    link.ExtractToFile(Path.Combine(folder, "links", name));
            }
            if (!databaseOnly) zip.GetEntry("config/rjlp-mail-server.json")?.ExtractToFile(Path.Combine(folder, "rjlp-mail-server.json"));
            foreach (var entry in databaseOnly ? [] : manifest.Files.Keys.ToList())
                zip.GetEntry(entry)?.ExtractToFile(Path.Combine(folder, "system-" + SafeName(entry)));
        }
        if (archive != file) File.Delete(archive);
        return manifest;
    }

    /// <summary>What a backup says it is, without unpacking it for a restore.</summary>
    public static BackupManifest Peek(ServerOptions options, string file, string passphrase)
    {
        var folder = Path.Combine(options.DataDirectory, "backup-work-" + Guid.NewGuid().ToString("N"));
        try { return Extract(file, passphrase, folder, out _, databaseOnly: true); }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static string SafeName(string entry) => Path.GetFileName(entry.Replace('\\', '/'));

    internal static void Combine(string differential, string full, long maxId, byte[]? key)
    {
        using var db = new SqliteDb(differential, SqliteDb.KeyFor(differential, key));
        db.Execute("ATTACH DATABASE ? AS base", full);
        db.Execute("UPDATE messages SET raw=COALESCE((SELECT b.raw FROM base.messages b WHERE b.id=messages.id), raw), " +
                   "body_text=COALESCE((SELECT b.body_text FROM base.messages b WHERE b.id=messages.id), body_text) WHERE id<=? AND length(raw)=0", maxId);
        var missing = db.Query("SELECT COUNT(*) FROM messages WHERE length(raw)=0", r => r.Long(0))[0];
        db.Script("DETACH DATABASE base");
        if (missing > 0) throw new InvalidDataException($"The full backup is missing {missing} message(s) this differential one relies on.");
    }

    /// <summary>True if a prepared restore is waiting to be applied.</summary>
    public static bool IsPending(ServerOptions options) => File.Exists(Path.Combine(Staging(options), "ready.json"));

    /// <summary>Puts a prepared restore in place. The server must not be running. Returns what was restored.</summary>
    public static List<string> Apply(ServerOptions options)
    {
        var staging = Staging(options);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(staging, "ready.json")))!;
        var done = new List<string>();
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // original path -> restored path

        if (manifest.Components.Contains("system"))
        {
            foreach (var (entry, original) in manifest.Files)
            {
                var source = Path.Combine(staging, "system-" + SafeName(entry));
                if (!File.Exists(source)) continue;
                // Always written inside the data directory: an archive must not be able to name a place to write to.
                var name = SafeName(original);
                if (name is "" or "." or ".." or "mail.db" or "server.lock") continue;
                var target = Path.Combine(options.DataDirectory, name);
                Replace(source, target);
                moved[original] = target;
            }
            done.Add("certificates and keys");
        }

        var database = ServerHost.DatabaseFile(options);
        if (manifest.Components.Contains("mailboxes") && File.Exists(Path.Combine(staging, "mail.db")))
        {
            if (File.Exists(database))
                using (var current = new SqliteDb(database, SqliteDb.KeyFor(database, options.DatabaseKey)))
                    current.Script("PRAGMA wal_checkpoint(TRUNCATE)");
            var staged = Path.Combine(staging, "mail.db");
            // A backup made before encryption is encrypted on the way in; one sealed with another key is refused.
            if (options.DatabaseKey is { } key)
            {
                if (SqliteDb.IsPlain(staged)) SqliteDb.Encrypt(staged, key);
                else new SqliteDb(staged, key).Dispose();
            }
            File.Delete(database + "-wal");
            File.Delete(database + "-shm");
            Replace(Path.Combine(staging, "mail.db"), database);
            using (var store = new MailStore(database, options.DatabaseKey))
            {
                // Message ids will be handed out again from here, so earlier full backups no longer fit.
                store.SetMeta("generation", Guid.NewGuid().ToString("N"));
                store.ForgetSyncStates(); // phones then download afresh instead of trusting newer sync keys
            }
            var links = Path.Combine(staging, "links");
            if (Directory.Exists(links))
            {
                Directory.CreateDirectory(CleanupService.LinkFolder(options));
                foreach (var link in Directory.GetFiles(links))
                    File.Move(link, Path.Combine(CleanupService.LinkFolder(options), Path.GetFileName(link)), overwrite: true);
            }
            done.Add("mailboxes");
        }

        var config = Path.Combine(staging, "rjlp-mail-server.json");
        if (manifest.Components.Contains("configuration") && File.Exists(config) && options.ConfigFile.Length > 0)
        {
            var restored = ConfigFile.Parse(File.ReadAllText(config));
            var current = ConfigFile.ReadRaw(options);
            restored.DataDirectory = current.DataDirectory; // this machine's layout stays
            string Path_(string path)
            {
                if (path.Length == 0) return "";
                var name = SafeName(path);
                var match = moved.FirstOrDefault(m => SafeName(m.Key).Equals(name, StringComparison.OrdinalIgnoreCase));
                return match.Value ?? path;
            }
            restored.Tls.CertificateFile = Path_(restored.Tls.CertificateFile);
            restored.Tls.KeyFile = Path_(restored.Tls.KeyFile);
            restored.Outbound.DkimKeyFile = Path_(restored.Outbound.DkimKeyFile);
            restored.Acme.TrustedRootFile = Path_(restored.Acme.TrustedRootFile);
            ConfigFile.Save(options.ConfigFile, restored);
            done.Add("configuration");
        }
        Directory.Delete(staging, recursive: true);
        return done;
    }

    private static void Replace(string source, string target)
    {
        if (File.Exists(target)) File.Move(target, target + ".before-restore", overwrite: true);
        File.Move(source, target);
    }
}
