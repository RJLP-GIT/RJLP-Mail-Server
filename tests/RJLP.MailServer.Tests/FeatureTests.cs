using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Two-factor sign-in, the mailbox viewer, backups and export.</summary>
public sealed class FeatureTests : IAsyncLifetime
{
    private const string AdminPassword = "administrator pass";
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private Uri _adminUrl = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        _adminUrl = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = Client();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private HttpClient Client()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = _adminUrl };
        client.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, HttpMethod method, string path, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.SendAsync(new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length > 0 ? JsonDocument.Parse(text).RootElement : default;
    }

    private Task<JsonElement> Api(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        JsonAsync(_admin, method, path, body, expected);

    private async Task SignInAsync()
    {
        await Api(HttpMethod.Get, "/api/session");
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        await Api(HttpMethod.Post, "/api/setup", new { name = "admin", password = AdminPassword, token });
    }

    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(2000000000, "69279037")]
    public void TotpMatchesTheStandardTestVectors(long seconds, string expected) =>
        Assert.Equal(expected, Totp.Code("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Step(DateTimeOffset.FromUnixTimeSeconds(seconds)), 8));

    [Fact]
    public async Task TwoFactorSignIn()
    {
        await SignInAsync();
        await Api(HttpMethod.Post, "/api/admin/totp/begin", new { password = "wrong" }, HttpStatusCode.Forbidden);
        var setup = await Api(HttpMethod.Post, "/api/admin/totp/begin", new { password = AdminPassword });
        var secret = setup.GetProperty("secret").GetString()!;
        Assert.StartsWith("data:image/png;base64,", setup.GetProperty("qr").GetString());
        string Now() => Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow));

        var enrolment = Now();
        var codes = (await Api(HttpMethod.Post, "/api/admin/totp/enable", new { code = enrolment }))
            .GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(10, codes.Count);

        using var other = Client();
        object Login(string? code) => new { name = "admin", password = AdminPassword, code };
        var asked = await JsonAsync(other, HttpMethod.Post, "/api/login", Login(null), HttpStatusCode.Unauthorized);
        Assert.True(asked.GetProperty("totpRequired").GetBoolean());
        await JsonAsync(other, HttpMethod.Get, "/api/users", expected: HttpStatusCode.Unauthorized);
        // A code works once.
        await JsonAsync(other, HttpMethod.Post, "/api/login", Login(enrolment), HttpStatusCode.Unauthorized);
        await JsonAsync(other, HttpMethod.Post, "/api/login", Login(codes[0]));
        await JsonAsync(other, HttpMethod.Get, "/api/users");
        await JsonAsync(other, HttpMethod.Post, "/api/login", Login(codes[0]), HttpStatusCode.Unauthorized);

        await Api(HttpMethod.Post, "/api/admin/totp/disable", new { password = AdminPassword, code = codes[1] });
        await JsonAsync(other, HttpMethod.Post, "/api/login", Login(null));
    }

    [Fact]
    public async Task OpensReadsAndSendsFromAMailbox()
    {
        _server.Deliver("alice", TestServer.Message("Quarterly figures", "See attached", attachment: [1, 2, 3]));
        var alice = _server.User("alice").Id;
        await Api(HttpMethod.Get, $"/api/users/{alice}/mail/folders", expected: HttpStatusCode.Unauthorized);
        await SignInAsync();

        var inbox = _server.Folder("alice", FolderType.Inbox);
        var list = await Api(HttpMethod.Get, $"/api/users/{alice}/mail/folders/{inbox}/messages?q=figures");
        var id = list.GetProperty("messages")[0].GetProperty("id").GetInt64();
        var message = await Api(HttpMethod.Get, $"/api/users/{alice}/mail/messages/{id}");
        Assert.Contains("See attached", message.GetProperty("text").GetString());
        Assert.Equal("data.bin", message.GetProperty("attachments")[0].GetProperty("name").GetString());
        Assert.Equal(new byte[] { 1, 2, 3 }, await _admin.GetByteArrayAsync($"/api/users/{alice}/mail/messages/{id}/attachments/0"));

        // Another mailbox cannot be used to reach the message.
        await Api(HttpMethod.Get, $"/api/users/{_server.User("bob").Id}/mail/messages/{id}", expected: HttpStatusCode.NotFound);

        await Api(HttpMethod.Post, $"/api/users/{alice}/mail/send", new { to = "bob@example.test", subject = "Re: figures", text = "Thanks", replyTo = id });
        Assert.Single(_server.Store.Messages(_server.User("bob").Id, _server.Folder("bob", FolderType.Inbox)));
        Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Sent)));

        await Api(HttpMethod.Post, $"/api/users/{alice}/mail/messages/{id}", new { action = "delete" });
        Assert.Empty(_server.Store.Messages(alice, inbox));
        Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Deleted)));

        var export = await _admin.GetByteArrayAsync($"/api/users/{alice}/export");
        using var zip = new ZipArchive(new MemoryStream(export));
        Assert.Equal(2, zip.Entries.Count(e => e.FullName.EndsWith(".eml")));
        Assert.Contains(zip.Entries, e => e.FullName.StartsWith("Mail/Sent Items/"));
    }

    private BackupService Backups => _server.App.Services.GetRequiredService<BackupService>();

    private List<string> Subjects(MailStore store)
    {
        var alice = store.FindUser("alice@example.test")!;
        return store.Messages(alice.Id, store.FolderOfType(alice.Id, FolderType.Inbox).Id).Select(m => m.Subject).Order().ToList();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a long passphrase")]
    public async Task DifferentialBackupRestoresTogetherWithItsFullOne(string passphrase)
    {
        _server.Options.Backup.Passphrase = passphrase;
        var big = new string('x', 200_000);
        _server.Deliver("alice", TestServer.Message("before", big));
        var full = await Backups.CreateAsync(full: true);
        _server.Deliver("alice", TestServer.Message("after", "new since the full backup"));
        var differential = await Backups.CreateAsync(full: false);

        Assert.True(full.Full);
        Assert.False(differential.Full);
        Assert.Equal(passphrase.Length > 0, differential.Encrypted);

        // Restore on an empty machine, using the command line.
        var directory = Directory.CreateTempSubdirectory("eas-restore-").FullName;
        try
        {
            var config = Path.Combine(directory, "activesync.json");
            File.WriteAllText(config, JsonSerializer.Serialize(new { DataDirectory = "data", Backup = new { Passphrase = passphrase } }));
            var archive = Backups.PathOf(differential.Name);
            Assert.Equal(0, await Cli.RunAsync(["--config", config, "backup", "restore", archive, "--only", "mailboxes,system"]));
            using var restored = new MailStore(Path.Combine(directory, "data", "mail.db"));
            Assert.Equal(["after", "before"], Subjects(restored));
            var alice = restored.FindUser("alice@example.test")!;
            var older = restored.Search(alice.Id, "before", null, 10).Single();
            Assert.True(restored.GetRaw(alice.Id, older.Id)!.Length > big.Length);
            Assert.True(File.Exists(Path.Combine(directory, "data", "selfsigned.pfx")));

            // Without the full backup beside it a differential one is refused, and nothing is changed.
            var lonely = Path.Combine(directory, differential.Name);
            File.Copy(archive, lonely);
            Assert.Equal(1, await Cli.RunAsync(["--config", config, "backup", "restore", lonely]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task DamagedOrWronglyKeyedBackupsAreRefused()
    {
        _server.Options.Backup.Passphrase = "a long passphrase";
        var file = Backups.PathOf((await Backups.CreateAsync(full: true)).Name);
        var options = _server.Options;
        Assert.Throws<InvalidDataException>(() => Restore.Prepare(options, file, "not the passphrase", ["mailboxes"]));
        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, bytes[..^100]);
        Assert.Throws<InvalidDataException>(() => Restore.Prepare(options, file, "a long passphrase", ["mailboxes"]));
        Assert.False(Restore.IsPending(options));
    }

    [Fact]
    public async Task ChangingThePassphraseStartsANewFullBackup()
    {
        _server.Options.Backup.Passphrase = "the first passphrase";
        await Backups.CreateAsync(full: true);
        Assert.False((await Backups.CreateAsync(full: false)).Full);
        _server.Options.Backup.Passphrase = "the second passphrase";
        Assert.True((await Backups.CreateAsync(full: false)).Full);
        Assert.False((await Backups.CreateAsync(full: false)).Full);
    }

    [Fact]
    public async Task OldBackupsArePruned()
    {
        _server.Options.Backup.KeepFull = 1;
        var first = await Backups.CreateAsync(full: true);
        await Backups.CreateAsync(full: false);
        var second = await Backups.CreateAsync(full: true);
        Assert.Equal(second.Name, Assert.Single(Backups.List()).Name);
        Assert.NotEqual(first.Name, second.Name);
        Assert.Throws<ArgumentException>(() => Backups.PathOf("../mail.db"));
    }

    [Fact]
    public async Task ScheduledBackupsRunOnceWhenDue()
    {
        var schedule = new BackupSchedule { Enabled = true, Days = [DayOfWeek.Sunday], Time = "02:00" };
        var sunday = new DateTime(2026, 12, 27, 2, 0, 0);
        Assert.Equal(sunday, BackupService.LastDue(schedule, sunday.AddDays(3)));
        Assert.Equal(sunday.AddDays(-7), BackupService.LastDue(schedule, sunday.AddMinutes(-1)));
        Assert.Equal(sunday.AddDays(7), BackupService.NextDue(schedule, sunday));

        _server.Options.Backup.Full = new() { Enabled = true, Days = Enum.GetValues<DayOfWeek>().ToList(), Time = "00:00" };
        await Backups.RunDueAsync(DateTime.UtcNow);
        Assert.Empty(Backups.List()); // times before the schedule existed are not caught up
        var later = DateTime.UtcNow.AddDays(2);
        await Backups.RunDueAsync(later);
        await Backups.RunDueAsync(later.AddSeconds(30));
        Assert.Single(Backups.List());
    }

    [Fact]
    public async Task BackupSettingsAreSavedAndTheRestoreNeedsThePassword()
    {
        await SignInAsync();
        object Settings(string passphrase, string[] days) => new
        {
            clearPassphrase = false,
            settings = new
            {
                directory = "", configuration = true, mailboxes = true, system = true, passphrase, keepFull = 2,
                full = new { enabled = true, time = "03:15", days },
                differential = new { enabled = false, time = "02:00", days = Array.Empty<string>() }
            }
        };
        await Api(HttpMethod.Put, "/api/backups/settings", Settings("short", ["Monday"]), HttpStatusCode.BadRequest);
        await Api(HttpMethod.Put, "/api/backups/settings", Settings("a long passphrase", []), HttpStatusCode.BadRequest);
        await Api(HttpMethod.Put, "/api/backups/settings", Settings("a long passphrase", ["Monday"]));

        var state = await Api(HttpMethod.Get, "/api/backups");
        Assert.True(state.GetProperty("hasPassphrase").GetBoolean());
        Assert.Equal("", state.GetProperty("settings").GetProperty("passphrase").GetString());
        Assert.Equal("Monday", state.GetProperty("settings").GetProperty("full").GetProperty("days")[0].GetString());
        Assert.DoesNotContain("a long passphrase", (await Api(HttpMethod.Get, "/api/settings")).GetRawText());

        var file = (await Api(HttpMethod.Post, "/api/backups", new { full = true })).GetProperty("name").GetString();
        await Api(HttpMethod.Post, "/api/backups/restore", new { name = file, password = "wrong", components = new[] { "mailboxes" } },
            HttpStatusCode.Forbidden);
        Assert.False(Restore.IsPending(_server.Options));
    }
}

/// <summary>The files shipped with the repository.</summary>
public sealed class ShippedFilesTests
{
    [Fact]
    public void ExampleConfigurationIsValid()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "rjlp-mail-server.example.json"))) folder = folder.Parent!;
        var options = RJLP.MailServer.Admin.ConfigFile.Parse(File.ReadAllText(Path.Combine(folder.FullName, "rjlp-mail-server.example.json")));
        Assert.Equal([DayOfWeek.Sunday], options.Backup.Full.Days);
    }
}
