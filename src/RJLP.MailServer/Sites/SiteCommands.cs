using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Sites;

/// <summary>The command line's "sites" commands, for whoever administers the server itself.</summary>
internal static class SiteCommands
{
    public static int Run(ServerOptions options, List<string> words)
    {
        var folder = SiteKeys.Folder(options);
        var entries = SiteHost.Registry(options);
        switch (words)
        {
            case ["list"]:
                foreach (var e in entries) Console.WriteLine($"{e.Id}\t{e.Domain}\t{e.Hostname}\t{e.Name}");
                if (entries.Count == 0) Console.WriteLine("No further sites.");
                return 0;

            case ["keys"]:
                foreach (var (id, name) in entries.Select(e => (e.Id, e.Domain)).Prepend((SiteDatabase.FirstSite, "the first site")))
                    Console.WriteLine($"{id} ({name}): {(SiteKeys.Read(folder, id) is { } key ? SiteKeys.Recovery(key) : "no key yet")}");
                return 0;

            case ["set-key", var site, var text]:
                if (SiteKeys.FromRecovery(text) is not { } wanted) throw new ArgumentException("That is not a recovery key.");
                if (site != SiteDatabase.FirstSite && entries.All(e => e.Id != site)) throw new ArgumentException($"No such site: {site}");
                using (Backup.Restore.LockData(options))
                {
                    var data = site == SiteDatabase.FirstSite ? options.DataDirectory : SiteHost.FolderOf(options, site);
                    var database = Path.Combine(data, "mail.db");
                    // A database the key does not open is set aside, never overwritten.
                    if (File.Exists(database) && !SqliteDb.IsPlain(database))
                    {
                        var opens = true;
                        try { new SqliteDb(database, wanted).Dispose(); }
                        catch (SqliteException) { opens = false; }
                        if (!opens)
                        {
                            var aside = $"{database}.replaced-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
                            foreach (var suffix in new[] { "", "-wal", "-shm" })
                                if (File.Exists(database + suffix)) File.Move(database + suffix, aside + suffix);
                            Console.WriteLine($"The database there is not opened by this key. It was set aside as {aside}.");
                        }
                    }
                    SiteKeys.Write(folder, site, wanted);
                }
                Console.WriteLine("The key is in place.");
                return 0;

            default:
                Console.Error.WriteLine("Use: sites list | sites keys | sites set-key <main|id> <recovery key>");
                return 2;
        }
    }
}
