using RJLP.MailServer.Backup;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>Backup settings from the web page. An empty passphrase keeps the stored one unless the flag is set.</summary>
public sealed record BackupUpdate(BackupOptions? Settings, bool ClearPassphrase);
/// <summary>Starts a backup.</summary>
public sealed record BackupRequest(bool Full);
/// <summary>The password to protect a download with.</summary>
public sealed record DownloadRequest(string? Password);
/// <summary>Restores a listed backup; the administrator's password confirms it.</summary>
public sealed record RestoreRequest(string? Name, string? Password, string? Passphrase, List<string>? Components);

/// <summary>API routes for backups, restore and mailbox export.</summary>
public static partial class AdminApi
{
    // "\\server\share\folder" and another folder on the same computer.
    private static bool SameServer(string a, string b)
    {
        static string Server(string path) => path.TrimStart('\\').Split('\\')[0];
        return Server(a).Equals(Server(b), StringComparison.OrdinalIgnoreCase);
    }

    private static void MapBackups(RouteGroupBuilder api)
    {
        api.MapGet("/backups", (ServerOptions options, BackupService backups) =>
        {
            var settings = ConfigFile.ReadRaw(options).Backup;
            var hasPassphrase = settings.Passphrase.Length > 0;
            settings.Passphrase = ""; // never sent to the browser
            var hasSecretKey = settings.S3.SecretKey.Length > 0;
            settings.S3.SecretKey = "";
            var hasCopyPassword = settings.CopyPassword.Length > 0;
            var hasFtpPassword = settings.Ftp.Password.Length > 0;
            settings.CopyPassword = settings.Ftp.Password = "";
            var now = DateTime.Now;
            return Results.Json(new
            {
                settings, hasPassphrase, hasSecretKey, hasCopyPassword, hasFtpPassword,
                shareSignIn = OperatingSystem.IsWindows(),
                destination = BackupService.Destination(options),
                nextFull = BackupService.NextDue(options.Backup.Full, now)?.ToUniversalTime(),
                nextDifferential = BackupService.NextDue(options.Backup.Differential, now)?.ToUniversalTime(),
                backups.Running, last = backups.LastResult,
                files = backups.List()
            });
        });

        api.MapGet("/backups/progress", (BackupService backups) =>
        {
            var now = backups.Progress;
            return Results.Json(new { backups.Running, step = now?.Step, percent = now?.Percent });
        });

        api.MapPut("/backups/settings", async (BackupUpdate update, HttpContext http, ServerOptions options, BackupService backups) =>
        {
            if (update.Settings is not { } next) return Fail("No settings received.");
            var raw = ConfigFile.ReadRaw(options);
            if (next.Passphrase.Length == 0 && !update.ClearPassphrase) next.Passphrase = raw.Backup.Passphrase;
            next.Directory = next.Directory.Trim();
            next.CopyTo = next.CopyTo.Trim();
            next.S3.Endpoint = next.S3.Endpoint.Trim();
            // An empty password keeps the stored one, but never hands it to a different account or computer.
            next.CopyUser = next.CopyUser.Trim();
            if (next.CopyUser.Length == 0) next.CopyPassword = "";
            else if (next.CopyPassword.Length == 0 && next.CopyUser == raw.Backup.CopyUser && SameServer(next.CopyTo, raw.Backup.CopyTo))
                next.CopyPassword = raw.Backup.CopyPassword;
            if (next.CopyUser.Length > 0 && NetworkShare.Refusal(next.CopyTo) is { } refused) return Fail(refused);
            if (next.CopyUser.Length > 0 && next.CopyPassword.Length == 0) return Fail("Enter the password for the network share.");

            var ftp = next.Ftp;
            (ftp.Host, ftp.User, ftp.Folder, ftp.Fingerprint) = (ftp.Host.Trim(), ftp.User.Trim(), ftp.Folder.Trim(), ftp.Fingerprint.Trim());
            if (ftp.Password.Length == 0 && ftp.User == raw.Backup.Ftp.User && ftp.Host == raw.Backup.Ftp.Host)
                ftp.Password = raw.Backup.Ftp.Password;
            if (ftp.Host.Length > 0)
            {
                if (Uri.CheckHostName(ftp.Host) == UriHostNameType.Unknown)
                    return Fail("Give the FTP server's name or address only, such as nas.example.com.");
                if (ftp.Port is < 1 or > 65535) return Fail("The FTP port must be between 1 and 65535.");
                if (ftp.Security is not ("explicit" or "implicit" or "none" or "sftp")) return Fail("Choose how the FTP connection is encrypted.");
                if (ftp.User.Length == 0 || ftp.Password.Length == 0) return Fail("FTP needs a user name and a password.");
                if (next.Passphrase.Length == 0) return Fail("Set a passphrase to upload backups over FTP.");
            }
            if (next.S3.SecretKey.Length == 0) next.S3.SecretKey = raw.Backup.S3.SecretKey;
            if (next.S3.Endpoint.Length > 0)
            {
                if (!Uri.TryCreate(next.S3.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps && !endpoint.IsLoopback)
                    return Fail("The storage address must start with https://.");
                if (next.S3.Bucket.Length == 0 || next.S3.AccessKey.Length == 0 || next.S3.SecretKey.Length == 0)
                    return Fail("Cloud storage needs a bucket, an access key and a secret key.");
                if (next.Passphrase.Length == 0) return Fail("Set a passphrase to upload backups to cloud storage.");
            }
            if (next.Passphrase.Length is > 0 and < 10) return Fail("Use a passphrase of at least 10 characters.");
            if (next.KeepFull is < 1 or > 1000) return Fail("Keep between 1 and 1000 full backups.");
            if (!next.Configuration && !next.Mailboxes && !next.System) return Fail("Choose something to back up.");
            foreach (var schedule in new[] { next.Full, next.Differential })
                if (schedule.Enabled && (schedule.Days.Count == 0 || !TimeOnly.TryParseExact(schedule.Time, "HH:mm", out _)))
                    return Fail("A schedule needs at least one day and a time.");
            var resolved = next.Directory.Length == 0 ? "" : Path.GetFullPath(next.Directory, Path.GetDirectoryName(options.ConfigFile)!);

            // Prove now, not at two in the morning, that the service account can write there.
            var folder = resolved.Length > 0 ? BackupService.OwnFolder(options, resolved) : Path.Combine(options.DataDirectory, "backups");
            try
            {
                Directory.CreateDirectory(folder);
                var probe = Path.Combine(folder, $".write-test-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail($"The server cannot write to that folder. Give its service account access to it. {ex.Message}");
            }
            var copy = next.CopyTo.Length == 0 ? "" : Path.GetFullPath(next.CopyTo, Path.GetDirectoryName(options.ConfigFile)!);
            try
            {
                if (copy.Length > 0)
                {
                    using var share = NetworkShare.Open(copy, next.CopyUser, next.CopyPassword);
                    var own = BackupService.OwnFolder(options, copy);
                    Directory.CreateDirectory(own);
                    var test = Path.Combine(own, $".write-test-{Guid.NewGuid():N}");
                    File.WriteAllText(test, "");
                    File.Delete(test);
                }
                if (ftp.Host.Length > 0) await RemoteCopy.ProbeFtpAsync(BackupService.OwnFtp(options, ftp), http.RequestAborted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException
                                           or OperationCanceledException)
            {
                return Fail(ex is OperationCanceledException ? "The other computer did not answer in time." : ex.Message);
            }

            raw.Backup = next;
            ConfigFile.Save(options.ConfigFile, raw);
            var running = ConfigFile.Clone(raw).Backup; // applies at once, no restart
            running.Directory = resolved;
            running.CopyTo = copy;
            options.Backup = running;
            backups.ScheduleChanged();
            Audit(http, "saved backup settings");
            return Results.Json(Done);
        });

        api.MapPost("/backups", async (BackupRequest request, HttpContext http, BackupService backups) =>
        {
            Audit(http, "started a backup");
            try { return Results.Json(await backups.CreateAsync(request.Full)); }
            catch (Exception ex) when (ex is Storage.SqliteException or InvalidDataException) { return Fail(ex.Message, 500); }
        });

        api.MapGet("/backups/{name}", (string name, HttpContext http, BackupService backups) =>
        {
            var path = backups.PathOf(name);
            // Nothing leaves the server unprotected.
            if (!BackupCrypto.IsEncrypted(path))
                return Fail("This backup has no passphrase. Give a password to download it with.");
            Audit(http, $"downloaded backup {name}");
            return Results.File(path, "application/octet-stream", name);
        });

        api.MapPost("/backups/{name}/protect", async (string name, DownloadRequest request, HttpContext http, BackupService backups) =>
        {
            var id = await Task.Run(() => backups.ProtectedCopy(name, request.Password ?? ""), http.RequestAborted);
            return Results.Json(new { id });
        });

        api.MapGet("/backups/{name}/protected/{id}", (string name, string id, HttpContext http, BackupService backups) =>
        {
            backups.PathOf(name); // only names of backups there are
            var stream = backups.OpenDownload(id);
            Audit(http, $"downloaded backup {name} with a password");
            return Results.File(stream, "application/octet-stream", name + ".enc");
        });

        api.MapDelete("/backups/{name}", (string name, HttpContext http, BackupService backups) =>
        {
            backups.Delete(name);
            Audit(http, $"deleted backup {name}");
            return Results.Json(Done);
        });

        api.MapPost("/backups/restore", (RestoreRequest request, HttpContext http, ServerOptions options, BackupService backups,
            AdminSessions sessions, Authenticator auth, AdminControl control) =>
        {
            var admin = sessions.Find(http.Request.Cookies[Cookie])!;
            if (!auth.AuthenticateAdmin(admin, request.Password ?? "", Remote(http))) return Fail("The password is wrong.", 403);
            var passphrase = string.IsNullOrEmpty(request.Passphrase) ? options.Backup.Passphrase : request.Passphrase;
            try { Restore.Prepare(options, backups.PathOf(request.Name ?? ""), passphrase, request.Components ?? []); }
            catch (Exception ex) when (ex is InvalidDataException or Storage.SqliteException) { return Fail(ex.Message); }
            Audit(http, $"restored backup {request.Name}");
            control.Restart(); // applied while the server is down, see Cli
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/export", (long id, HttpContext http, ServerOptions options, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var file = Path.Combine(options.DataDirectory, $"export-{Guid.NewGuid():N}.zip");
            var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
            try { MailboxExport.Write(store, user, stream); }
            catch { stream.Dispose(); throw; }
            stream.Position = 0;
            Audit(http, $"exported the mailbox {user.Email}");
            return Results.File(stream, "application/zip", $"{user.Email}-{DateTime.UtcNow:yyyyMMdd}.zip");
        });
    }
}
