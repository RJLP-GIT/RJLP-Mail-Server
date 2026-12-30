using System.Text.Json;
using System.Text.Json.Serialization;

namespace RJLP.MailServer.Admin;

/// <summary>Reads and writes rjlp-mail-server.json.</summary>
public static class ConfigFile
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    /// <summary>Reads settings from JSON text. Unknown keys are rejected so that typos are noticed.</summary>
    public static ServerOptions Parse(string json) => JsonSerializer.Deserialize<ServerOptions>(json, Json)!;
    /// <summary>A deep copy, so that edits do not affect the running settings.</summary>
    public static ServerOptions Clone(ServerOptions options) => Parse(JsonSerializer.Serialize(options, Json));

    /// <summary>The settings as written in the file (paths not resolved), or the running ones if there is no file.</summary>
    public static ServerOptions ReadRaw(ServerOptions running) =>
        File.Exists(running.ConfigFile) ? Parse(File.ReadAllText(running.ConfigFile)) : Clone(running);

    /// <summary>Loads the given file, or rjlp-mail-server.json from the usual places, and resolves relative paths.</summary>
    public static ServerOptions Load(string? file)
    {
        if (file is not null && !File.Exists(file)) throw new FileNotFoundException($"Configuration file not found: {file}");
        // An installed copy says where its configuration is, so the command line works without --config.
        var pointer = Path.Combine(AppContext.BaseDirectory, "config-location.txt");
        if (file is null && File.Exists(pointer)) file = File.ReadAllText(pointer).Trim();
        // Services start in an unrelated working directory, so fall back to the program's own.
        file ??= new[] { "rjlp-mail-server.json", Path.Combine(AppContext.BaseDirectory, "rjlp-mail-server.json") }.FirstOrDefault(File.Exists)
                 ?? Path.Combine(AppContext.BaseDirectory, "rjlp-mail-server.json");
        file = Path.GetFullPath(file);
        var options = File.Exists(file) ? Parse(File.ReadAllText(file)) : new ServerOptions();
        options.ConfigFile = file;

        // Relative paths are relative to the configuration file.
        var root = Path.GetDirectoryName(file)!;
        string Full(string path) => path.Length == 0 ? "" : Path.GetFullPath(path, root);
        options.DataDirectory = Full(options.DataDirectory);
        options.Tls.CertificateFile = Full(options.Tls.CertificateFile);
        options.Tls.KeyFile = Full(options.Tls.KeyFile);
        options.Outbound.DkimKeyFile = Full(options.Outbound.DkimKeyFile);
        options.Acme.TrustedRootFile = Full(options.Acme.TrustedRootFile);
        options.Backup.Directory = Full(options.Backup.Directory);
        return options;
    }

    /// <summary>Saves, keeping the previous file as .bak. Comments in the file are not preserved.</summary>
    public static void Save(string file, ServerOptions raw)
    {
        if (File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
        PrivateFile.Write(file, JsonSerializer.SerializeToUtf8Bytes(raw, Json));
    }

    // Safety net for restarts from the web interface: if the new settings cannot start, go back.
    /// <summary>Marks that the next start is trying new settings.</summary>
    public static void PrepareRestart(string file) => File.WriteAllText(file + ".pending", "");

    /// <summary>After a failed start, restores the last settings that worked. Returns false if there is nothing to undo.</summary>
    public static bool TryRollBack(string file)
    {
        if (!File.Exists(file + ".pending") || !File.Exists(file + ".lastgood")) return false;
        File.Delete(file + ".pending");
        File.Copy(file + ".lastgood", file, overwrite: true);
        return true;
    }

    /// <summary>Remembers the current file as known to work.</summary>
    public static void MarkGood(string file)
    {
        if (!File.Exists(file)) return;
        try
        {
            File.Copy(file, file + ".lastgood", overwrite: true);
            File.Delete(file + ".pending");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only configuration directory only disables the web interface's ability to save.
        }
    }
}
