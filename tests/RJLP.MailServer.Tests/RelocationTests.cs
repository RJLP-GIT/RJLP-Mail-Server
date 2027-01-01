using RJLP.MailServer;
using RJLP.MailServer.Admin;

namespace MailServerTests;

/// <summary>Moving the configuration and data folders.</summary>
public sealed class RelocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "as-move-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    private string Write(string file, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    private static string Json(string path) => path.Replace("\\", "\\\\");

    [Fact]
    public void MovesACombinedFolderAndFollowsItsPaths()
    {
        var old = At("old");
        var config = Write(At("old", "activesync.json"), $$"""
            // kept comment
            { "DataDirectory": "{{Json(old)}}", // and this one
              "Tls": { "CertificateFile": "cert.pfx", "KeyFile": "{{Json(At("elsewhere", "key.pem"))}}" },
              "Outbound": { "DkimKeyFile": "{{Json(At("old", "dkim.pem"))}}" } }
            """);
        Write(At("old", "activesync.json.bak"));
        Write(At("old", "mail.db"), "database");
        Write(At("old", "dkim.pem"));
        Write(At("old", "cert.pfx"));
        Write(At("old", "logs", "today.log"));

        var moved = Relocation.Move(ConfigFile.Load(config), At("new"), At("new"));

        var options = ConfigFile.Load(moved);
        Assert.Equal(At("new"), options.DataDirectory);
        Assert.Equal(At("new", "cert.pfx"), options.Tls.CertificateFile);
        Assert.Equal(At("elsewhere", "key.pem"), options.Tls.KeyFile);
        Assert.Equal(At("new", "dkim.pem"), options.Outbound.DkimKeyFile);
        Assert.Contains("// kept comment", File.ReadAllText(moved));
        Assert.Contains("// and this one", File.ReadAllText(moved));
        Assert.Equal("database", File.ReadAllText(At("new", "mail.db")));
        Assert.True(File.Exists(At("new", "logs", "today.log")));
        Assert.True(File.Exists(At("new", "cert.pfx")));
        // Nothing is taken away by the move itself.
        Assert.True(File.Exists(At("old", "mail.db")));

        Write(At("old", "holiday.jpg"));
        var kept = Relocation.CleanUp(options, config, old);
        Assert.Equal([old], kept);
        Assert.False(File.Exists(At("old", "mail.db")));
        Assert.False(File.Exists(config));
        Assert.False(Directory.Exists(At("old", "logs")));
        Assert.True(File.Exists(At("old", "holiday.jpg")));
    }

    [Fact]
    public void MovesDataAwayFromTheConfiguration()
    {
        var config = Write(At("both", "activesync.json"), """{ "Hostname": "mail.example.com" }""");
        Write(At("both", "data", "mail.db"), "database");

        Relocation.Move(ConfigFile.Load(config), At("both"), At("data2"));

        var options = ConfigFile.Load(config);
        Assert.Equal(At("data2"), options.DataDirectory);
        Assert.Equal("mail.example.com", options.Hostname);
        Assert.Equal("database", File.ReadAllText(At("data2", "mail.db")));
        Assert.Empty(Relocation.CleanUp(options, config, At("both", "data")));
        Assert.True(File.Exists(config));
        Assert.False(Directory.Exists(At("both", "data")));
    }

    [Fact]
    public void RefusesFoldersThatAreInUseOrNested()
    {
        var config = Write(At("old", "activesync.json"), """{ "DataDirectory": "." }""");
        Write(At("taken", "something"));
        var options = ConfigFile.Load(config);
        Assert.Throws<ArgumentException>(() => Relocation.Move(options, At("taken"), At("taken")));
        Assert.Throws<ArgumentException>(() => Relocation.Move(options, At("old"), At("old", "inner")));
        using (RJLP.MailServer.Backup.Restore.LockData(options))
            Assert.Throws<InvalidOperationException>(() => Relocation.Move(options, At("new"), At("new")));
        Assert.False(Directory.Exists(At("new")));
    }
}
