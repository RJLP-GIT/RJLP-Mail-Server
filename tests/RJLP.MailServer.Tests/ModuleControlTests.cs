using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>Searching the message trace, and managing the scanner modules from the administration pages.</summary>
public sealed class ModuleControlTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private ModuleControl _control = null!;
    private string _state = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        File.WriteAllText(_server.Options.ConfigFile, "{}");
        _control = _server.App.Services.GetRequiredService<ModuleControl>();
        _control.StateFolder = _state = Directory.CreateTempSubdirectory("eas-modules-").FullName;
        _admin = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new CookieContainer()
        }) { BaseAddress = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal))) };
        _admin.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        (await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = TestServer.Password, token })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
        Directory.Delete(_state, true);
    }

    private static byte[] WithFiles(params string[] names)
    {
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("carol@remote.test"));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        message.Subject = "Files";
        var builder = new BodyBuilder { TextBody = "Here" };
        foreach (var name in names) builder.Attachments.Add(name, new byte[] { 1, 2, 3 }, new ContentType("application", "octet-stream"));
        message.Body = builder.ToMessageBody();
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    [Fact]
    public void SearchesTheTraceWithWildcards()
    {
        var store = _server.Store;
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        delivery.Route("carol@remote.test", ["alice@example.test"], WithFiles("Invoice 7.pdf", "notes.txt"));
        delivery.Route("dave@other.test", ["bob@example.test"], WithFiles("setup.exe"));
        delivery.Route("erin_x@other.test", ["bob@example.test"], WithFiles());

        List<string> Senders(TraceQuery query) => [.. store.SearchTrace(query, 100).Select(t => t.Sender).Order()];
        Assert.Equal(["carol@remote.test"], Senders(new(From: "*@remote.test")));
        Assert.Equal(["carol@remote.test"], Senders(new(From: "c?rol@*")));
        // With a wildcard the pattern covers the whole value; without, any part of it.
        Assert.Empty(Senders(new(From: "*remote")));
        Assert.Equal(["carol@remote.test"], Senders(new(From: "REMOTE")));
        // The database's own wildcards are only text here.
        Assert.Equal(["erin_x@other.test"], Senders(new(From: "_x")));
        Assert.Empty(Senders(new(From: "%")));
        Assert.Equal(["carol@remote.test"], Senders(new(To: "alice*")));

        Assert.Equal(["carol@remote.test"], Senders(new(Attachment: "*.pdf")));
        Assert.Equal(["carol@remote.test"], Senders(new(Attachment: "invoice")));
        Assert.Equal(["carol@remote.test"], Senders(new(Attachment: "*.txt")));
        // A pattern must fit one name, not run from one into the next.
        Assert.Empty(Senders(new(Attachment: "invoice*.txt")));
        Assert.Equal(["erin_x@other.test"], Senders(new(HasAttachments: false)));
        Assert.Equal(2, store.SearchTrace(new(HasAttachments: true), 100).Count);
        Assert.Single(store.SearchTrace(new(HasAttachments: true), 1));
        Assert.Empty(Senders(new(Since: DateTime.UtcNow.AddHours(1))));
        Assert.Empty(Senders(new(Until: DateTime.UtcNow.AddHours(-1))));
        Assert.Equal(3, Senders(new(Outcome: "delivered")).Count);
        var entry = store.SearchTrace(new(Attachment: "setup.exe"), 10).Single();
        Assert.Equal(["setup.exe"], entry.Files);
        Assert.True(entry.Size > 0);
    }

    [Fact]
    public async Task TheTraceShowsNothingUntilAsked()
    {
        _server.Store.Trace("a@remote.test", "alice@example.test", new TraceMessage("<1@x>", ["a.pdf"], 10), "delivered");
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/api/trace")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/api/trace?since=yesterday")).StatusCode);
        var found = await _admin.GetFromJsonAsync<JsonElement>("/api/trace?from=*@remote.test&attachment=*.pdf&has=yes&since=2000-01-01T00:00:00Z");
        Assert.False(found.GetProperty("truncated").GetBoolean());
        Assert.Equal("a.pdf", found.GetProperty("rows")[0].GetProperty("files")[0].GetString());
    }

    [Fact]
    public void KeepsSubjectsNamesAndAddressesEncryptedAndSearchable()
    {
        var store = _server.Store;
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        TraceOrigin.From(IPAddress.Parse("::ffff:203.0.113.11"));
        delivery.Route("carol@remote.test", ["alice@example.test"], WithFiles("Secret plan.pdf"));
        TraceOrigin.From(IPAddress.Parse("10.0.0.1"));
        delivery.Route("alice@example.test", ["bob@example.test"], TestServer.Message("Lunch", from: "alice@example.test"), _server.User("alice"));
        delivery.Route("alice@example.test", ["dave@remote.test"], TestServer.Message("Lunch out", from: "alice@example.test"), _server.User("alice"));
        TraceOrigin.From(null);

        List<string> To(TraceQuery query) => [.. store.SearchTrace(query, 100).Select(t => t.Recipient).Order()];
        Assert.Equal(["alice@example.test"], To(new(Subject: "file?")));
        Assert.Equal(["bob@example.test", "dave@remote.test"], To(new(Subject: "lunch")));
        Assert.Equal(["bob@example.test"], To(new(Direction: "internal")));
        Assert.Equal(["alice@example.test"], To(new(Direction: "incoming")));
        Assert.Equal(["dave@remote.test"], To(new(Direction: "outgoing")));
        Assert.Equal(["alice@example.test"], To(new(Ip: "203.0.113.0/24")));
        Assert.Equal(["alice@example.test"], To(new(Ip: "203.0.113.*")));
        Assert.Empty(To(new(Ip: "203.0.113.1"))); // one whole address, not the start of another
        Assert.Equal(2, To(new(Ip: "10.0.0.1")).Count);
        // The queue carries the address to the entries made when the message is sent.
        Assert.Equal("10.0.0.1", store.DueQueue(10).Single().Origin);

        using var db = new SqliteDb(ServerHost.DatabaseFile(_server.Options));
        var stored = db.Query("SELECT subject || files || ip FROM trace", r => r.Text(0));
        Assert.All(stored, value => Assert.StartsWith("e:", value));
        Assert.DoesNotContain(stored, value => value.Contains("Secret") || value.Contains("203.0.113"));
        // A copy of the database with another key shows nothing of them.
        Assert.Null(new TraceCipher(Path.Combine(_state, "other.key")).Open(db.Query("SELECT subject FROM trace LIMIT 1", r => r.Text(0))[0]));
    }

    [Fact]
    public void AppliesTheServersOwnSpamListsAndLanguages()
    {
        var address = IPAddress.Parse("203.0.113.9");
        List<string> list = ["ann@good.test", "@example.org", "198.51.100.0/24", "203.0.113.9"];
        Assert.True(InboundFilter.Listed(list, "Ann@Good.test", IPAddress.Loopback));
        Assert.True(InboundFilter.Listed(list, "x@mail.example.org", IPAddress.Loopback));
        Assert.True(InboundFilter.Listed(list, "x@y.test", address));
        Assert.True(InboundFilter.Listed(list, "x@y.test", IPAddress.Parse("198.51.100.77")));
        Assert.False(InboundFilter.Listed(list, "bob@good.test", IPAddress.Loopback));
        Assert.False(InboundFilter.Listed(list, "x@notexample.org", IPAddress.Loopback));

        using var answer = JsonDocument.Parse("""{"isSpam":false,"score":2.5,"threshold":5,"results":{"language":{"language":"fr"}}}""");
        Assert.False(InboundFilter.Judge(answer.RootElement, new() { SpamLanguages = ["en", "fr"] }).Junk);
        var other = InboundFilter.Judge(answer.RootElement, new() { SpamLanguages = ["en"] });
        Assert.Equal((true, 5.5, "fr"), (other.Junk, other.Score, other.WrongLanguage));
    }

    private Task<HttpResponseMessage> Ask(string path) => _admin.PostAsync("/api/modules/" + path, null);
    private Task<JsonElement> Modules() => _admin.GetFromJsonAsync<JsonElement>("/api/modules");
    private string RequestFile => Path.Combine(_server.Options.DataDirectory, "module-requests", "request");

    [Fact]
    public async Task SwitchesModulesOnAndOffAtOnceAndAsksTheHelperForTheRest()
    {
        Assert.False((await Modules()).GetProperty("helper").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await Ask("clamav/start")).StatusCode);
        (await Ask("clamav/enable")).EnsureSuccessStatusCode();
        (await Ask("spamscanner/enable")).EnsureSuccessStatusCode();
        Assert.True(_server.Options.Antivirus.Enabled);
        Assert.Equal("http://127.0.0.1:7832", _server.Options.Filtering.SpamScannerUrl);
        Assert.Contains("127.0.0.1:7832", File.ReadAllText(_server.Options.ConfigFile));
        (await Ask("spamscanner/disable")).EnsureSuccessStatusCode();
        Assert.Equal("", _server.Options.Filtering.SpamScannerUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await Ask("other/start")).StatusCode);

        File.WriteAllText(Path.Combine(_state, "state.txt"), "helper=1\nclamav.installed=yes\nclamav.running=yes\n");
        Assert.Equal(HttpStatusCode.NotFound, (await Ask("clamav/format-disk")).StatusCode);
        (await Ask("clamav/remove")).EnsureSuccessStatusCode();
        Assert.False(_server.Options.Antivirus.Enabled); // no more mail goes to it
        Assert.Matches("^[0-9a-f]{32} clamav remove\n$", File.ReadAllText(RequestFile));
        Assert.Equal(HttpStatusCode.Conflict, (await Ask("clamav/stop")).StatusCode);
        var modules = await Modules();
        Assert.Equal("waiting", modules.GetProperty("job").GetProperty("state").GetString());
        Assert.True(modules.GetProperty("clamav").GetProperty("state").GetProperty("running").GetBoolean());

        // What the helper does: take the request, report, and say how it went.
        File.Delete(RequestFile);
        (await Ask("clamav/install")).EnsureSuccessStatusCode();
        var id = File.ReadAllText(RequestFile)[..32];
        File.Delete(RequestFile);
        File.WriteAllText(Path.Combine(_state, "job.log"), "Installed.");
        File.WriteAllText(Path.Combine(_state, "job.txt"), $"{id} clamav install ok\n");
        Assert.Equal("Installed.", (await Modules()).GetProperty("job").GetProperty("log").GetString());
        for (var i = 0; i < 100 && !_server.Options.Antivirus.Enabled; i++) await Task.Delay(100);
        Assert.True(_server.Options.Antivirus.Enabled);
    }

    [Fact]
    public async Task TriesAndTeachesTheSpamFilterWithItsSecretAndOwnScore()
    {
        var learned = new List<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:7832");
        await using var scanner = builder.Build();
        bool Known(HttpContext http) => http.Request.Headers.Authorization == "Bearer 0123456789abcdef0123456789abcdef";
        scanner.MapGet("/health", () => Results.Json(new { ok = true, version = "9.9.9" }));
        scanner.MapPost("/scan", (HttpContext http) => !Known(http) ? Results.StatusCode(401) : Results.Json(new
        {
            isSpam = false, score = 3.5, threshold = 5, tests = new[] { new { name = "BAYES_50", score = 3.5, description = "Unsure" } }
        }));
        scanner.MapPost("/learn/{kind}", (string kind, HttpContext http) =>
        {
            if (!Known(http)) return Results.StatusCode(401);
            learned.Add(kind);
            return Results.Json(new { ok = true });
        });
        try { await scanner.StartAsync(); }
        catch (IOException) { return; } // a real Spam Scanner is using the port on this computer

        File.WriteAllText(Path.Combine(_state, "spamscanner.token"), "0123456789abcdef0123456789abcdef\n");
        _server.Options.Filtering.SpamScannerUrl = "http://127.0.0.1:7832";
        var data = Convert.ToBase64String(Encoding.ASCII.GetBytes("Subject: x\r\n\r\ny\r\n"));
        async Task<JsonElement> Scan() => await (await _admin.PostAsJsonAsync("/api/modules/spamscanner/scan", new { data }))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.False((await Scan()).GetProperty("junk").GetBoolean());
        _server.Options.Filtering.SpamThreshold = 3;
        Assert.True((await Scan()).GetProperty("junk").GetBoolean());
        (await _admin.PostAsJsonAsync("/api/modules/spamscanner/learn", new { data, kind = "spam" })).EnsureSuccessStatusCode();
        Assert.Equal(["spam"], learned);

        // Junk and Not junk in a mailbox teach the filter, once for each change.
        _server.Deliver("alice", TestServer.Message("Offer"));
        var user = _server.User("alice").Id;
        var id = _server.Store.Messages(user, _server.Folder("alice", FolderType.Inbox)).Single().Id;
        async Task Act(string action) =>
            (await _admin.PostAsJsonAsync($"/api/users/{user}/mail/messages/{id}", new { action })).EnsureSuccessStatusCode();
        async Task Learned(int count)
        {
            for (var i = 0; i < 100 && learned.Count < count; i++) await Task.Delay(50);
            await Task.Delay(100);
            Assert.Equal(count, learned.Count);
        }
        await Act("junk");
        await Learned(2);
        await Act("junk");
        await Learned(2);
        await Act("notjunk");
        await Learned(3);
        Assert.Equal(["spam", "spam", "ham"], learned);
        _server.Options.Filtering.IgnoreJunkReports = true;
        await Act("junk");
        await Learned(3);
        var modules = await Modules();
        Assert.Equal("9.9.9", modules.GetProperty("spamscanner").GetProperty("version").GetString());
        Assert.True(modules.GetProperty("spamscanner").GetProperty("canLearn").GetBoolean());

        // The secret goes only to the scanner on this computer.
        _server.Options.Filtering.SpamScannerUrl = "http://192.0.2.1:7832";
        Assert.Null(_control.SpamToken());
    }

    [Fact]
    public async Task SendsCommandsToClamd()
    {
        using var clamd = new TcpListener(IPAddress.Loopback, 0);
        clamd.Start();
        _server.Options.Antivirus.Port = ((IPEndPoint)clamd.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            using var client = await clamd.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var command = new byte["zRELOAD\0".Length];
            await stream.ReadExactlyAsync(command);
            await stream.WriteAsync("RELOADING\0"u8.ToArray());
            return Encoding.ASCII.GetString(command);
        });
        (await Ask("clamav/reload")).EnsureSuccessStatusCode();
        Assert.Equal("zRELOAD\0", await served);
    }
}
