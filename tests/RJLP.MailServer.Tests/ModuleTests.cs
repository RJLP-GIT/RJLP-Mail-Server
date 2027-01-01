using RJLP.MailServer;
using RJLP.MailServer.Admin;

namespace MailServerTests;

/// <summary>Switching the scanner modules on and off.</summary>
public sealed class ModuleTests
{
    [Fact]
    public void SettingsFromVersionOneStillLoad()
    {
        var old = ConfigFile.Parse("""{ "Filtering": { "RspamdUrl": "" } }""");
        Assert.Equal("", old.Filtering.RspamdUrl);
        Assert.Null(ConfigFile.Clone(new ServerOptions()).Filtering.RspamdUrl);
    }

    [Fact]
    public void SwitchesModulesInTheConfiguration()
    {
        var file = Path.Combine(Path.GetTempPath(), $"as-module-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """{ "Hostname": "mail.example.com" }""");
        try
        {
            Modules.Set(file, "clamav", true);
            Modules.Set(file, "spamscanner", true);
            var options = ConfigFile.Load(file);
            Assert.True(options.Antivirus.Enabled);
            Assert.Equal("http://127.0.0.1:7832", options.Filtering.SpamScannerUrl);
            Assert.Equal("mail.example.com", options.Hostname);
            Modules.Set(file, "spamscanner", false);
            Assert.Equal("", ConfigFile.Load(file).Filtering.SpamScannerUrl);
            Assert.Throws<ArgumentException>(() => Modules.Set(file, "other", true));
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".bak");
        }
    }
}
