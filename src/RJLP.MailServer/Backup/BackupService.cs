using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Backup;

/// <summary>Describes the contents of a backup archive (manifest.json).</summary>
public sealed record BackupManifest(
    string Type, DateTime Created, string Hostname, List<string> Components, string? Base,
    long MaxMessageId, string? Generation, Dictionary<string, string> Files,
    Sites.SiteEntry? Site = null, List<string>? OtherSites = null);

/// <summary>A backup file in the destination folder.</summary>
public sealed record BackupFile(string Name, bool Full, DateTime Created, long Size, bool Encrypted, string? Base);

/// <summary>How far the running backup has got.</summary>
public sealed record BackupProgress(string Step, int Percent);

/// <summary>The outcome of the last backup run since the server started.</summary>
public sealed record BackupResult(DateTime Time, bool Ok, string Message);

/// <summary>
/// Makes full and differential backups, on demand and on a schedule, and prunes old ones.
/// <para>
/// A backup is a zip archive (optionally encrypted) of the chosen components. A differential one differs only
/// in the database: the content of messages that the last full backup already holds is left out, so it
/// contains all other data plus the mail received since. Restoring needs the differential and its full.
/// </para>
/// </summary>
public sealed partial class BackupService(ServerOptions options, MailStore store, ILogger<BackupService> log) : BackgroundService
{
    private const string Stamp = "yyyyMMdd-HHmmss";
    private readonly SemaphoreSlim _busy = new(1, 1);

    [GeneratedRegex(@"^rjlp-mail-(full|diff)-(\d{8}-\d{6})(?:-of-(\d{8}-\d{6}))?\.(zip|zip\.enc)$")]
    private static partial Regex NamePattern();

    /// <summary>The last run since start-up.</summary>
    public BackupResult? LastResult { get; private set; }

    /// <summary>True while a backup is being written.</summary>
    public bool Running => _busy.CurrentCount == 0;

    /// <summary>What the running backup is doing, or null when none runs.</summary>
    public BackupProgress? Progress { get; private set; }

    private void Report(string step, int percent) => Progress = new BackupProgress(step, percent);

    // Does one part of a backup, moving the figure from one value to another by how far "done" says it has got.
    private void Watch(string step, int from, int to, Func<double> done, Action work)
    {
        Report(step, from);
        using var timer = new Timer(_ =>
        {
            try { Report(step, from + (int)((to - from) * Math.Clamp(done(), 0, 1))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // not there yet
        }, null, 300, 300);
        work();
    }

    private static double Share(string file, long of) => of > 0 ? (double)new FileInfo(file).Length / of : 0;

    /// <summary>The destination folder in effect.</summary>
    public static string Destination(ServerOptions options) => options.Backup.Directory.Length > 0
        ? OwnFolder(options, options.Backup.Directory) : Path.Combine(options.DataDirectory, "backups");

    // In a place that was chosen, a further site keeps to a folder named after its domain, so that sites given the
    // same place neither see, overwrite nor prune one another's backups.
    internal static string OwnFolder(ServerOptions options, string folder) =>
        options.IsSite ? Path.Combine(folder, options.Domains[0]) : folder;

    internal static FtpOptions OwnFtp(ServerOptions options, FtpOptions ftp)
    {
        if (!options.IsSite) return ftp;
        var folder = ftp.Folder.TrimEnd('/');
        return new FtpOptions
        {
            Host = ftp.Host, Port = ftp.Port, Security = ftp.Security, User = ftp.User, Password = ftp.Password, Fingerprint = ftp.Fingerprint,
            Folder = folder.Length == 0 && !ftp.Folder.StartsWith('/') ? options.Domains[0] : $"{folder}/{options.Domains[0]}"
        };
    }

    private S3Options OwnS3(S3Options s3) => !options.IsSite ? s3 : new S3Options
    {
        Endpoint = s3.Endpoint, Region = s3.Region, Bucket = s3.Bucket, AccessKey = s3.AccessKey, SecretKey = s3.SecretKey,
        Prefix = $"{s3.Prefix.Trim('/')}/{options.Domains[0]}".TrimStart('/')
    };

    /// <summary>Backups in the destination folder, newest first.</summary>
    public List<BackupFile> List()
    {
        var folder = Destination(options);
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).GetFiles("*-*").Select(Describe).OfType<BackupFile>()
            .OrderByDescending(b => b.Created).ThenBy(b => b.Full).ToList();
    }

    private static BackupFile? Describe(FileInfo file)
    {
        var match = NamePattern().Match(file.Name);
        if (!match.Success || !TryStamp(match.Groups[2].Value, out var created)) return null;
        return new BackupFile(file.Name, match.Groups[1].Value == "full", created, file.Length,
            match.Groups[4].Value.EndsWith("enc"), match.Groups[3].Success ? match.Groups[3].Value : null);
    }

    private static bool TryStamp(string text, out DateTime time) => DateTime.TryParseExact(text, Stamp, CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time);

    /// <summary>The path of a listed backup. Only names of the expected form are accepted.</summary>
    public string PathOf(string name) =>
        NamePattern().IsMatch(name) && File.Exists(Path.Combine(Destination(options), name))
            ? Path.Combine(Destination(options), name)
            : throw new ArgumentException("No such backup.");

    /// <summary>Removes one backup; removing a full one also removes the differentials that depend on it.</summary>
    public void Delete(string name)
    {
        var path = PathOf(name);
        var match = NamePattern().Match(name);
        if (match.Groups[1].Value == "full")
            foreach (var dependent in List().Where(b => !b.Full && b.Base == match.Groups[2].Value))
                File.Delete(Path.Combine(Destination(options), dependent.Name));
        File.Delete(path);
    }

    /// <summary>Creates a backup now. A differential one becomes full when there is no usable full backup.</summary>
    public async Task<BackupFile> CreateAsync(bool full, CancellationToken stop = default)
    {
        if (!await _busy.WaitAsync(0, stop)) throw new ArgumentException("A backup is already running.");
        try
        {
            Report("Starting", 0);
            var file = await Task.Run(() => Create(full), stop);
            log.LogInformation("Backup {Name} written ({Size} bytes)", file.Name, file.Size);
            try
            {
                var copies = await CopyElsewhereAsync(file.Name, stop);
                LastResult = new BackupResult(DateTime.UtcNow, true, $"Wrote {file.Name} and checked that it can be read{copies}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The local backup stands; what failed is the check or a copy.
                LastResult = new BackupResult(DateTime.UtcNow, false, $"Wrote {file.Name}, but: {ex.Message}");
                log.LogError("Backup {Name} could not be checked or copied: {Error}", file.Name, ex.Message);
            }
            return file;
        }
        catch (Exception ex)
        {
            LastResult = new BackupResult(DateTime.UtcNow, false, ex.Message);
            log.LogError("Backup failed: {Error}", ex.Message);
            throw;
        }
        finally
        {
            Progress = null;
            _busy.Release();
        }
    }

    // Reads the new backup back, then puts it wherever else it is wanted.
    private async Task<string> CopyElsewhereAsync(string name, CancellationToken stop)
    {
        var settings = options.Backup;
        var path = Path.Combine(Destination(options), name);
        Report("Checking that it can be read", 75);
        await Task.Run(() => RemoteCopy.Verify(path, settings.Passphrase, options.DataDirectory), stop);
        var places = new[] { settings.CopyTo, settings.Ftp.Host, settings.S3.Endpoint }.Count(p => p.Length > 0);
        var place = 0;
        int Reached(int finished) => 85 + 15 * finished / Math.Max(1, places);
        var done = "";
        var failed = new List<string>();
        // One place being out of reach does not keep the backup from the others.
        async Task Send(bool wanted, string where, string success, Func<Task> send)
        {
            if (!wanted) return;
            Report($"Copying to {where}", Reached(place++));
            try
            {
                await send();
                done += $"; {success}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                failed.Add($"{where}: {(ex is OperationCanceledException ? "Timed out." : ex.Message)}");
            }
        }
        // A backup holds all mail and private keys, so it does not leave the building readable.
        void Sealed(string where)
        {
            if (settings.Passphrase.Length == 0) throw new InvalidOperationException($"Set a passphrase to upload backups {where}.");
        }
        await Send(settings.CopyTo.Length > 0, settings.CopyTo, $"copied to {settings.CopyTo}", () => Task.Run(() =>
        {
            using var share = NetworkShare.Open(settings.CopyTo, settings.CopyUser, settings.CopyPassword);
            var copy = OwnFolder(options, settings.CopyTo);
            var target = Path.Combine(copy, Path.GetFileName(path)) + ".partial";
            var size = new FileInfo(path).Length;
            Watch($"Copying to {settings.CopyTo}", Reached(place - 1), Reached(place), () => Share(target, size),
                () => RemoteCopy.ToFolder(path, copy));
            PruneFolder(copy);
        }, stop));
        await Send(settings.Ftp.Host.Length > 0, "FTP", $"uploaded to {settings.Ftp.Host} over {(settings.Ftp.Security == "sftp" ? "SFTP" : "FTP")}", () =>
        {
            Sealed("over FTP");
            return RemoteCopy.ToFtpAsync(path, OwnFtp(options, settings.Ftp), Surplus, stop);
        });
        await Send(settings.S3.Endpoint.Length > 0, "Cloud storage", "uploaded to cloud storage", () =>
        {
            Sealed("to cloud storage");
            return RemoteCopy.ToS3Async(path, OwnS3(settings.S3), stop);
        });
        return failed.Count == 0 ? done : throw new IOException(string.Join(" ", failed));
    }

    // Copies elsewhere keep as many full backups as this server does. Only names of our own form are touched.
    private IEnumerable<string> Surplus(IEnumerable<string> names)
    {
        var files = names.Select(n => NamePattern().Match(n)).Where(m => m.Success).ToList();
        var old = files.Where(m => m.Groups[1].Value == "full").OrderByDescending(m => m.Groups[2].Value, StringComparer.Ordinal)
            .Skip(Math.Max(1, options.Backup.KeepFull)).ToList();
        var stamps = old.Select(m => m.Groups[2].Value).ToHashSet();
        return old.Concat(files.Where(m => m.Groups[3].Success && stamps.Contains(m.Groups[3].Value))).Select(m => m.Value);
    }

    private void PruneFolder(string folder)
    {
        foreach (var name in Surplus(new DirectoryInfo(folder).GetFiles("*-*").Select(f => f.Name)).ToList())
            File.Delete(Path.Combine(folder, name));
    }

    private BackupFile Create(bool full)
    {
        var settings = options.Backup;
        var components = new List<string>();
        if (settings.Configuration) components.Add("configuration");
        if (settings.Mailboxes) components.Add("mailboxes");
        if (settings.System) components.Add("system");
        if (components.Count == 0) throw new ArgumentException("Choose something to back up.");

        var folder = Destination(options);
        Directory.CreateDirectory(folder);
        var baseline = full ? null : Baseline(folder);
        full = baseline is null;

        // Unencrypted working files stay in the data directory, not in the (possibly shared) destination.
        var work = Path.Combine(options.DataDirectory, "backup-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var created = DateTime.UtcNow;
            string Name() => $"rjlp-mail-{(full ? "full" : "diff")}-{created.ToString(Stamp, CultureInfo.InvariantCulture)}" +
                             (full ? "" : $"-of-{baseline!.Stamp}") + (settings.Passphrase.Length > 0 ? ".zip.enc" : ".zip");
            while (File.Exists(Path.Combine(folder, Name()))) created = created.AddSeconds(1);

            long maxId = 0;
            var taken = DateTime.UtcNow.Ticks;
            var archive = Path.Combine(work, "backup.zip");
            var files = new Dictionary<string, string>();
            long total = 0, packed = 0;
            // As CreateEntryFromFile, counting what has gone in.
            void Add(ZipArchive zip, string path, string name)
            {
                var entry = zip.CreateEntry(name);
                entry.LastWriteTime = File.GetLastWriteTime(path);
                using var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var to = entry.Open();
                var buffer = new byte[1 << 17];
                for (int read; (read = from.Read(buffer)) > 0;)
                {
                    to.Write(buffer, 0, read);
                    packed += read;
                    if (total > 0) Report("Compressing", 25 + (int)(40 * Math.Min(1.0, (double)packed / total)));
                }
            }
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                if (settings.Mailboxes)
                {
                    var copy = Path.Combine(work, "mail.db");
                    var source = ServerHost.DatabaseFile(options);
                    var expected = new FileInfo(source).Length;
                    Watch("Copying the database", 0, 25, () => Share(copy, expected),
                        () => Snapshot(source, copy, options.DatabaseKey));
                    using (var db = new SqliteDb(copy, options.DatabaseKey))
                    {
                        // The search index is rebuilt after a restore, so backups need not carry it.
                        MailStore.RemoveSearchIndex(db);
                        maxId = db.Query("SELECT COALESCE(MAX(id),0) FROM messages", r => r.Long(0))[0];
                        if (!full)
                        {
                            // Content that was edited since the full backup (a draft) stays in this one.
                            db.Execute("UPDATE messages SET raw=x'', body_text='' WHERE id<=? AND revised<=?",
                                baseline!.MaxMessageId, baseline.Taken);
                        }
                        db.Script("VACUUM"); // give back the room those took: encrypted empty pages do not compress
                        db.Script("PRAGMA journal_mode=DELETE"); // fold the log into the one file that is archived
                    }
                    var linked = CleanupService.LinkFolder(options);
                    total = new FileInfo(copy).Length + (Directory.Exists(linked) ? Directory.GetFiles(linked).Sum(f => new FileInfo(f).Length) : 0);
                    Add(zip, copy, "database/mail.db");
                    // Download links for large files: the database knows them, the files are beside it.
                    var links = CleanupService.LinkFolder(options);
                    if (Directory.Exists(links))
                        foreach (var link in Directory.GetFiles(links))
                            Add(zip, link, LinkPrefix + Path.GetFileName(link));
                    // The database's key, only ever inside a file protected by a passphrase.
                    if (settings.Passphrase.Length > 0 && options.DatabaseKey is { } key) AddKey(zip, key);
                }
                if (settings.Configuration && File.Exists(options.ConfigFile))
                    zip.CreateEntryFromFile(options.ConfigFile, "config/rjlp-mail-server.json");
                if (settings.System)
                {
                    var number = 0;
                    foreach (var source in SystemFiles())
                    {
                        var entry = $"system/{++number}-{Path.GetFileName(source)}";
                        zip.CreateEntryFromFile(source, entry);
                        files[entry] = source;
                    }
                }
                var registry = Sites.SiteHost.Registry(options.KeyOptions ?? options);
                var manifest = new BackupManifest(full ? "full" : "differential", created, options.Hostname, components,
                    baseline?.Name, maxId, store.GetMeta("generation"), files,
                    options.IsSite ? registry.FirstOrDefault(e => e.Id == options.SiteId) : null,
                    !options.IsSite && registry.Count > 0 ? registry.Select(e => e.Domain).ToList() : null);
                using var stream = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(stream, manifest);
            }

            var target = Path.Combine(folder, Name());
            var partial = target + ".partial";
            var mode = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) mode.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            using (var input = File.OpenRead(archive))
            using (var output = new FileStream(partial, mode))
            {
                var length = input.Length;
                Watch(settings.Passphrase.Length > 0 ? "Encrypting" : "Writing", 65, 75, () => Share(partial, length), () =>
                {
                    if (settings.Passphrase.Length > 0) BackupCrypto.Encrypt(input, output, settings.Passphrase);
                    else input.CopyTo(output);
                });
            }
            File.Move(partial, target);

            if (full && settings.Mailboxes)
                store.SetMeta("backup.base", JsonSerializer.Serialize(new Base(Path.GetFileName(target),
                    created.ToString(Stamp, CultureInfo.InvariantCulture), maxId, store.GetMeta("generation")!, PassphraseMark(), taken)));
            Prune();
            return Describe(new FileInfo(target))!;
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    internal const string KeyEntry = "keys/database.key", LinkPrefix = "links/";

    private static void AddKey(ZipArchive zip, byte[] key)
    {
        using var writer = new StreamWriter(zip.CreateEntry(KeyEntry).Open());
        writer.Write(Sites.SiteKeys.Recovery(key));
    }

    /// <summary>
    /// Makes a download of a backup that is not protected: the same contents and the database's key, encrypted with
    /// the given passphrase, so that it can be restored on any computer. The stored backup is left as it is.
    /// </summary>
    public string ProtectedCopy(string name, string passphrase)
    {
        var source = PathOf(name);
        if (BackupCrypto.IsEncrypted(source)) throw new ArgumentException("That backup already has a passphrase.");
        if (passphrase.Length < 10) throw new ArgumentException("Use a password of at least 10 characters.");
        foreach (var old in Directory.GetFiles(options.DataDirectory, "download-*.tmp"))
            if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-1))
                try { File.Delete(old); }
                catch (IOException) { } // being downloaded
        var id = Guid.NewGuid().ToString("N");
        var work = Path.Combine(options.DataDirectory, "backup-work-" + id);
        Directory.CreateDirectory(work);
        try
        {
            var archive = Path.Combine(work, "backup.zip");
            using (var from = ZipFile.OpenRead(source))
            using (var to = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                foreach (var entry in from.Entries.Where(e => e.FullName != KeyEntry))
                {
                    using var input = entry.Open();
                    using var output = to.CreateEntry(entry.FullName).Open();
                    input.CopyTo(output);
                }
                if (from.GetEntry("database/mail.db") is { } database && options.DatabaseKey is { } key)
                {
                    var copy = Path.Combine(work, "mail.db");
                    database.ExtractToFile(copy);
                    if (!SqliteDb.IsPlain(copy))
                    {
                        Sites.SiteDatabase.EnsureReadable(copy, key);
                        AddKey(to, key);
                    }
                }
            }
            using var plain = File.OpenRead(archive);
            using var sealedFile = File.Create(DownloadFile(id));
            BackupCrypto.Encrypt(plain, sealedFile, passphrase);
            return id;
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private string DownloadFile(string id) => Path.Combine(options.DataDirectory, $"download-{id}.tmp");

    /// <summary>A protected copy made by <see cref="ProtectedCopy"/>. It is removed once it has been read.</summary>
    public FileStream OpenDownload(string id) =>
        Guid.TryParseExact(id, "N", out _) && File.Exists(DownloadFile(id))
            ? new FileStream(DownloadFile(id), FileMode.Open, FileAccess.Read, FileShare.None, 65536, FileOptions.DeleteOnClose)
            : throw new ArgumentException("That download is no longer there. Make it again.");

    private sealed record Base(string Name, string Stamp, long MaxMessageId, string Generation, string Passphrase, long Taken);

    /// <summary>
    /// Tells whether the passphrase changed, without storing it. A differential backup and its full one are
    /// restored with a single passphrase, so a change calls for a new full backup.
    /// </summary>
    private string PassphraseMark() => options.Backup.Passphrase.Length == 0 ? "" : Convert.ToHexString(
        Rfc2898DeriveBytes.Pbkdf2(options.Backup.Passphrase, Encoding.UTF8.GetBytes(store.GetMeta("generation")!),
            100_000, HashAlgorithmName.SHA256, 16));

    /// <summary>The full backup a differential can build on, if it still exists and matches this database.</summary>
    private Base? Baseline(string folder) =>
        store.GetMeta("backup.base") is { } json && JsonSerializer.Deserialize<Base>(json) is { } saved &&
        saved.Generation == store.GetMeta("generation") && saved.Passphrase == PassphraseMark() &&
        File.Exists(Path.Combine(folder, saved.Name)) ? saved : null;

    /// <summary>A consistent copy made on a second connection, so the server keeps working meanwhile.</summary>
    private static void Snapshot(string database, string copy, byte[]? key)
    {
        // The copy is encrypted with the same key.
        using var db = new SqliteDb(database, key);
        db.Execute("VACUUM INTO ?", copy);
    }

    /// <summary>Certificates and keys that exist, wherever they are kept.</summary>
    private IEnumerable<string> SystemFiles()
    {
        var data = options.DataDirectory;
        return new[] { "selfsigned.pfx", "server-certificate.pfx", "dkim.pem", "request.key", Storage.TraceCipher.FileName }.Select(n => Path.Combine(data, n))
            .Concat(Directory.GetFiles(data, "acme-account-*.pem"))
            .Concat([options.Tls.CertificateFile, options.Tls.KeyFile, options.Outbound.DkimKeyFile, options.Acme.TrustedRootFile])
            .Where(f => f.Length > 0 && File.Exists(f))
            .Select(Path.GetFullPath).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    private void Prune()
    {
        var keep = Math.Max(1, options.Backup.KeepFull);
        foreach (var old in List().Where(b => b.Full).Skip(keep)) Delete(old.Name);
    }

    // ---- schedule ----

    /// <summary>The most recent moment at or before "now" at which a schedule was due, in local time.</summary>
    public static DateTime? LastDue(BackupSchedule schedule, DateTime now)
    {
        if (!schedule.Enabled || !TimeOnly.TryParseExact(schedule.Time, "HH:mm", out var time)) return null;
        for (var back = 0; back <= 7; back++)
        {
            var moment = now.Date.AddDays(-back) + time.ToTimeSpan();
            if (moment <= now && schedule.Days.Contains(moment.DayOfWeek)) return moment;
        }
        return null;
    }

    /// <summary>The next moment after "now" at which a schedule is due.</summary>
    public static DateTime? NextDue(BackupSchedule schedule, DateTime now)
    {
        if (!schedule.Enabled || !TimeOnly.TryParseExact(schedule.Time, "HH:mm", out var time)) return null;
        for (var ahead = 0; ahead <= 7; ahead++)
        {
            var moment = now.Date.AddDays(ahead) + time.ToTimeSpan();
            if (moment > now && schedule.Days.Contains(moment.DayOfWeek)) return moment;
        }
        return null;
    }

    /// <summary>Records that the schedule was changed, so that times before the change are not caught up.</summary>
    public void ScheduleChanged() => store.SetMeta("backup.since", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

    private DateTime Recorded(string key) => store.GetMeta(key) is { } text
        ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : DateTime.MinValue;

    /// <summary>Runs whatever is due, including runs missed while the server was off.</summary>
    public async Task RunDueAsync(DateTime nowUtc, CancellationToken stop = default)
    {
        if (store.GetMeta("backup.since") is null) ScheduleChanged();
        var local = nowUtc.ToLocalTime();
        bool Due(BackupSchedule schedule, string key)
        {
            if (LastDue(schedule, local) is not { } moment) return false;
            var utc = moment.ToUniversalTime();
            return utc > Recorded(key) && utc > Recorded("backup.since");
        }
        var full = Due(options.Backup.Full, "backup.last.full");
        if (!full && !Due(options.Backup.Differential, "backup.last.diff")) return;

        // Recorded before running: a failing backup is reported and tried at its next time, not every few seconds.
        var now = nowUtc.ToString("O", CultureInfo.InvariantCulture);
        if (full) store.SetMeta("backup.last.full", now);
        store.SetMeta("backup.last.diff", now);
        try { await CreateAsync(full, stop); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* logged and reported by CreateAsync */ }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                try { await RunDueAsync(DateTime.UtcNow, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Backup schedule failed"); }
        }
        catch (OperationCanceledException) { }
    }
}
