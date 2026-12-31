using System.Text;
using System.Text.Json;

namespace RJLP.MailServer;

/// <summary>
/// Moves the configuration and data folders of a stopped server. <see cref="Move"/> only copies, and rewrites
/// the paths named in the configuration, so the old folders still work if anything goes wrong afterwards;
/// <see cref="CleanUp"/> removes what was left behind once the new place has been shown to work.
/// The installers use both (the program folder is theirs to move).
/// </summary>
public static class Relocation
{
    // Settings that name a file or folder, as "section.property".
    private static readonly string[] PathSettings =
        ["DataDirectory", "Tls.CertificateFile", "Tls.KeyFile", "Outbound.DkimKeyFile", "Acme.TrustedRootFile", "Backup.Directory", "Backup.CopyTo"];

    // What the server itself puts in its data folder; nothing else is ever removed from an old one.
    private static readonly string[] OwnFiles =
        ["mail.db*", "dkim.pem", "selfsigned.pfx", "server-certificate.pfx", "acme-account-*.pem", "request.key", "trace.key",
         "server.lock", "admin-setup-token.txt", "*.before-restore"];
    private static readonly string[] OwnFolders = ["logs", "backups", "links", "traces", "restore-pending", "backup-view", "before-upgrade", "sites", "removed-sites"];

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string Clean(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Same(string a, string b) => string.Equals(a, b, Comparison);
    private static bool Inside(string path, string folder) =>
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, Comparison);

    /// <summary>Copies to the new folders and writes the configuration there. Returns the new configuration file.</summary>
    public static string Move(ServerOptions options, string newConfigFolder, string newDataFolder)
    {
        var oldFile = options.ConfigFile;
        if (!File.Exists(oldFile)) throw new ArgumentException($"There is no configuration at {oldFile}.");
        var (oldConfig, oldData) = (Clean(Path.GetDirectoryName(oldFile)!), Clean(options.DataDirectory));
        var (newConfig, newData) = (Clean(newConfigFolder), Clean(newDataFolder));
        var (movesConfig, movesData) = (!Same(oldConfig, newConfig), !Same(oldData, newData));
        var newFile = Path.Combine(newConfig, Path.GetFileName(oldFile));
        if (!movesConfig && !movesData) return oldFile;

        // Everything is checked before anything is written.
        void Check(string from, string to, string otherOld, string what)
        {
            if (Inside(to, from) || Inside(from, to))
                throw new ArgumentException($"The new {what} folder cannot be inside the old one, or contain it: {to}");
            if (!Same(to, otherOld) && Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
                throw new ArgumentException($"The new {what} folder is not empty: {to}");
        }
        if (movesConfig) Check(oldConfig, newConfig, oldData, "configuration");
        if (movesData) Check(oldData, newData, oldConfig, "data");

        using var held = Backup.Restore.LockData(options);
        Directory.CreateDirectory(newConfig);
        Directory.CreateDirectory(newData);
        if (movesData)
        {
            var needed = new DirectoryInfo(oldData).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(newData)! : newData).AvailableFreeSpace;
            if (free < needed + 200L * 1024 * 1024)
                throw new ArgumentException($"Not enough free space in {newData}: {needed / (1024 * 1024)} MB are needed.");
            Copy(oldData, newData, path =>
                Same(path, Path.Combine(oldData, "server.lock")) ||
                // The configuration and its copies are not data, and may share the folder.
                Same(Path.GetDirectoryName(path)!, oldConfig) && Path.GetFileName(path).StartsWith(Path.GetFileName(oldFile), Comparison) ||
                !Same(oldData, oldConfig) && Same(path, oldConfig));
        }

        if (movesConfig)
        {
            // The database keys and the list of sites live beside the configuration.
            var keys = Path.Combine(oldConfig, "keys");
            if (Directory.Exists(keys)) Copy(keys, Path.Combine(newConfig, "keys"), _ => false);
            var sites = Path.Combine(oldConfig, "sites.json");
            if (File.Exists(sites)) File.Copy(sites, Path.Combine(newConfig, "sites.json"), overwrite: true);
        }

        var text = File.ReadAllText(oldFile);
        var rewritten = Rewrite(text, (setting, value) =>
        {
            if (value.Length == 0) return value;
            var before = Clean(Path.GetFullPath(value, oldConfig));
            var after = before;
            if (Same(before, oldData) || Inside(before, oldData))
            {
                if (movesData) after = Clean(Path.Combine(newData, Path.GetRelativePath(oldData, before)));
            }
            else if (movesConfig && Inside(before, oldConfig))
            {
                // A certificate or key kept beside the configuration goes with it.
                after = Clean(Path.Combine(newConfig, Path.GetRelativePath(oldConfig, before)));
                if (File.Exists(before))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(after)!);
                    File.Copy(before, after, overwrite: true);
                }
                else if (Directory.Exists(before)) Copy(before, after, _ => false);
            }
            return Same(Clean(Path.GetFullPath(value, newConfig)), after) ? value : after;
        }, newData);
        if (!movesConfig) File.Copy(oldFile, oldFile + ".bak", overwrite: true);
        PrivateFile.Write(newFile, Encoding.UTF8.GetBytes(rewritten));
        return newFile;
    }

    /// <summary>Removes the old configuration and data after a move, leaving anything the server did not make.</summary>
    public static IReadOnlyList<string> CleanUp(ServerOptions now, string oldConfigFile, string oldDataFolder)
    {
        oldConfigFile = Path.GetFullPath(oldConfigFile);
        var (oldConfig, oldData) = (Clean(Path.GetDirectoryName(oldConfigFile)!), Clean(oldDataFolder));
        var (config, data) = (Clean(Path.GetDirectoryName(now.ConfigFile)!), Clean(now.DataDirectory));

        if (!Same(oldData, data) && !Inside(data, oldData) && Directory.Exists(oldData))
        {
            foreach (var file in OwnFiles.SelectMany(pattern => Directory.GetFiles(oldData, pattern))) File.Delete(file);
            foreach (var folder in OwnFolders.Select(name => Path.Combine(oldData, name)).Where(Directory.Exists))
                if (!Same(folder, config) && !Inside(config, folder)) Directory.Delete(folder, recursive: true);
        }
        if (!Same(oldConfigFile, Path.GetFullPath(now.ConfigFile)))
            foreach (var suffix in new[] { "", ".bak", ".lastgood", ".pending" }) File.Delete(oldConfigFile + suffix);
        if (!Same(oldConfig, config))
        {
            File.Delete(Path.Combine(oldConfig, "sites.json"));
            var keys = Path.Combine(oldConfig, "keys");
            if (Directory.Exists(keys))
            {
                foreach (var key in Directory.GetFiles(keys, "*.key")) File.Delete(key);
                if (!Directory.EnumerateFileSystemEntries(keys).Any()) Directory.Delete(keys);
            }
        }

        var kept = new List<string>();
        // The data folder first: it may be inside the configuration folder.
        foreach (var folder in new[] { oldData, oldConfig }.Distinct().Where(Directory.Exists))
        {
            if (Same(folder, config) || Same(folder, data)) continue;
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            else kept.Add(folder);
        }
        return kept;
    }

    private static void Copy(string from, string to, Func<string, bool> skip)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            if (!skip(file)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(from))
            if (!skip(folder)) Copy(folder, Path.Combine(to, Path.GetFileName(folder)), skip);
    }

    // Changes the path settings where they stand, so that comments and layout survive.
    private static string Rewrite(string text, Func<string, string, string> change, string dataFolder)
    {
        var json = Encoding.UTF8.GetBytes(text.TrimStart('\uFEFF'));
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var edits = new List<(int Start, int Length, string Value)>();
        var path = new Stack<string>();
        string? name = null;
        var sawData = false;
        var opening = -1;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName: name = reader.GetString(); break;
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    if (opening < 0) opening = (int)reader.BytesConsumed;
                    path.Push(name ?? "");
                    name = null;
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray: path.Pop(); break;
                case JsonTokenType.String when name is not null:
                    var full = string.Join('.', path.Reverse().Skip(1).Append(name));
                    var setting = PathSettings.FirstOrDefault(s => s.Equals(full, StringComparison.OrdinalIgnoreCase));
                    name = null;
                    if (setting is null) break;
                    sawData |= setting == "DataDirectory";
                    var value = reader.GetString()!;
                    var next = change(setting, value);
                    if (next != value)
                        edits.Add(((int)reader.TokenStartIndex, (int)(reader.BytesConsumed - reader.TokenStartIndex), JsonSerializer.Serialize(next, Plain)));
                    break;
                default: name = null; break;
            }
        }
        // A configuration that never named its data folder uses "data" beside itself.
        if (!sawData)
        {
            change("DataDirectory", "data");
            edits.Add((opening, 0, $"\n  \"DataDirectory\": {JsonSerializer.Serialize(dataFolder, Plain)},"));
        }
        var result = new List<byte>(json);
        foreach (var (start, length, value) in edits.OrderByDescending(e => e.Start))
        {
            result.RemoveRange(start, length);
            result.InsertRange(start, Encoding.UTF8.GetBytes(value));
        }
        return Encoding.UTF8.GetString(result.ToArray());
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
