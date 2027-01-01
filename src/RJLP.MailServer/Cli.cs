using System.Text;
using System.Text.Json;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace RJLP.MailServer;

/// <summary>The command line: runs the server or performs one administrative command.</summary>
public static class Cli
{
    private const string Usage = """
        rjlp-mail-server [--config <file>] <command>

          serve                                 run the server (default)
          health                                wait until the running server answers (used by the installers)
          module enable|disable <name>          switch clamav or spamscanner on or off (used by the module scripts)
          move <config-folder> <data-folder>    copy settings and data elsewhere (stop the server first)
          move-cleanup <old-config> <old-data>  remove what a move left behind; --config names the new file
          user add <email> [--name <name>]      create a mailbox (prompts for a password)
          user passwd <email>                   change a password
          user delete <email>                   delete a mailbox and all its mail
          user totp-reset <email>               reset webmail two-factor sign-in (new setup chances)
          user list
          alias add <alias> <email>             deliver another address to a mailbox
          alias delete <alias>
          alias list
          device list <email>
          device wipe <email> <deviceId>        erase a phone the next time it connects
          device unwipe <email> <deviceId>
          device remove <email> <deviceId>      forget a device and its sync state
          queue list                            show undelivered outgoing mail
          admin password <name>                 create a web administrator or reset the password
          admin delete <name>
          admin totp-reset <name>               turn off two-factor sign-in (lost authenticator)
          user export <email> <file.zip>        export mail, contacts, calendars, tasks and notes
          prepare                               encrypt a database from an earlier version (the installers do this)
          sites list                            the further sites
          sites keys                            show the recovery key of every database
          sites set-key <main|id> <key>         put a recovery key back (stop the server first)
          ha status                             show whether there is a standby server
          ha standby [port]                     make this server a standby (stop the server first)
          ha takeover                           make the standby the main server (stop it first)
          ha off                                forget the standby pairing (stop the server first)
          backup create [--differential]        back up now
          backup list
          backup restore <file> [--only <list>] restore (stop the server first); list is made of
                                                configuration,mailboxes,system

        The passphrase of an encrypted backup is taken from the configuration, from the
        RJLPMAIL_BACKUP_PASSPHRASE environment variable, or prompted for.

        Add --password-stdin to read a password from standard input.
        """;

    // Waits for a connection to be accepted on the first port that is switched on.
    private static async Task<bool> AnswersAsync(ServerOptions options, TimeSpan patience)
    {
        var (address, port) = new[]
        {
            (options.Admin.Address, options.Admin.Port), (options.Http.Address, options.Http.HttpsPort),
            (options.Http.Address, options.Http.HttpPort), (options.Smtp.Address, options.Smtp.SubmissionPort),
            (options.Smtp.Address, options.Smtp.Port)
        }.FirstOrDefault(x => x.Item2 > 0);
        if (port <= 0) return false;
        var target = System.Net.IPAddress.TryParse(address, out var listening) && !listening.Equals(System.Net.IPAddress.Any) &&
                     !listening.Equals(System.Net.IPAddress.IPv6Any) ? listening : System.Net.IPAddress.Loopback;
        var until = DateTime.UtcNow + patience;
        var answered = 0;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient(target.AddressFamily);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await client.ConnectAsync(target, port, limit.Token);
                // Twice in a row, so that a server which opens its port and then stops does not pass.
                if (++answered == 2) return true;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException) { answered = 0; }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        return false;
    }

    /// <summary>Runs the program and returns its exit code.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        var rest = args.ToList();
        string? Option(string name)
        {
            var i = rest.IndexOf(name);
            if (i < 0) return null;
            if (i + 1 >= rest.Count) throw new ArgumentException($"{name} needs a value");
            var value = rest[i + 1];
            rest.RemoveRange(i, 2);
            return value;
        }

        try
        {
            var config = Option("--config");
            var displayName = Option("--name");
            var only = Option("--only");
            var differential = rest.Remove("--differential");
            var fromStdin = rest.Remove("--password-stdin");
            var options = Admin.ConfigFile.Load(config);

            if (rest.Count == 0 || rest is ["serve"])
            {
                try { await ServeAsync(config, options); }
                catch (Exception ex)
                {
                    // A service has no window to show this in.
                    NoteStartupError(options, ex);
                    throw;
                }
                return 0;
            }

            // Run by the installers before the service starts: a service is given only seconds to start, and
            // encrypting a large database takes longer.
            if (rest is ["prepare"])
            {
                using var held = Backup.Restore.LockData(options);
                var database = ServerHost.DatabaseFile(options);
                if (File.Exists(database) && new FileInfo(database).Length > 0 && SqliteDb.IsPlain(database))
                    Sites.SiteDatabase.Protect(options, convert: true, Console.WriteLine);
                return 0;
            }

            if (rest is ["ha", ..])
            {
                if (rest is ["ha", "status"])
                {
                    var state = Replication.ReplicationState.Load(options);
                    Console.WriteLine(state.Role switch
                    {
                        "standby" => $"Standby. Last confirmed by the main server: {state.LastSync?.ToString("u") ?? "never"}.",
                        "primary" when state.Replaced => "Replaced: the standby has taken over.",
                        "primary" when state.Address.Length > 0 => $"Main server, copying to {state.Address}{(state.Alone ? " (carrying on without it)" : "")}.",
                        _ => "No standby."
                    });
                    return 0;
                }
                using var held = Backup.Restore.LockData(options); // the server is stopped
                switch (rest)
                {
                    case ["ha", "standby", ..]:
                        var port = rest.Count > 2 && int.TryParse(rest[2], out var chosen) ? chosen : 8460;
                        Console.WriteLine("Choose the password that allows taking over.");
                        var code = Replication.ReplicationListener.MakeStandby(options, ReadPassword(fromStdin), port);
                        Console.WriteLine($"This server is now a standby. Start it, then enter this pairing code on the main server:\n{code}");
                        return 0;
                    case ["ha", "takeover"]:
                        Replication.ReplicationListener.TakeOver(options);
                        Console.WriteLine("Taken over. Start the server, and point your mail address at this computer.");
                        return 0;
                    case ["ha", "off"]:
                        File.Delete(Replication.ReplicationState.FileOf(options));
                        Console.WriteLine("This server is on its own again.");
                        return 0;
                    default:
                        throw new ArgumentException("Say ha status, ha standby [port], ha takeover or ha off.");
                }
            }

            // Without opening the database: this only asks whether the running server is there.
            if (rest is ["health"])
            {
                var answering = await AnswersAsync(options, TimeSpan.FromSeconds(60));
                Console.WriteLine(answering ? "The server is answering." : "The server is not answering.");
                return answering ? 0 : 1;
            }

            // The module scripts switch their module on and off with this; the server picks it up when restarted.
            if (rest is ["module", var action, var module])
            {
                Modules.Set(options.ConfigFile, module, action switch
                {
                    "enable" => true,
                    "disable" => false,
                    _ => throw new ArgumentException("Say enable or disable.")
                });
                Console.WriteLine($"{module} is {action}d. Restart the server to apply.");
                return 0;
            }

            if (rest is ["sites", ..])
            {
                return Sites.SiteCommands.Run(options, rest.Skip(1).ToList());
            }

            // The installers move an installation with these. Neither opens the database.
            if (rest is ["move", var newConfig, var newData])
            {
                Console.WriteLine($"Configuration and data are now described by {Relocation.Move(options, newConfig, newData)}");
                return 0;
            }
            if (rest is ["move-cleanup", var oldConfig, var oldData])
            {
                foreach (var folder in Relocation.CleanUp(options, oldConfig, oldData))
                    Console.WriteLine($"Left {folder}: it holds files the server did not make.");
                return 0;
            }

            // Before the database is opened: a restore replaces it.
            if (rest is ["backup", "restore", var archive])
            {
                using var held = Backup.Restore.LockData(options);
                var passphrase = options.Backup.Passphrase.Length > 0 ? options.Backup.Passphrase
                    : Environment.GetEnvironmentVariable("RJLPMAIL_BACKUP_PASSPHRASE") ?? "";
                if (passphrase.Length == 0 && File.Exists(archive) && Backup.BackupCrypto.IsEncrypted(archive))
                    passphrase = ReadPassword(fromStdin);
                string[] all = ["configuration", "mailboxes", "system"];
                // A site's backup goes back into that site, which is listed again if need be.
                var about = Backup.Restore.Peek(options, Path.GetFullPath(archive), passphrase);
                var target = about.Site is { } site ? Sites.SiteHost.ForRestore(options, site) : options;
                // Not creating a key: onto an empty machine the backup brings its own, or (an older one) is encrypted
                // when the server first starts.
                Sites.SiteDatabase.Protect(target, convert: false, create: false);
                Backup.Restore.Prepare(target, Path.GetFullPath(archive), passphrase,
                    only?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? all);
                Console.WriteLine($"Restored {string.Join(", ", Backup.Restore.Apply(target))}" +
                    $"{(about.Site is { } of ? $" for the site {of.Domain}" : "")}. Replaced files end in .before-restore.");
                if (about.OtherSites is { Count: > 0 } others)
                    Console.WriteLine($"That server also had these sites: {string.Join(", ", others)}. Restore each from its own backup.");
                return 0;
            }

            // Opening a database on a standby would disturb the copy.
            if (Replication.ReplicationState.Load(options).Role == "standby")
                throw new ArgumentException("This server is a standby. Do this on the main server, or take over first.");

            Sites.SiteDatabase.Protect(options, convert: false);
            using var store = new MailStore(ServerHost.DatabaseFile(options), options.DatabaseKey) { RecoveryDays = options.Filtering.RecoverableDays };
            User Find(string email) => store.FindUser(email) ?? throw new ArgumentException($"No such user: {email}");

            switch (rest)
            {
                case ["user", "add", var email]:
                    store.CreateUser(email, displayName ?? "", Passwords.Hash(ReadPassword(fromStdin)));
                    Console.WriteLine($"Created {email}");
                    break;
                case ["user", "passwd", var email]:
                    var account = Find(email);
                    store.SetPassword(account.Id, Passwords.Hash(ReadPassword(fromStdin)));
                    store.DeletePasskeys(MailStore.PasskeyOwner(account.Id));
                    Console.WriteLine("Password changed");
                    break;
                case ["user", "delete", var email]:
                    store.DeleteUser(Find(email).Id);
                    Console.WriteLine($"Deleted {email}");
                    break;
                case ["user", "totp-reset", var email]:
                    store.ResetWebmailTotp(Find(email).Id);
                    Console.WriteLine("Webmail two-factor sign-in reset. It is set up again at the next sign-in.");
                    break;
                case ["user", "list"]:
                    foreach (var u in store.Users()) Console.WriteLine($"{u.Email}\t{u.DisplayName}");
                    break;
                case ["alias", "add", var alias, var email]:
                    store.AddAlias(alias, Find(email).Id);
                    break;
                case ["alias", "delete", var alias]:
                    if (!store.DeleteAlias(alias)) throw new ArgumentException("No such alias");
                    break;
                case ["alias", "list"]:
                    foreach (var (alias, email) in store.Aliases()) Console.WriteLine($"{alias} -> {email}");
                    break;
                case ["device", "list", var email]:
                    foreach (var d in store.Devices(Find(email).Id))
                        Console.WriteLine($"{d.DeviceId}\t{d.DeviceType}\tlast seen {new DateTime(d.LastSeenTicks, DateTimeKind.Utc):u}{(d.WipeRequested ? "\tWIPE REQUESTED" : "")}");
                    break;
                case ["device", "wipe" or "unwipe", var email, var id]:
                    if (!store.SetWipe(Find(email).Id, id, rest[1] == "wipe")) throw new ArgumentException("No such device");
                    Console.WriteLine(rest[1] == "wipe" ? "The device will be wiped when it next connects." : "Wipe cancelled");
                    break;
                case ["device", "remove", var email, var id]:
                    if (!store.RemoveDevice(Find(email).Id, id)) throw new ArgumentException("No such device");
                    break;
                case ["queue", "list"]:
                    foreach (var q in store.QueueSummary())
                        Console.WriteLine($"{q.Id}\t<{q.Sender}> -> <{q.Recipient}>\tattempts {q.Attempts}\t{q.Error}");
                    break;
                case ["admin", "password", var name]:
                    store.SetAdmin(name, Passwords.Hash(ReadPassword(fromStdin)));
                    store.DeletePasskeys(MailStore.PasskeyOwner(name));
                    Console.WriteLine($"Administrator {name} saved");
                    break;
                case ["admin", "totp-reset", var name]:
                    if (store.AdminHash(name) is null) throw new ArgumentException("No such administrator");
                    store.SetTotp(name, "", 0, []);
                    store.DeletePasskeys(MailStore.PasskeyOwner(name));
                    Console.WriteLine("Two-factor sign-in turned off");
                    break;
                case ["user", "export", var email, var target]:
                    var exported = Find(email);
                    using (var output = File.Create(target)) Backup.MailboxExport.Write(store, exported, output);
                    Console.WriteLine($"Exported {email} to {Path.GetFullPath(target)}");
                    break;
                case ["backup", "create"]:
                {
                    using var factory = LoggerFactory.Create(_ => { });
                    using var backups = new Backup.BackupService(options, store, factory.CreateLogger<Backup.BackupService>());
                    var file = await backups.CreateAsync(full: !differential);
                    Console.WriteLine(Path.Combine(Backup.BackupService.Destination(options), file.Name));
                    break;
                }
                case ["backup", "list"]:
                {
                    using var factory = LoggerFactory.Create(_ => { });
                    using var backups = new Backup.BackupService(options, store, factory.CreateLogger<Backup.BackupService>());
                    foreach (var b in backups.List())
                        Console.WriteLine($"{b.Name}\t{(b.Full ? "full" : "differential")}\t{b.Size} bytes");
                    break;
                }
                case ["admin", "delete", var name]:
                    if (!store.DeleteAdmin(name)) throw new ArgumentException("No such administrator");
                    break;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>Runs the server, rebuilding it when the administration interface asks for a restart.</summary>
    private static async Task ServeAsync(string? config, ServerOptions options)
    {
        using var held = Backup.Restore.LockData(options);
        while (true)
        {
            if (Replication.ReplicationState.Load(options).Role == "standby")
            {
                var standby = Replication.StandbyHost.Build(options);
                await standby.StartAsync();
                Admin.ConfigFile.MarkGood(options.ConfigFile);
                await standby.WaitForShutdownAsync();
                var took = standby.Services.GetRequiredService<Replication.StandbyHost.Outcome>().TookOver;
                await standby.DisposeAsync();
                if (!took) return;
                options = Admin.ConfigFile.Load(config);
                continue;
            }
            if (Backup.Restore.IsPending(options))
            {
                // Requested from the web interface; the server is down now, so files can be replaced.
                try
                {
                    Sites.SiteDatabase.Protect(options, convert: false);
                    Console.WriteLine($"Restored {string.Join(", ", Backup.Restore.Apply(options))}.");
                    options = Admin.ConfigFile.Load(config);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Restore failed: {ex.Message}");
                    File.Delete(Path.Combine(options.DataDirectory, "restore-pending", "ready.json"));
                }
            }
            WebApplication? app = null;
            try
            {
                Sites.SiteDatabase.Protect(options, convert: true, Console.WriteLine);
                app = ServerHost.Build(options);
                await app.StartAsync();
                await ServerHost.StartSitesAsync(app);
            }
            catch (Exception ex) when (Admin.ConfigFile.TryRollBack(options.ConfigFile))
            {
                // Settings saved from the web interface stopped the server from starting.
                Console.Error.WriteLine($"New settings failed ({ex.Message}); restored the previous ones.");
                if (app is not null) await app.DisposeAsync();
                // A half-started service host cannot be rebuilt; let the service manager relaunch it.
                if (WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService()) Environment.Exit(75);
                options = Admin.ConfigFile.Load(config);
                continue;
            }
            Admin.ConfigFile.MarkGood(options.ConfigFile);
            await app.WaitForShutdownAsync();
            var restart = app.Services.GetRequiredService<Admin.AdminControl>().RestartRequested;
            await app.DisposeAsync();
            if (!restart) return;
            options = Admin.ConfigFile.Load(config);
        }
    }

    private static void NoteStartupError(ServerOptions options, Exception error)
    {
        try
        {
            var folder = Path.Combine(options.DataDirectory, "logs");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "startup-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {error}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the error itself still surfaces
    }

    private static string ReadPassword(bool fromStdin)
    {
        if (fromStdin || Console.IsInputRedirected) return Console.ReadLine() ?? "";
        Console.Write("Password: ");
        var password = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
            else if (key.KeyChar != '\0') password.Append(key.KeyChar);
        }
        Console.WriteLine();
        return password.ToString();
    }
}
