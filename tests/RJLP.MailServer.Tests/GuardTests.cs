using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Send limits, block lists, the message trace, imports, meetings, the installed app and backup copies.</summary>
public sealed class GuardTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private readonly List<HttpClient> _clients = [];

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(o =>
    {
        o.Security.SendLimitPerHour = 3;
        o.Security.SendLimitPerDay = 5;
    });

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await _server.DisposeAsync();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> SendAsync(HttpClient browser,
        HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/mail/api" + path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("X-Admin-Request", "1");
        var response = await browser.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') || text.StartsWith('[') ? JsonDocument.Parse(text).RootElement : default, response);
    }

    private HttpClient Client()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = _server.Https };
        _clients.Add(client);
        return client;
    }

    private async Task<(HttpClient Browser, HttpResponseMessage SignedIn)> EnrolAsync(bool app = false)
    {
        var browser = Client();
        var setup = (await SendAsync(browser, HttpMethod.Post, "/login",
            new { email = "alice@example.test", password = TestServer.Password })).Body.GetProperty("setup");
        var code = Totp.Code(setup.GetProperty("secret").GetString()!, Totp.Step(DateTimeOffset.UtcNow));
        var done = await SendAsync(browser, HttpMethod.Post, "/setup", new { token = setup.GetProperty("token").GetString(), code, app });
        Assert.Equal(HttpStatusCode.OK, done.Status);
        return (browser, done.Response);
    }

    private long Alice => _server.User("alice").Id;

    private List<string> Subjects(string user, long folder) =>
        _server.Store.Messages(_server.User(user).Id, folder).Select(m => m.Subject).ToList();

    [Fact]
    public async Task StopsAMailboxAtItsSendingLimit()
    {
        var (browser, _) = await EnrolAsync();
        Task<(HttpStatusCode Status, JsonElement, HttpResponseMessage)> Send() =>
            SendAsync(browser, HttpMethod.Post, $"/users/{Alice}/mail/send", new { to = "bob@example.test", subject = "x", text = "x" });
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Send()).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send()).Status);
        Assert.Equal(3, Subjects("bob", _server.Folder("bob", FolderType.Inbox)).Count);
        // A mailbox of its own without a limit goes on.
        _server.Store.SetSendLimit(Alice, -1);
        Assert.Equal(HttpStatusCode.OK, (await Send()).Status);
    }

    [Fact]
    public async Task FilesBlockedSendersAsJunkAndRecordsWhatHappened()
    {
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        _server.Store.SaveBlock(Alice, "sender", "@spam.test", allow: false, "");
        delivery.Route("a@spam.test", ["alice@example.test"], TestServer.Message("Offer", from: "a@spam.test"));
        delivery.Route("carol@remote.test", ["alice@example.test"], TestServer.Message("Hello"));
        Assert.Equal(["Hello"], Subjects("alice", _server.Folder("alice", FolderType.Inbox)));
        Assert.Equal(["Offer"], Subjects("alice", delivery.JunkFolder(Alice)));
        var trace = _server.Store.SearchTrace(new TraceQuery(To: "alice@example.test"), 50);
        Assert.Contains(trace, t => t.Sender == "a@spam.test" && t.Outcome == "junk");
        Assert.Contains(trace, t => t.Sender == "carol@remote.test" && t.Outcome == "delivered");

        var auth = _server.App.Services.GetRequiredService<Authenticator>();
        _server.Store.SaveBlock(0, "ip", "203.0.113.0/24", allow: false, "");
        Assert.True(auth.IsLockedOut(IPAddress.Parse("203.0.113.9")));
        Assert.False(auth.IsLockedOut(IPAddress.Parse("198.51.100.9")));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ImportsContactsAndAppointmentsOnce()
    {
        var (browser, _) = await EnrolAsync();
        async Task<JsonElement> Import(int type, string name, string text) => (await SendAsync(browser, HttpMethod.Post,
            $"/folders/{_server.Folder("alice", type)}/import", new { name, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) })).Body;

        const string cards = "BEGIN:VCARD\r\nVERSION:3.0\r\nN:Lovelace;Ada\r\nFN:Ada Lovelace\r\nEMAIL:ada@remote.test\r\nEND:VCARD\r\n" +
            "BEGIN:VCARD\r\nVERSION:3.0\r\nN:Hopper;Grace\r\nFN:Grace Hopper\r\nEND:VCARD\r\n";
        Assert.Equal(2, (await Import(FolderType.Contacts, "a.vcf", cards)).GetProperty("added").GetInt32());
        Assert.Equal(2, (await Import(FolderType.Contacts, "a.vcf", cards)).GetProperty("duplicates").GetInt32());
        Assert.Equal(1, (await Import(FolderType.Contacts, "b.csv",
            "First Name,Last Name,E-mail Address,Company\r\nAlan,Turing,alan@remote.test,\"Bletchley, Park\"\r\n")).GetProperty("added").GetInt32());

        const string calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:one\r\nSUMMARY:Review\r\n" +
            "DTSTART:20300105T100000Z\r\nDTEND:20300105T110000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        Assert.Equal(1, (await Import(FolderType.Calendar, "c.ics", calendar)).GetProperty("added").GetInt32());

        // Those who can see when alice is busy learn the times only.
        var busy = await SendAsync(browser, HttpMethod.Get,
            $"/users/{Alice}/freebusy?who=alice@example.test,nobody@remote.test&from=2030-01-05T00:00:00Z&to=2030-01-06T00:00:00Z");
        Assert.Equal(1, busy.Body[0].GetProperty("busy").GetArrayLength());
        Assert.False(busy.Body[1].GetProperty("known").GetBoolean());
        Assert.DoesNotContain("Review", busy.Body.GetRawText());
    }

    [Fact]
    public async Task InvitesGuestsAndTellsThemWhenItIsOff()
    {
        var (browser, _) = await EnrolAsync();
        var calendar = _server.Folder("alice", FolderType.Calendar);
        var start = DateTime.UtcNow.AddDays(2);
        var made = await SendAsync(browser, HttpMethod.Post, $"/folders/{calendar}/items", new
        {
            subject = "Planning", start, end = start.AddHours(1), allDay = false, repeat = "none", attendees = new[] { "bob@example.test" }
        });
        Assert.Equal(HttpStatusCode.OK, made.Status);
        var inbox = _server.Folder("bob", FolderType.Inbox);
        Assert.Equal(["Planning"], Subjects("bob", inbox));

        var items = (await SendAsync(browser, HttpMethod.Get, $"/folders/{calendar}/items")).Body;
        Assert.Equal("bob@example.test", items[0].GetProperty("data").GetProperty("attendees")[0].GetString());
        await SendAsync(browser, HttpMethod.Delete, $"/folders/{calendar}/items/{items[0].GetProperty("id").GetInt64()}");
        Assert.Contains("Canceled: Planning", Subjects("bob", inbox));
    }

    [Fact]
    public async Task RemindsOfWhatIsAboutToStart()
    {
        var (browser, _) = await EnrolAsync();
        var start = DateTime.UtcNow.AddMinutes(10);
        await SendAsync(browser, HttpMethod.Post, $"/folders/{_server.Folder("alice", FolderType.Calendar)}/items",
            new { subject = "Call", start, end = start.AddHours(1), allDay = false, repeat = "none", reminderMinutes = 15 });
        var due = (await SendAsync(browser, HttpMethod.Get, $"/users/{Alice}/reminders?today={DateTime.Now:yyyy-MM-dd}")).Body;
        Assert.Equal("Call", Assert.Single(due.EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task KeepsTheInstalledAppSignedInUntilItIsSignedOut()
    {
        var (app, signedIn) = await EnrolAsync(app: true);
        Assert.Contains("max-age", string.Join(";", signedIn.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);
        Assert.True((await SendAsync(app, HttpMethod.Get, "/session")).Body.GetProperty("app").GetBoolean());
        var session = Assert.Single(_server.Store.AppSessions(Alice));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(app, HttpMethod.Delete, $"/users/{Alice}/appsessions/{session.Id}")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(app, HttpMethod.Get, "/mailboxes")).Status);

        foreach (var file in new[] { "manifest.webmanifest", "sw.js", "icon-192.png", "icon-512.png", "calendar.js" })
            Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("/mail/" + file)).StatusCode);
        Assert.Equal("/mail", (await app.GetAsync("/mail/sw.js")).Headers.GetValues("Service-Worker-Allowed").Single());
    }

    [Fact]
    public async Task ChecksBackupsAndCopiesThemElsewhere()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var storage = new HttpListener { Prefixes = { $"http://127.0.0.1:{port}/" } };
        storage.Start();
        byte[] stored = [];
        var authorizations = new List<string>();
        var serving = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var context = await storage.GetContextAsync();
                authorizations.Add(context.Request.Headers["Authorization"] ?? "");
                if (context.Request.HttpMethod == "PUT")
                {
                    using var body = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(body);
                    stored = body.ToArray();
                }
                else await context.Response.OutputStream.WriteAsync(stored);
                context.Response.Close();
            }
        });

        var folder = Path.Combine(_server.Options.DataDirectory, "elsewhere");
        _server.Options.Backup.Passphrase = "a long passphrase";
        _server.Options.Backup.CopyTo = folder;
        _server.Options.Backup.S3 = new S3Options { Endpoint = $"http://127.0.0.1:{port}", Bucket = "mail", AccessKey = "key", SecretKey = "secret" };
        var service = _server.App.Services.GetRequiredService<BackupService>();
        var file = await service.CreateAsync(full: true);
        await serving.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(service.LastResult!.Ok, service.LastResult.Message);
        Assert.Equal(stored, await File.ReadAllBytesAsync(Path.Combine(folder, file.Name)));
        Assert.All(authorizations, a => Assert.StartsWith("AWS4-HMAC-SHA256 Credential=key/", a));
        Assert.Throws<InvalidDataException>(() =>
            RemoteCopy.Verify(Path.Combine(folder, file.Name), "the wrong one", _server.Options.DataDirectory));
    }
}
