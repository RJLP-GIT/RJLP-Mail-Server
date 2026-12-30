using System.Reflection;

namespace RJLP.MailServer.Admin;

/// <summary>One folder or file the installation uses, and the room left on its disk.</summary>
public sealed record StorageLocation(string Name, string Path, long? FreeBytes, long? UsedBytes);

/// <summary>Where this installation keeps things, for the health page: worth knowing before an upgrade or a move.</summary>
public static class StorageLocations
{
    /// <summary>The version this program was built as.</summary>
    public static string Version => typeof(StorageLocations).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    /// <summary>Lists the program, settings, data, backup and upgrade-copy places.</summary>
    public static List<StorageLocation> List(ServerOptions options)
    {
        var program = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var data = options.DataDirectory;
        // The installers leave a note of the folder chosen for upgrade copies; without one they are in the usual places.
        var note = Path.Combine(program, "backup-location.txt");
        var chosen = File.Exists(note) ? File.ReadAllText(note).Trim() : "";

        StorageLocation At(string name, string path, long? used = null) => new(name, path, Free(path), used);
        return
        [
            At("Program files", program),
            At("Settings file", options.ConfigFile),
            At("Mail, keys and logs", data, Size(data)),
            At("Scheduled backups", Backup.BackupService.Destination(options)),
            At("Program before the last upgrade", chosen.Length > 0 ? Path.Combine(chosen, "program") : program + ".previous"),
            At("Data before the last upgrade", chosen.Length > 0 ? Path.Combine(chosen, "data") : Path.Combine(data, "before-upgrade"))
        ];
    }

    private static long? Size(string folder)
    {
        try
        {
            return new DirectoryInfo(folder)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Asked of the nearest folder that exists. Unknown for network shares and anything closed to the service.
    private static long? Free(string path)
    {
        try
        {
            var folder = Path.GetFullPath(path);
            while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } parent) folder = parent;
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
