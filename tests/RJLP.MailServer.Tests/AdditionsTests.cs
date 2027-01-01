using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>Cleanup, rooms, richer rules, file links, setup sheets, the Outlook trace and the health page.</summary>
public sealed class AdditionsTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private readonly List<HttpClient> _clients = [];

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync(o => o.Outbound.DnsServer = "127.0.0.1");
        var address = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = Client(address);
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        await PostAsync("/api/setup", new { name = "admin", password = TestServer.Password, token });
    }

    [Fact]
    public async Task HealthPageListsWhereThingsAreKept()
    {
        var storage = await _admin.GetFromJsonAsync<JsonElement>("/api/storage");
        Assert.Equal(typeof(ServerOptions).Assembly.GetName().Version!.ToString(3), storage.GetProperty("version").GetString());
        var places = storage.GetProperty("locations").EnumerateArray()
            .ToDictionary(l => l.GetProperty("name").GetString()!, l => l);
        Assert.Equal(_server.Options.DataDirectory, places["Mail, keys and logs"].GetProperty("path").GetString());
        Assert.True(places["Mail, keys and logs"].GetProperty("usedBytes").GetInt64() > 0);
        Assert.True(places["Program files"].GetProperty("freeBytes").GetInt64() > 0);
        Assert.EndsWith("before-upgrade", places["Data before the last upgrade"].GetProperty("path").GetString());
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await _server.DisposeAsync();
    }

    private HttpClient Client(Uri address)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        _clients.Add(client);
        return client;
    }

    private async Task<JsonElement> PostAsync(string path, object? body = null, HttpClient? client = null)
    {
        var response = await (client ?? _admin).PostAsJsonAsync(path, body ?? new { });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private Task<JsonElement> GetAsync(string path, HttpClient? client = null) => (client ?? _admin).GetFromJsonAsync<JsonElement>(path);

    private int Count(string user, long folder) => _server.Store.Messages(_server.User(user).Id, folder).Count;

    // ---- automatic emptying ----

    [Fact]
    public void EmptiesOldDeletedItemsAndJunkWhereAsked()
    {
        var store = _server.Store;
        var alice = _server.User("alice").Id;
        var cleanup = _server.App.Services.GetRequiredService<CleanupService>();
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var trash = _server.Folder("alice", FolderType.Deleted);
        var junk = _server.App.Services.GetRequiredService<Delivery>().JunkFolder(alice);
        var moved = store.AddMessage(alice, inbox, TestServer.Message("Old mail, deleted today"), received: DateTime.UtcNow.AddYears(-1));
        store.MoveMessage(alice, moved, trash);
        store.AddMessage(alice, junk, TestServer.Message("Spam"));

        // Nothing is emptied unless someone asks for it.
        cleanup.Run(DateTime.UtcNow.AddDays(400));
        Assert.Equal((1, 1), (Count("alice", trash), Count("alice", junk)));

        // The days count from when it arrived in the folder, not from when the message was received.
        _server.Options.Filtering.EmptyDeletedDays = 30;
        cleanup.Run(DateTime.UtcNow.AddDays(29));
        Assert.Equal(1, Count("alice", trash));
        cleanup.Run(DateTime.UtcNow.AddDays(31));
        Assert.Equal((0, 1), (Count("alice", trash), Count("alice", junk)));
        Assert.Contains(store.Deleted(alice), d => d.Title == "Old mail, deleted today");

        // A mailbox's own choice wins over the server's.
        store.SetCleanupDays(alice, 0, 7);
        store.MoveMessage(alice, store.AddMessage(alice, inbox, TestServer.Message("Kept")), trash);
        cleanup.Run(DateTime.UtcNow.AddDays(100));
        Assert.Equal((1, 0), (Count("alice", trash), Count("alice", junk)));
    }

    // ---- rooms ----

    private User Room()
    {
        var room = _server.Store.CreateUser("room@example.test", "Board room", Passwords.Hash(TestServer.Password));
        _server.Store.SetResource(room.Id, "room");
        return _server.Store.GetUser(room.Id)!;
    }

    private void Invite(string organizer, string uid, int hour, int day = 7, bool cancel = false, bool signedIn = true)
    {
        var start = DateTime.UtcNow.Date.AddDays(day).AddHours(hour);
        var invite = new Invite
        {
            Method = cancel ? "CANCEL" : "REQUEST", Uid = uid, Subject = "Planning " + uid, Start = start, End = start.AddHours(1),
            Organizer = organizer, OrganizerName = organizer, Attendees = [new Attendee("room@example.test", "Board room", "NEEDS-ACTION", true)]
        };
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(organizer));
        message.To.Add(MailboxAddress.Parse("room@example.test"));
        message.Subject = invite.Subject;
        var part = new TextPart("calendar");
        part.SetText(Encoding.UTF8, ICalendar.Write(invite));
        message.Body = part;
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        _server.App.Services.GetRequiredService<Delivery>().Route(organizer, ["room@example.test"], ms.ToArray(),
            signedIn ? _server.Store.FindUser(organizer) : null);
    }

    private List<string> Booked(User room) => _server.Store.Items(room.Id, _server.Store.FolderOfType(room.Id, FolderType.Calendar).Id)
        .Select(i => PimData.Parse(i.Data).First(f => f.Name == "Calendar:Subject").Value!).Order().ToList();

    private List<string> Answers(string user) =>
        _server.Store.Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox)).Select(m => m.Subject).Order().ToList();

    [Fact]
    public void ARoomBooksItselfWhenItIsFree()
    {
        var room = Room();
        Invite("alice@example.test", "one", 10);
        Assert.Equal(["Planning one"], Booked(room));
        Assert.Equal(["Accepted: Planning one"], Answers("alice"));

        // The same hour is taken; the next one is free.
        Invite("bob@example.test", "two", 10);
        Invite("bob@example.test", "three", 11);
        Assert.Equal(["Planning one", "Planning three"], Booked(room));
        Assert.Equal(["Accepted: Planning three", "Declined: Planning two"], Answers("bob"));

        // Someone else cannot move or cancel a booking, even knowing its identifier.
        Invite("bob@example.test", "one", 15);
        Invite("bob@example.test", "one", 10, cancel: true);
        Assert.Equal(["Planning one", "Planning three"], Booked(room));

        // Its organizer can.
        Invite("alice@example.test", "one", 10, cancel: true);
        Assert.Equal(["Planning three"], Booked(room));
    }

    [Fact]
    public void MailThatIsNotSignedInBooksNothing()
    {
        var room = Room();
        Invite("alice@example.test", "forged", 10, signedIn: false);
        Invite("eve@outside.test", "outside", 12, signedIn: false);
        Assert.Empty(Booked(room));
        Assert.Empty(Answers("alice"));
    }

    // ---- rules ----

    [Fact]
    public void RulesLookAtTheTextTakeSeveralConditionsAndCopy()
    {
        var store = _server.Store;
        var alice = _server.User("alice").Id;
        var filed = store.CreateFolder(alice, 0, "Filed");
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        void Arrive(string subject, string body) =>
            delivery.Route("carol@remote.test", ["alice@example.test"], TestServer.Message(subject, body));

        MailRules.Save(store, alice, [new MailRule("both", "subject", "report", CopyTo: filed, MarkRead: true,
            More: [new RuleTest("body", "quarterly")])]);
        Arrive("Weekly report", "nothing special");
        Arrive("Report", "the Quarterly figures");
        Assert.Equal((2, 1), (Count("alice", inbox), Count("alice", filed)));

        MailRules.Save(store, alice, [new MailRule("either", "subject", "invoice", MoveTo: filed, AnyOf: true,
            More: [new RuleTest("body", "payment due")])]);
        Arrive("Hello", "Payment due on Friday");
        Arrive("Invoice 7", "attached");
        Arrive("Lunch?", "one o'clock");
        Assert.Equal((3, 3), (Count("alice", inbox), Count("alice", filed)));

        Assert.Throws<ArgumentException>(() => MailRules.Save(store, alice,
            [new MailRule("bad", "subject", "x", More: [new RuleTest("size", "1")])]));
        Assert.Throws<ArgumentException>(() => MailRules.Save(store, alice, [new MailRule("bad", "subject", "x", CopyTo: 999999)]));
    }

    [Fact]
    public async Task ThoseWhoMayChangeASharedCalendarMayAlsoMakeRenameAndDeleteCalendars()
    {
        var store = _server.Store;
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        store.SaveShare(bob, alice, null, Access.None, Access.Write, Access.Read, false);
        var browser = await WebmailAsync();
        var path = $"/mail/api/users/{bob}/folders";

        await PostAsync(path, new { name = "Team", kind = "calendar" }, browser);
        var made = store.Folders(bob).Single(f => f.Name == "Team").Id;
        await PostAsync($"{path}/{made}", new { name = "Crew" }, browser);
        Assert.Equal("Crew", store.GetFolder(bob, made)!.Name);
        Assert.Equal(HttpStatusCode.OK, (await browser.DeleteAsync($"{path}/{made}")).StatusCode);
        Assert.Null(store.GetFolder(bob, made));

        // Read access to contacts allows none of it, and task lists are never shared.
        foreach (var kind in new[] { "contacts", "tasks" })
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync(path, new { name = "No", kind })).StatusCode);
        var contacts = _server.Folder("bob", FolderType.Contacts);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.DeleteAsync($"{path}/{contacts}")).StatusCode);
    }

    // ---- files sent as links ----

    private async Task<HttpClient> WebmailAsync()
    {
        var browser = Client(_server.Https);
        var login = new { email = "alice@example.test", password = TestServer.Password };
        var setup = (await PostAsync("/mail/api/login", login, browser)).GetProperty("setup");
        var secret = setup.GetProperty("secret").GetString()!;
        await PostAsync("/mail/api/setup", new { token = setup.GetProperty("token").GetString(), code = Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow)) }, browser);
        return browser;
    }

    private static ByteArrayContent Bytes(int length)
    {
        var content = new ByteArrayContent(Enumerable.Range(0, length).Select(i => (byte)i).ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    [Fact]
    public async Task SharesALargeFileByAnUnguessableLinkThatCanBeRemoved()
    {
        var browser = await WebmailAsync();
        var id = _server.User("alice").Id;
        var response = await browser.PostAsync($"/mail/api/users/{id}/files?name=..%2F..%2Fplans.pdf", Bytes(100_000));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var shared = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("plans.pdf", shared.GetProperty("name").GetString());
        var path = new Uri(shared.GetProperty("url").GetString()!).AbsolutePath;

        // Whoever has the link gets the file, as a download, without signing in.
        var stranger = Client(_server.Https);
        var download = await stranger.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(100_000, (await download.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync("/files/" + new string('A', 43) + "/plans.pdf")).StatusCode);

        // Only the owner may upload, list or remove.
        var bob = _server.User("bob").Id;
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync($"/mail/api/users/{bob}/files?name=x", Bytes(10))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.PostAsync($"/mail/api/users/{id}/files?name=x", Bytes(10))).StatusCode);

        var list = (await GetAsync($"/mail/api/users/{id}/files", browser)).GetProperty("files");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal(1, list[0].GetProperty("downloads").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await browser.DeleteAsync($"/mail/api/users/{id}/files/{list[0].GetProperty("id").GetInt64()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(path)).StatusCode);

        _server.Options.Links.MaxMb = 1;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await browser.PostAsync($"/mail/api/users/{id}/files?name=big", Bytes(2 * 1024 * 1024))).StatusCode);
    }

    // ---- setting up a phone ----

    [Fact]
    public async Task GivesASetupSheetAndAnIPhoneProfile()
    {
        var sheet = await GetAsync($"/api/users/{_server.User("alice").Id}/setup");
        Assert.StartsWith("data:image/png;base64,", sheet.GetProperty("qr").GetString());
        Assert.Contains("/setup?email=alice%40example.test", sheet.GetProperty("url").GetString());

        var phone = Client(_server.Https);
        var page = await phone.GetStringAsync("/setup?email=alice@example.test");
        Assert.Contains("iphone.mobileconfig?email=alice%40example.test", page);
        // Nothing a visitor types is put on the page unless it is a plain address of this server.
        Assert.DoesNotContain("<script>", await phone.GetStringAsync("/setup?email=%3Cscript%3E@example.test"));

        var profile = await phone.GetAsync("/setup/iphone.mobileconfig?email=alice@example.test");
        Assert.Equal("application/x-apple-aspen-config", profile.Content.Headers.ContentType!.MediaType);
        // Signed or not, the settings can be read in it.
        var text = Encoding.UTF8.GetString(await profile.Content.ReadAsByteArrayAsync());
        Assert.Contains("com.apple.eas.account", text);
        Assert.Contains("<string>alice@example.test</string>", text);
        Assert.DoesNotContain("Password", text);
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.GetAsync("/setup/iphone.mobileconfig?email=a@elsewhere.test")).StatusCode);
    }

    // What an iPhone does that the other tests' phone does not: a packed query string and "\address" to sign in.
    [Fact]
    public async Task AnIPhoneStyleRequestIsUnderstood()
    {
        using var client = Client(_server.Https);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"\\alice@example.test:{TestServer.Password}")));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Apple-iPhone15C2/2201.100");
        var options = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/Microsoft-Server-ActiveSync"));
        Assert.Contains("14.1", options.Headers.GetValues("MS-ASProtocolVersions").Single());

        // Version 14.1, FolderSync, English, device id, no policy key, "iPhone".
        byte[] query = [141, 9, 0x09, 0x04, 4, 1, 2, 3, 4, 0, 6, .. "iPhone"u8];
        var request = new HttpRequestMessage(HttpMethod.Post, "/Microsoft-Server-ActiveSync?" + Convert.ToBase64String(query))
        {
            Content = Phone.Wbxml(Phone.N("FolderHierarchy:FolderSync", Phone.N("FolderHierarchy:SyncKey", "0")))
        };
        request.Headers.Add("MS-ASProtocolVersion", "14.1");
        var response = await client.SendAsync(request);
        // 449 asks the phone to fetch the security policy first, which shows everything before that was accepted.
        Assert.Equal(449, (int)response.StatusCode);
        Assert.Contains(_server.Store.Devices(_server.User("alice").Id), d => d.DeviceType == "iPhone");
    }

    // ---- the Outlook trace ----

    [Fact]
    public async Task RecordsOutlookTrafficWithoutThePassword()
    {
        var id = _server.User("alice").Id;
        await PostAsync($"/api/users/{id}/outlooktrace/start");
        var outlook = Client(_server.Https);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"alice@example.test:{TestServer.Password}"));
        const string body = "<Autodiscover xmlns=\"http://schemas.microsoft.com/exchange/autodiscover/mobilesync/requestschema/2006\"><Request>" +
            "<EMailAddress>alice@example.test</EMailAddress></Request></Autodiscover>";
        async Task AskAsync(bool signIn)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/autodiscover/autodiscover.xml")
            {
                Content = new StringContent(body, Encoding.UTF8, "text/xml")
            };
            if (signIn) request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Add("Cookie", "secret=hunter2");
            var response = await outlook.SendAsync(request);
            var answer = await response.Content.ReadAsStringAsync();
            Assert.Equal(signIn ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, response.StatusCode);
            if (signIn) Assert.Contains("MobileSync", answer);
        }
        await AskAsync(false);
        await AskAsync(true);

        var state = (await GetAsync($"/api/users/{id}/outlooktrace")).GetProperty("state");
        Assert.True(state.GetProperty("recording").GetBoolean());
        Assert.Equal(2, state.GetProperty("requests").GetInt32());
        var trace = await _admin.GetStringAsync($"/api/users/{id}/outlooktrace/download");
        Assert.Contains("<EMailAddress>alice@example.test</EMailAddress>", trace);
        Assert.Contains("Authorization: Basic (hidden)", trace);
        Assert.Contains("----- 401", trace);
        Assert.Contains("----- 200", trace);
        Assert.DoesNotContain(basic, trace);
        Assert.DoesNotContain(TestServer.Password, trace);
        Assert.DoesNotContain("hunter2", trace);

        await PostAsync($"/api/users/{id}/outlooktrace/stop");
        await AskAsync(true);
        Assert.Equal(2, (await GetAsync($"/api/users/{id}/outlooktrace")).GetProperty("state").GetProperty("requests").GetInt32());
        // Not offered on the public address.
        Assert.Equal(HttpStatusCode.NotFound, (await outlook.GetAsync($"/api/users/{id}/outlooktrace/download")).StatusCode);
    }

    // ---- health ----

    [Fact]
    public async Task HealthCoversMailRecordsStorageAndScanners()
    {
        var checks = (await GetAsync("/api/connection-test")).EnumerateArray()
            .Select(c => (Area: c.GetProperty("area").GetString()!, Name: c.GetProperty("name").GetString()!,
                Status: c.GetProperty("status").GetString()!)).ToList();
        foreach (var name in new[] { "SPF for example.test", "DMARC for example.test", "DKIM for example.test" })
            Assert.Contains(checks, c => c.Area == "Mail records" && c.Name == name);
        Assert.Contains(checks, c => c is { Area: "Storage and backups", Name: "Disk space" });
        Assert.Contains(checks, c => c is { Area: "Storage and backups", Name: "Last backup", Status: "warn" });
        Assert.Contains(checks, c => c is { Area: "Scanners", Name: "ClamAV", Status: "off" });
        Assert.Contains(checks, c => c is { Area: "Scanners", Name: "Spam Scanner", Status: "off" });
    }
}
