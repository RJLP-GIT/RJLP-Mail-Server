using System.Security.Cryptography;
using System.Text.Json;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Sites;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Replication;

// Which files besides the databases make up a server, and where each belongs on the other one. Names are
// "data/…" and "confdir/…" for files, "keys/…" for database keys (sent bare, and protected again by the computer
// that stores them), and "config/primary.json" for the settings.
internal static class ReplicatedFiles
{
    public const string Settings = "config/primary.json", MainDatabase = "data/mail.db";
    private static readonly string[] Named = ["selfsigned.pfx", "server-certificate.pfx", "dkim.pem", "request.key", TraceCipher.FileName, "site.json"];
    private static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string ConfigFolder(ServerOptions o) => o.ConfigFile.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(o.ConfigFile))! : Path.GetFullPath(o.DataDirectory);

    private static string? Below(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, PathCase) || Path.IsPathRooted(relative)
            ? null : relative.Replace('\\', '/');
    }

    /// <summary>The wire name of every file, and where it is. Files kept outside both folders are listed separately.</summary>
    public static Dictionary<string, string> List(ServerOptions main, IEnumerable<ServerOptions> sites, List<string> elsewhere)
    {
        var found = new Dictionary<string, string>();
        var data = Path.GetFullPath(main.DataDirectory);
        var config = ConfigFolder(main);
        void Add(string file)
        {
            if (file.Length == 0 || !File.Exists(file)) return;
            file = Path.GetFullPath(file);
            if (Below(data, file) is { } inData) found["data/" + inData] = file;
            else if (Below(config, file) is { } inConfig) found["confdir/" + inConfig] = file;
            else elsewhere.Add(file);
        }

        if (File.Exists(main.ConfigFile)) found[Settings] = Path.GetFullPath(main.ConfigFile);
        Add(SiteHost.RegistryFile(main)); // the list of sites is kept with the settings
        // Country limits must still work on a server that takes over.
        Add(GeoIpService.DatabaseFile(data));
        var keys = SiteKeys.Folder(main);
        if (Directory.Exists(keys))
            foreach (var key in Directory.GetFiles(keys, "*.key")) found["keys/" + Path.GetFileName(key)] = key;
        foreach (var options in sites.Prepend(main))
        {
            var folder = options.DataDirectory;
            if (!Directory.Exists(folder)) continue;
            foreach (var name in Named) Add(Path.Combine(folder, name));
            foreach (var account in Directory.GetFiles(folder, "acme-account-*.pem")) Add(account);
            Add(options.Tls.CertificateFile);
            Add(options.Tls.KeyFile);
            Add(options.Outbound.DkimKeyFile);
            Add(options.Acme.TrustedRootFile);
            var links = Path.Combine(folder, "links");
            if (Directory.Exists(links))
                foreach (var link in Directory.EnumerateFiles(links, "*", SearchOption.AllDirectories)) Add(link);
        }
        return found;
    }

    /// <summary>The bytes to send for a file, or null if it has just gone.</summary>
    public static byte[]? Read(ServerOptions main, string name, string path)
    {
        try
        {
            if (name.StartsWith("keys/", StringComparison.Ordinal))
                return SiteKeys.Read(SiteKeys.Folder(main), Path.GetFileNameWithoutExtension(path));
            if (name != Settings) return File.ReadAllBytes(path);

            // Places inside the two folders are written as such, since the other server's folders may be elsewhere.
            var raw = ConfigFile.ReadRaw(main);
            var root = ConfigFolder(main);
            string Portable(string value)
            {
                if (value.Length == 0) return value;
                var full = Path.GetFullPath(value, root);
                return Below(main.DataDirectory, full) is { } d ? "{data}/" + d : Below(root, full) is { } c ? "{config}/" + c : value;
            }
            Paths(raw, Portable);
            return JsonSerializer.SerializeToUtf8Bytes(raw);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void Paths(ServerOptions o, Func<string, string> change)
    {
        o.Tls.CertificateFile = change(o.Tls.CertificateFile);
        o.Tls.KeyFile = change(o.Tls.KeyFile);
        o.Outbound.DkimKeyFile = change(o.Outbound.DkimKeyFile);
        o.Acme.TrustedRootFile = change(o.Acme.TrustedRootFile);
        o.Backup.Directory = change(o.Backup.Directory);
    }

    public static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexString(SHA256.HashData(content));

    /// <summary>Whether a file is sent as it is on disk, and so can be sent in pieces however large it is.</summary>
    public static bool AsStored(string name) => name != Settings && !name.StartsWith("keys/", StringComparison.Ordinal);

    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // ---- on the standby ----

    private static string Held(ServerOptions standby) => Path.Combine(standby.DataDirectory, "replication");
    public static string PrimarySettings(ServerOptions standby) => Path.Combine(Held(standby), "primary-config.json");

    /// <summary>Where a name received from the main server goes. Nothing outside the server's folders can be named.</summary>
    public static string Place(ServerOptions standby, string name)
    {
        var slash = name.IndexOf('/');
        var (kind, rest) = slash > 0 ? (name[..slash], name[(slash + 1)..]) : ("", "");
        if (rest.Length == 0 || rest.Contains('\\') || rest.Contains(':') || rest.Split('/').Any(part => part is "" or "." or ".."))
            throw new IOException("The main server named a file that is not allowed.");
        return name == Settings ? PrimarySettings(standby)
            : kind == "data" && rest is not "replication.json" && !rest.StartsWith("replication/", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(standby.DataDirectory, rest)
            : kind == "confdir" && !Path.GetFullPath(Path.Combine(ConfigFolder(standby), rest)).Equals(Path.GetFullPath(standby.ConfigFile), PathCase)
                ? Path.Combine(ConfigFolder(standby), rest)
            : kind == "keys" && rest.EndsWith(".key", StringComparison.Ordinal) && !rest.Contains('/') ? Path.Combine(SiteKeys.Folder(standby), rest)
            : throw new IOException("The main server named a file that is not allowed.");
    }

    private static string Unfinished(string path) => path + ".copying";

    /// <summary>Adds a piece to a file that is still arriving.</summary>
    public static void Append(ServerOptions standby, string name, ReadOnlySpan<byte> piece, bool first)
    {
        var path = Place(standby, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var how = new FileStreamOptions { Mode = first ? FileMode.Create : FileMode.Append, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        using var stream = new FileStream(Unfinished(path), how);
        stream.Write(piece);
    }

    /// <summary>The last, or only, piece of a file. <paramref name="began"/> says earlier pieces have arrived.</summary>
    public static void Store(ServerOptions standby, string name, ReadOnlySpan<byte> content, bool began)
    {
        var path = Place(standby, name);
        if (name.StartsWith("keys/", StringComparison.Ordinal))
        {
            SiteKeys.Write(SiteKeys.Folder(standby), Path.GetFileNameWithoutExtension(path), content.ToArray());
            return;
        }
        // Large attachments sent as links are files, and part of the mail: they must be on the disk before the
        // standby says it has them.
        Append(standby, name, content, first: !began);
        using (var stream = new FileStream(Unfinished(path), FileMode.Open, FileAccess.Write)) stream.Flush(flushToDisk: true);
        File.Move(Unfinished(path), path, overwrite: true);
    }

    /// <summary>The hash of a file the standby holds, or "" if it is gone or unreadable.</summary>
    public static string HeldHash(ServerOptions standby, string name)
    {
        try
        {
            var path = Place(standby, name);
            if (!File.Exists(path)) return "";
            return name.StartsWith("keys/", StringComparison.Ordinal)
                ? Hash(SiteKeys.Read(SiteKeys.Folder(standby), Path.GetFileNameWithoutExtension(path))!) : HashFile(path);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException) { return ""; }
    }

    /// <summary>Puts the main server's settings in place of the standby's, which keeps its own folders and addresses.</summary>
    public static void AdoptSettings(ServerOptions standby)
    {
        if (!File.Exists(PrimarySettings(standby))) return;
        var theirs = ConfigFile.Parse(File.ReadAllText(PrimarySettings(standby)));
        var mine = ConfigFile.ReadRaw(standby);
        Paths(theirs, value => value.StartsWith("{data}/", StringComparison.Ordinal) ? Path.Combine(standby.DataDirectory, value[7..])
            : value.StartsWith("{config}/", StringComparison.Ordinal) ? Path.Combine(ConfigFolder(standby), value[9..]) : value);
        theirs.DataDirectory = mine.DataDirectory;
        theirs.Http.Address = mine.Http.Address;
        theirs.Smtp.Address = mine.Smtp.Address;
        theirs.Imap.Address = mine.Imap.Address;
        theirs.Admin = mine.Admin;
        ConfigFile.Save(standby.ConfigFile, theirs);
    }
}
