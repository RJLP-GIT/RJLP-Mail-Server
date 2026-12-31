using System.Security.Cryptography;

namespace RJLP.MailServer.Sites;

/// <summary>
/// The key of each site's database. Keys are kept beside the settings, apart from the data they open: on Windows
/// sealed to this computer, elsewhere readable by the server's own account only. A copy of the data folder or of a
/// backup is therefore no use without them, and moving to another computer needs the recovery key.
/// </summary>
public static class SiteKeys
{
    /// <summary>Length of a key in bytes.</summary>
    public const int Length = 32;

    /// <summary>The folder the keys of a server with these settings are in.</summary>
    public static string Folder(ServerOptions options) => Path.Combine(
        options.ConfigFile.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(options.ConfigFile))! : options.DataDirectory, "keys");

    private static string FileOf(string folder, string site) => Path.Combine(folder, site + ".key");

    /// <summary>The key of a site, or null if it has none.</summary>
    public static byte[]? Read(string folder, string site)
    {
        var file = FileOf(folder, site);
        if (!File.Exists(file)) return null;
        var stored = File.ReadAllBytes(file);
        var key = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(stored, null, DataProtectionScope.LocalMachine) : stored;
        return key.Length == Length ? key : throw new CryptographicException($"The key file {file} is damaged.");
    }

    /// <summary>Stores a site's key, such as one typed in from a recovery key.</summary>
    public static void Write(string folder, string site, byte[] key)
    {
        if (key.Length != Length) throw new ArgumentException("A key is 32 bytes.");
        Directory.CreateDirectory(folder);
        PrivateFile.Write(FileOf(folder, site),
            OperatingSystem.IsWindows() ? ProtectedData.Protect(key, null, DataProtectionScope.LocalMachine) : key);
    }

    /// <summary>A site's key, made first if it has none.</summary>
    public static byte[] ReadOrCreate(string folder, string site)
    {
        if (Read(folder, site) is { } key) return key;
        key = RandomNumberGenerator.GetBytes(Length);
        Write(folder, site, key);
        return key;
    }

    /// <summary>A key written out for keeping somewhere safe.</summary>
    public static string Recovery(byte[] key) => string.Join('-', Convert.ToHexString(key).Chunk(8).Select(c => new string(c)));

    /// <summary>The key a recovery key stands for, or null if it is not one.</summary>
    public static byte[]? FromRecovery(string text)
    {
        var hex = new string(text.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());
        return hex.Length == Length * 2 && hex.All(char.IsAsciiHexDigit) ? Convert.FromHexString(hex) : null;
    }
}
