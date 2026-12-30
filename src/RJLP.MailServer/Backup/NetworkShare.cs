using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RJLP.MailServer.Backup;

/// <summary>
/// Signs in to a Windows network share for as long as it is in use. The service runs as an account that has
/// no rights of its own on other computers, so a share usually needs a user name and password.
/// </summary>
public sealed class NetworkShare : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? LocalName;
        public string RemoteName;
        public string? Comment, Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NetResource resource, string password, string user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, bool force);

    private const int Disk = 1, Temporary = 4, AlreadyConnectedDifferently = 1219;
    private readonly string? _share;

    private NetworkShare(string? share) => _share = share;

    /// <summary>Why this folder cannot be signed in to, or null if it can.</summary>
    public static string? Refusal(string folder) =>
        !OperatingSystem.IsWindows()
            ? "Signing in to a share with a user name works on Windows only. On Linux, mount the share and give the folder it is mounted on."
            : !folder.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"A user name is only used for a network share, written like \\server\share." : null;

    /// <summary>Connects if a user name is given; otherwise does nothing.</summary>
    public static NetworkShare Open(string folder, string user, string password)
    {
        if (user.Length == 0) return new NetworkShare(null);
        if (Refusal(folder) is { } why) throw new IOException(why);
        var share = Path.GetPathRoot(folder)!.TrimEnd('\\');
        var resource = new NetResource { Type = Disk, RemoteName = share };
        var error = WNetAddConnection2W(ref resource, password, user, Temporary);
        if (error == AlreadyConnectedDifferently)
            throw new IOException($"Windows is already connected to that computer as someone else, so {share} cannot be opened as {user}.");
        if (error != 0) throw new IOException($"Could not sign in to {share}: {new Win32Exception(error).Message}");
        return new NetworkShare(share);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_share is not null && OperatingSystem.IsWindows()) _ = WNetCancelConnection2W(_share, 0, false);
    }
}
