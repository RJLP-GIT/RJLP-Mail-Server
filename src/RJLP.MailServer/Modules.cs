using RJLP.MailServer.Admin;

namespace RJLP.MailServer;

/// <summary>
/// The optional scanners. Each runs as its own service beside the server, installed and removed by its own script
/// in deploy/modules; this records in the configuration whether the server uses it.
/// </summary>
public static class Modules
{
    /// <summary>Switches a module on, at its usual local address, or off. Comments in the file are not kept.</summary>
    public static void Set(string configFile, string module, bool enabled)
    {
        if (!File.Exists(configFile)) throw new ArgumentException($"There is no configuration at {configFile}.");
        var options = ConfigFile.Parse(File.ReadAllText(configFile));
        switch (module)
        {
            case "clamav":
                options.Antivirus.Enabled = enabled;
                if (enabled) (options.Antivirus.Host, options.Antivirus.Port) = ("127.0.0.1", 3310);
                break;
            case "spamscanner": options.Filtering.SpamScannerUrl = enabled ? "http://127.0.0.1:7832" : ""; break;
            default: throw new ArgumentException("The modules are clamav and spamscanner.");
        }
        ConfigFile.Save(configFile, options);
    }
}
