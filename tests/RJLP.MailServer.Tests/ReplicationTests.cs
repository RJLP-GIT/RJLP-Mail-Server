using RJLP.MailServer;
using RJLP.MailServer.Replication;
using RJLP.MailServer.Smtp;
using RJLP.MailServer.Storage;
using MailKit;
using MailStore = RJLP.MailServer.Storage.MailStore;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>A warm standby: mail is not acknowledged until both have it, and the standby can take over.</summary>
public sealed class ReplicationTests : IAsyncLifetime
{
    private const string Password = "takeover please";
    private TestServer _primary = null!;
    private ServerOptions _standby = null!;
    private WebApplication? _host;
    private string _code = "", _settings = "";

    private Replicator Replica => _primary.App.Services.GetRequiredService<Replicator>();

    public async Task InitializeAsync()
    {
        _settings = Directory.CreateTempSubdirectory("settings-test-").FullName;
        _primary = await TestServer.StartAsync(o => o.ConfigFile = Path.Combine(_settings, "primary", "activesync.json"));
        RJLP.MailServer.Admin.ConfigFile.Save(_primary.Options.ConfigFile, _primary.Options);
        var folder = Directory.CreateTempSubdirectory("standby-test-").FullName;
        _standby = new ServerOptions
        {
            Hostname = "localhost", DataDirectory = folder, ConfigFile = Path.Combine(_settings, "standby", "activesync.json"),
            Smtp = new() { Address = "127.0.0.1" }, Admin = new() { Port = -1 }
        };
        var made = ReplicationListener.MakeStandby(_standby, Password, -1);
        await StartStandbyAsync();
        var port = _host!.Services.GetRequiredService<ReplicationListener>().Port;
        _code = port + made[made.IndexOf('.')..];
        // Keep the port when the standby is started again.
        var state = ReplicationState.Load(_standby);
        state.Port = port;
        state.Save(_standby);
    }

    public async Task DisposeAsync()
    {
        await _primary.DisposeAsync();
        await StopStandbyAsync();
        Directory.Delete(_standby.DataDirectory, recursive: true);
        Directory.Delete(_settings, recursive: true);
    }

    private async Task StartStandbyAsync()
    {
        _host = StandbyHost.Build(_standby);
        await _host.StartAsync();
    }

    private async Task StopStandbyAsync()
    {
        if (_host is null) return;
        await _host.StopAsync();
        await _host.DisposeAsync();
        _host = null;
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Timed out waiting for " + what);
    }

    private async Task PairAsync()
    {
        Replica.Connect("127.0.0.1", _code);
        await UntilAsync(() => Replica.Link == ReplicationLink.InSync, "the first copy: " + Replica.Problem);
    }

    private async Task SendAsync(string subject)
    {
        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync("127.0.0.1", _primary.Smtp.Port, SecureSocketOptions.None);
        var message = new MimeMessage { Subject = subject, Body = new TextPart { Text = new string('x', 20_000) } };
        message.From.Add(MailboxAddress.Parse("carol@remote.test"));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }

    // The standby's database as it is on disk this instant, read from a copy so that the real one is not touched.
    private List<string> OnStandby()
    {
        var copy = Path.Combine(_standby.DataDirectory, $"look-{Guid.NewGuid():N}.db");
        File.Copy(ServerHost.DatabaseFile(_standby), copy);
        var key = RJLP.MailServer.Sites.SiteKeys.Read(RJLP.MailServer.Sites.SiteKeys.Folder(_standby), "main");
        using var store = new MailStore(copy, SqliteDb.KeyFor(copy, key));
        var alice = store.FindUser("alice@example.test")!;
        return store.Messages(alice.Id, store.FolderOfType(alice.Id, FolderType.Inbox).Id).Select(m => m.Subject).Order().ToList();
    }

    [Fact]
    public async Task HasEveryAcceptedMessageAndTakesOver()
    {
        _primary.Deliver("alice", TestServer.Message("Before pairing"));
        await PairAsync();
        Assert.Equal(["Before pairing"], OnStandby());

        var sent = Enumerable.Range(1, 8).Select(i => $"Message {i}").ToList();
        await Task.WhenAll(sent.Select(SendAsync));
        // No waiting: "accepted" has to mean the standby has it already.
        Assert.Equal(sent.Append("Before pairing").Order(), OnStandby());

        await _primary.App.StopAsync();
        await StopStandbyAsync();
        ReplicationListener.TakeOver(_standby);
        var options = RJLP.MailServer.Admin.ConfigFile.Load(_standby.ConfigFile);
        // The main server's settings, in this computer's folders.
        Assert.Equal(["example.test"], options.Domains);
        Assert.Equal(_standby.DataDirectory, options.DataDirectory);
        Assert.Equal("primary", ReplicationState.Load(options).Role);
        Assert.Equal(2, ReplicationState.Load(options).Epoch);
        var key = RJLP.MailServer.Sites.SiteKeys.Read(RJLP.MailServer.Sites.SiteKeys.Folder(options), "main");
        using var store = new MailStore(ServerHost.DatabaseFile(options), key);
        var alice = store.FindUser("alice@example.test")!;
        Assert.Equal(9, store.Messages(alice.Id, store.FolderOfType(alice.Id, FolderType.Inbox).Id).Count);
    }

    [Fact]
    public async Task RefusesMailWithoutTheStandbyUntilToldToCarryOn()
    {
        await PairAsync();
        await StopStandbyAsync();
        // The loss shows at the next exchange; whatever is sent meanwhile must be refused, not lost.
        await Assert.ThrowsAsync<SmtpCommandException>(() => SendAsync("Refused"));
        await UntilAsync(() => !Replica.CanAccept, "the loss to be noticed");

        Replica.CarryOnAlone();
        await SendAsync("While alone");

        await StartStandbyAsync();
        await UntilAsync(() => Replica.Link == ReplicationLink.InSync && !Replica.State.Alone, "the standby to catch up");
        Assert.Contains("While alone", OnStandby());
        await SendAsync("Back together");
        Assert.Contains("Back together", OnStandby());
    }

    [Fact]
    public async Task AReplacedServerStopsTakingMail()
    {
        await PairAsync();
        await StopStandbyAsync();
        ReplicationListener.TakeOver(_standby);
        // The server that took over answers on the same port, and says so.
        var successor = new ReplicationListener(_standby, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReplicationListener>.Instance);
        await successor.StartAsync(default);
        try
        {
            await UntilAsync(() => Replica.Link == ReplicationLink.Replaced, "the old server to learn it was replaced: " + Replica.Problem);
            Assert.False(Replica.CanAccept);
            await Assert.ThrowsAsync<SmtpCommandException>(() => SendAsync("Too late"));
        }
        finally { await successor.StopAsync(default); }
    }

    [Fact]
    public async Task CopiesFurtherSitesAndLargeAmountsWithoutDamage()
    {
        await PairAsync();
        var sites = _primary.App.Services.GetRequiredService<RJLP.MailServer.Sites.SiteHost>();
        var site = await sites.CreateAsync("Other", "other.test", "mail.other.test",
            s => s.Get<MailStore>().CreateUser("zoe@other.test", "zoe", "x"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var links = Directory.CreateDirectory(Path.Combine(_primary.Options.DataDirectory, "links")).FullName;
        var large = System.Security.Cryptography.RandomNumberGenerator.GetBytes(21 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(links, "big-attachment.bin"), large);

        // Well past the point where the change log is folded away and begun again, more than once.
        var body = new string('y', 1_000_000);
        for (var i = 0; i < 50; i++)
        {
            _primary.Deliver("alice", TestServer.Message($"Large {i:00}", body));
            if (i % 5 == 0) Assert.True(await Replica.CommittedAsync());
        }
        Assert.True(await Replica.CommittedAsync());
        Assert.Equal(ReplicationLink.InSync, Replica.Link);

        Assert.Equal(50, OnStandby().Count);
        Assert.Equal(large, File.ReadAllBytes(Path.Combine(_standby.DataDirectory, "links", "big-attachment.bin")));
        var relative = Path.GetRelativePath(_primary.Options.DataDirectory, ServerHost.DatabaseFile(site.Options));
        foreach (var (file, key) in new[] { (ServerHost.DatabaseFile(_standby), "main"),
                     (Path.Combine(_standby.DataDirectory, relative), site.Id) })
        {
            var copy = file + ".look";
            File.Copy(file, copy);
            using var db = new SqliteDb(copy, SqliteDb.KeyFor(copy,
                RJLP.MailServer.Sites.SiteKeys.Read(RJLP.MailServer.Sites.SiteKeys.Folder(_standby), key)));
            Assert.Equal(["ok"], db.Query("PRAGMA integrity_check", r => r.Text(0)));
            if (key != "main") Assert.Equal(["zoe@other.test"], db.Query("SELECT email FROM users", r => r.Text(0)));
        }
        Assert.Contains("other.test", File.ReadAllText(Path.Combine(_settings, "standby", "sites.json")));
    }

    [Fact]
    public async Task RefusesAWrongCode()
    {
        var parts = _code.Split('.');
        Replica.Connect("127.0.0.1", $"{parts[0]}.{ReplicationState.NewToken()}.{parts[2]}");
        await UntilAsync(() => Replica.Problem.Length > 0, "a refusal");
        Assert.NotEqual(ReplicationLink.InSync, Replica.Link);
    }
}
