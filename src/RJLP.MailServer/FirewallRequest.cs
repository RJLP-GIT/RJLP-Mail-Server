using System.Globalization;
using System.Net;

namespace RJLP.MailServer;

/// <summary>
/// Opening a port in the Windows Firewall takes administrator rights, which this server does not have. It writes
/// down the port of the administration pages when other computers are to reach them, or 0 when they are not, and a
/// small task set up by the install script adjusts the firewall rule to match.
/// </summary>
public static class FirewallRequest
{
    /// <summary>Whether the administration pages listen for other computers.</summary>
    public static bool Exposed(ServerOptions options) => options.Admin.Port != 0 &&
        (!IPAddress.TryParse(options.Admin.Address, out var address) || !IPAddress.IsLoopback(address));

    /// <summary>Where the port is written for the task.</summary>
    public static string File_(ServerOptions options) => Path.Combine(options.DataDirectory, "firewall-request", "admin-port");

    /// <summary>Where the task reports what it has opened. Only administrators can write there.</summary>
    public static string StateFile { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RJLP-Mail-Server-Firewall", "state.txt")
        : "";

    /// <summary>Writes what is wanted, as the server starts.</summary>
    public static void Write(ServerOptions options, ILogger log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_(options))!);
            File.WriteAllText(File_(options), (Exposed(options) ? options.Admin.Port : 0).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("The firewall request could not be written: {Error}", ex.Message);
        }
    }

    /// <summary>The port the task has opened for the administration pages (0 for none), or null if it has not reported.</summary>
    public static int? Opened()
    {
        try
        {
            return File.Exists(StateFile) && File.ReadAllText(StateFile).Trim().Split('=') is ["port", var value] &&
                   int.TryParse(value, out var port) ? port : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
