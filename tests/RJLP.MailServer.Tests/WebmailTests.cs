using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Storage;
using MimeKit;

namespace MailServerTests;

/// <summary>Webmail: two-factor enrolment with limited chances, and access to one's own mailbox only.</summary>
public sealed class WebmailTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private readonly List<HttpClient> _clients = [];

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await _server.DisposeAsync();
    }

    private HttpClient Browser()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = _server.Https };
        _clients.Add(client);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient browser, HttpMethod method, string path,
        object? body = null, bool header = true)
    {
        var request = new HttpRequestMessage(method, "/mail/api" + path) { Content = body is null ? null : JsonContent.Create(body) };
        if (header) request.Headers.Add("X-Admin-Request", "1");
        var response = await browser.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') || text.StartsWith('[') ? JsonDocument.Parse(text).RootElement : default);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> LoginAsync(HttpClient browser, string user = "alice", string? code = null) =>
        SendAsync(browser, HttpMethod.Post, "/login", new { email = $"{user}@example.test", password = TestServer.Password, code });

    private static string Code(string secret, int ahead = 0) => Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow) + ahead);

    private async Task<(HttpClient Browser, string Secret, List<string> Recovery)> EnrolAsync(string user = "alice")
    {
        var browser = Browser();
        var setup = (await LoginAsync(browser, user)).Body.GetProperty("setup");
        var secret = setup.GetProperty("secret").GetString()!;
        var done = await SendAsync(browser, HttpMethod.Post, "/setup", new { token = setup.GetProperty("token").GetString(), code = Code(secret) });
        Assert.Equal(HttpStatusCode.OK, done.Status);
        return (browser, secret, done.Body.GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList());
    }

    [Fact]
    public async Task ServesPagesButNeverTheAdministrationScript()
    {
        var browser = Browser();
        var page = await browser.GetAsync("/mail");
        Assert.Contains("/mail/webmail.js", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        foreach (var file in new[] { "webmail.js", "ui.js", "mailbox.js", "pim.js", "app.css" })
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/mail/" + file)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/mail/app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task PasswordAloneNeverOpensTheMailbox()
    {
        var browser = Browser();
        var first = await LoginAsync(browser);
        Assert.True(first.Body.TryGetProperty("setup", out _));
        var id = _server.User("alice").Id;
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(browser, HttpMethod.Get, $"/users/{id}/mail/folders")).Status);

        var (_, secret, recovery) = await EnrolAsync();
        var again = Browser();
        var asked = await LoginAsync(again);
        Assert.Equal(HttpStatusCode.Unauthorized, asked.Status);
        Assert.True(asked.Body.GetProperty("totpRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(again, code: Code(secret, 1))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(again, HttpMethod.Get, $"/users/{id}/mail/folders")).Status);

        // Neither an authenticator code nor a recovery code works twice.
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(Browser(), code: Code(secret, 1))).Status);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Browser(), code: recovery[0])).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(Browser(), code: recovery[0])).Status);
    }

    [Fact]
    public async Task FiveSetupChancesThenAnAdministratorReset()
    {
        var alice = _server.User("alice").Id;
        for (var i = 0; i < 5; i++)
        {
            var setup = (await LoginAsync(Browser())).Body.GetProperty("setup");
            Assert.Equal(4 - i, setup.GetProperty("remaining").GetInt32());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(Browser())).Status);
        _server.Store.ResetWebmailTotp(alice);
        await EnrolAsync();
    }

    [Fact]
    public async Task SetupCanBeSkippedUntilTheChancesRunOut()
    {
        for (var i = 0; i < 5; i++)
        {
            var browser = Browser();
            var token = (await LoginAsync(browser)).Body.GetProperty("setup").GetProperty("token").GetString();
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Post, "/setup/skip", new { token })).Status);
            var session = (await SendAsync(browser, HttpMethod.Get, "/session")).Body;
            Assert.Equal("alice@example.test", session.GetProperty("user").GetProperty("email").GetString());
            // The same offer cannot be used again.
            Assert.Equal(HttpStatusCode.Gone, (await SendAsync(Browser(), HttpMethod.Post, "/setup/skip", new { token })).Status);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(Browser())).Status);
    }

    [Fact]
    public async Task WrongCodesLockTheMailboxEvenThoughThePasswordIsRight()
    {
        var (_, secret, _) = await EnrolAsync();
        var limit = _server.Options.Security.MaxAuthFailures;
        for (var i = 0; i < limit; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(Browser(), code: "not-a-code")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(Browser(), code: Code(secret, 1))).Status);
    }

    [Fact]
    public async Task OnlyTheOwnersMailboxCanBeReached()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        var bobContacts = _server.Folder("bob", FolderType.Contacts);
        foreach (var path in new[] { $"/users/{bob}/mail/folders", $"/users/{bob}/folders", $"/users/{bob}/oof", $"/users/{bob}/certificate" })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(browser, HttpMethod.Get, path)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, HttpMethod.Get, $"/folders/{bobContacts}/items")).Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(browser, HttpMethod.Post, $"/folders/{bobContacts}/items", new { firstName = "x" })).Status);
        // Administration routes do not exist here.
        foreach (var path in new[] { "/users", $"/users/{alice}/shares", "/groups", "/settings" })
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, HttpMethod.Get, path)).Status);
        // Changes need the header that other sites cannot add.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(browser, HttpMethod.Put, $"/users/{alice}/oof", new { state = 1 }, header: false)).Status);

        // A password change ends the session.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Get, $"/users/{alice}/folders")).Status);
        _server.Store.SetPassword(alice, Passwords.Hash("a different password"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(browser, HttpMethod.Get, $"/users/{alice}/folders")).Status);
    }

    [Fact]
    public async Task WritesTasksAndNotesAndSendsAttachments()
    {
        var (browser, _, _) = await EnrolAsync();
        var alice = _server.User("alice").Id;
        async Task<JsonElement> ItemsAsync(int type, object item)
        {
            var folder = _server.Folder("alice", type);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Post, $"/folders/{folder}/items", item)).Status);
            return (await SendAsync(browser, HttpMethod.Get, $"/folders/{folder}/items")).Body[0].GetProperty("data");
        }
        var task = await ItemsAsync(FolderType.Tasks, new { subject = "Pay rent", dueDate = "2027-01-05", importance = 2, complete = false });
        Assert.Equal("2027-01-05", task.GetProperty("dueDate").GetString());
        var note = await ItemsAsync(FolderType.Notes, new { subject = "Door code", text = "1234" });
        Assert.Equal("1234", note.GetProperty("text").GetString());

        var sent = await SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/send", new
        {
            to = "bob@example.test", subject = "Files", text = "Here",
            attachments = new[] { new { name = "../a.txt", data = Convert.ToBase64String(Encoding.ASCII.GetBytes("contents")) } }
        });
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        var bob = _server.User("bob").Id;
        var received = _server.Store.Messages(bob, _server.Folder("bob", FolderType.Inbox)).Single();
        using var mime = MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(bob, received.Id)!));
        Assert.Equal("a.txt", ((MimePart)mime.Attachments.Single()).FileName);
    }

    [Fact]
    public async Task SharedMailboxesAllowOnlyWhatWasGranted()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        _server.Deliver("bob", TestServer.Message("For the team", to: "bob@example.test"));
        var inbox = _server.Folder("bob", FolderType.Inbox);
        var drafts = _server.Folder("bob", FolderType.Drafts);
        var message = _server.Store.Messages(bob, inbox).Single().Id;
        var draft = _server.Store.AddMessage(bob, drafts, TestServer.Message("Private draft"));
        Task<(HttpStatusCode Status, JsonElement Body)> Get(string path) => SendAsync(browser, HttpMethod.Get, path);
        Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body) => SendAsync(browser, HttpMethod.Post, path, body);

        _server.Store.SaveShare(bob, alice, null, Access.Read, Access.None, Access.None, false);
        var folders = (await Get($"/users/{bob}/mail/folders")).Body.EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Contains("Inbox", folders);
        Assert.DoesNotContain("Drafts", folders);
        Assert.Equal(HttpStatusCode.OK, (await Get($"/users/{bob}/mail/messages/{message}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/users/{bob}/mail/messages/{draft}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/users/{bob}/mail/folders/{drafts}/messages")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post($"/users/{bob}/mail/messages/{message}", new { action = "delete" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post($"/users/{bob}/mail/send", new { to = "x@remote.test", text = "hi" })).Status);
        foreach (var path in new[] { "oof", "rules", "apppasswords", "deleted", "certificate" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Get($"/users/{bob}/{path}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/folders/{_server.Folder("bob", FolderType.Contacts)}/items")).Status);

        _server.Store.SaveShare(bob, alice, null, Access.Write, Access.None, Access.Read, true);
        var contacts = _server.Folder("bob", FolderType.Contacts);
        Assert.Equal(HttpStatusCode.OK, (await Get($"/folders/{contacts}/items")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post($"/folders/{contacts}/items", new { firstName = "x" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post($"/users/{bob}/mail/messages/{message}", new { action = "flag" })).Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Post($"/users/{bob}/mail/send", new { to = "x@remote.test", text = "hi", forward = draft })).Status);
        Assert.Equal(HttpStatusCode.OK,
            (await Post($"/users/{bob}/mail/send", new { to = "x@remote.test", text = "hi", html = "<b>hi</b>" })).Status);
        var sent = _server.Store.Messages(bob, _server.Folder("bob", FolderType.Sent)).Single();
        using var mime = MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(bob, sent.Id)!));
        Assert.Equal("bob@example.test", mime.From.Mailboxes.Single().Address);
        Assert.Contains("<b>hi</b>", mime.HtmlBody);
    }

    [Fact]
    public async Task FoldersOfASharedMailboxNeedTheRightToChangeIt()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        var inbox = _server.Folder("bob", FolderType.Inbox);
        var drafts = _server.Folder("bob", FolderType.Drafts);
        var path = $"/users/{bob}/mail/folders";
        Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string to, object? body = null) =>
            SendAsync(browser, method, to, body);

        _server.Store.SaveShare(bob, alice, null, Access.Read, Access.None, Access.None, false);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, path, new { name = "Team" })).Status);

        _server.Store.SaveShare(bob, alice, null, Access.Write, Access.None, Access.None, false);
        var made = await Send(HttpMethod.Post, path, new { name = "Team", parentId = 0 });
        Assert.Equal(HttpStatusCode.OK, made.Status);
        var team = made.Body.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{path}/{team}", new { name = "Crew", parentId = inbox })).Status);
        // What the owner keeps to themselves cannot be used as a place, or touched.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, path, new { name = "Hidden", parentId = drafts })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{path}/{team}", new { parentId = drafts })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Delete, $"{path}/{drafts}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"{path}/{team}")).Status);
        Assert.Equal(_server.Folder("bob", FolderType.Deleted), _server.Store.GetFolder(bob, team)!.ParentId);
    }

    [Fact]
    public async Task OwnerChangesThePasswordAndStaysSignedIn()
    {
        var (browser, _, _) = await EnrolAsync();
        var alice = _server.User("alice").Id;
        var wrong = await SendAsync(browser, HttpMethod.Post, "/password", new { current = "nope nope", password = "another long one" });
        Assert.Equal(HttpStatusCode.Forbidden, wrong.Status);
        var right = await SendAsync(browser, HttpMethod.Post, "/password", new { current = TestServer.Password, password = "another long one" });
        Assert.Equal(HttpStatusCode.OK, right.Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Get, $"/users/{alice}/folders")).Status);
        Assert.True(Passwords.Verify("another long one", _server.User("alice").PasswordHash));
    }

    [Fact]
    public async Task TellsMailProgramsTheSettings()
    {
        await using var server = await TestServer.StartAsync();
        // Only the settings handed out are under test; really listening on these ports needs privileges on Linux.
        (server.Options.Imap.TlsPort, server.Options.Smtp.SubmissionPort) = (993, 587);
        var xml = ClientSetup.Thunderbird(server.Options)!;
        Assert.Contains("<port>993</port>", xml);
        Assert.Contains("%EMAILADDRESS%", xml);
        Assert.Contains("IMAP", ClientSetup.Outlook(server.Options, server.User("alice"))!.ToString());
        var served = await Browser().GetAsync("/.well-known/autoconfig/mail/config-v1.1.xml");
        Assert.NotEqual(HttpStatusCode.InternalServerError, served.StatusCode);
    }

    [Fact]
    public async Task SearchFindsOnlyWhatMayBeSeen()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        _server.Deliver("alice", TestServer.Message("Zebra for Alice"));
        _server.Deliver("bob", TestServer.Message("Zebra for Bob", to: "bob@example.test"));
        _server.Store.AddMessage(bob, _server.Folder("bob", FolderType.Drafts), TestServer.Message("Zebra draft"));
        _server.Store.AddItem(bob, _server.Folder("bob", FolderType.Contacts),
            PimData.Serialize(PimForms.WriteContact(new ContactForm("Zed", "Zebra", null, null, null, null, null, null, null, null, null,
                null, null, null, null, null), [])));
        _server.Store.AddItem(bob, _server.Folder("bob", FolderType.Tasks),
            PimData.Serialize(PimForms.WriteTask(new TaskForm("Feed the zebra", null, 1, false, null), [])));
        async Task<List<string?>> Titles() => (await SendAsync(browser, HttpMethod.Get, "/search?q=zebra")).Body.EnumerateArray()
            .Select(h => h.GetProperty("title").GetString()).ToList();

        Assert.Equal(["Zebra for Alice"], await Titles());
        _server.Store.SaveShare(bob, alice, null, Access.Read, Access.None, Access.None, false);
        Assert.Equal(["Zebra for Alice", "Zebra for Bob"], (await Titles()).Order());
        _server.Store.SaveShare(bob, alice, null, Access.None, Access.None, Access.Read, false);
        Assert.Equal(["Zebra for Alice", "Zed Zebra"], (await Titles()).Order());
        // The administration search is not reachable from webmail, for one's own mailbox or anyone else's.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, HttpMethod.Get, $"/users/{bob}/search?q=zebra")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Browser(), HttpMethod.Get, "/search?q=zebra")).Status);
    }

    private MimeMessage Raw(long user, long id) => MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(user, id)!));

    private static async Task WaitForAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(100);
        Assert.True(done());
    }

    [Fact]
    public async Task HoldsSentMailUntilItsTimeAndLetsItBeTakenBack()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        var inbox = _server.Folder("bob", FolderType.Inbox);
        var outbox = _server.Folder("alice", FolderType.Outbox);
        var drafts = _server.Folder("alice", FolderType.Drafts);
        Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body) => SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/{path}", body);

        var held = await Post("send", new { to = "bob@example.test", subject = "Wait", text = "x", delay = 500 });
        Assert.Equal(HttpStatusCode.OK, held.Status);
        var pending = held.Body.GetProperty("pending");
        // The time to take it back is limited however long was asked for.
        Assert.InRange(pending.GetProperty("sendAt").GetDateTime() - DateTime.UtcNow, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));
        Assert.Empty(_server.Store.Messages(bob, inbox));
        Assert.Single(_server.Store.Messages(alice, outbox));
        var id = pending.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await Post($"scheduled/{id}/cancel", new { })).Status);
        Assert.Empty(_server.Store.Messages(alice, outbox));
        Assert.Single(_server.Store.Messages(alice, drafts));
        Assert.Equal(HttpStatusCode.Conflict, (await Post($"scheduled/{id}/now", new { })).Status);

        var later = await Post("send", new { to = "bob@example.test", bcc = "alice@example.test", subject = "Later", text = "x", sendAt = DateTime.UtcNow.AddHours(1) });
        var waiting = (await SendAsync(browser, HttpMethod.Get, $"/users/{alice}/mail/scheduled")).Body;
        Assert.Equal("Later", Assert.Single(waiting.EnumerateArray()).GetProperty("subject").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Post($"scheduled/{later.Body.GetProperty("pending").GetProperty("id").GetInt64()}/now", new { })).Status);
        var received = Assert.Single(_server.Store.Messages(bob, inbox));
        using (var mime = Raw(bob, received.Id)) Assert.Empty(mime.Bcc);
        Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Sent)));
        Assert.Empty(_server.Store.Messages(alice, outbox));

        // Left alone, it goes by itself; deleted from the Outbox, it does not.
        await Post("send", new { to = "bob@example.test", subject = "Removed", text = "x", delay = 1 });
        var removed = Assert.Single(_server.Store.Messages(alice, outbox)).Id;
        await Post($"messages/{removed}", new { action = "delete" });
        await Post("send", new { to = "bob@example.test", subject = "Soon", text = "x", delay = 1 });
        await WaitForAsync(() => _server.Store.Messages(bob, inbox).Count == 2);
        Assert.DoesNotContain(_server.Store.Messages(bob, inbox), m => m.Subject == "Removed");

        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post("send", new { to = "bob@example.test", text = "x", sendAt = DateTime.UtcNow.AddYears(2) })).Status);
    }

    [Fact]
    public async Task HeldMailSentAsASharedMailboxNeedsThePermissionToTheEnd()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        _server.Store.SaveShare(bob, alice, null, Access.Read, Access.None, Access.None, true);
        // What the owner is waiting to send is not for those sharing the mailbox.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(browser, HttpMethod.Get, $"/users/{bob}/mail/scheduled")).Status);

        var draft = (await SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/draft",
            new { subject = "For the team", attachments = new[] { new { name = "a.txt", data = "YQ==" } } })).Body.GetProperty("id").GetInt64();
        var held = await SendAsync(browser, HttpMethod.Post, $"/users/{bob}/mail/send",
            new { to = "alice@example.test", subject = "For the team", text = "x", draft, delay = 60 });
        Assert.Equal(HttpStatusCode.OK, held.Status);
        // The writer's draft went with it, file and all, and it waits in the writer's Outbox.
        Assert.Empty(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Drafts)));
        var waiting = Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Outbox)));
        using (var mime = Raw(alice, waiting.Id)) Assert.Single(mime.Attachments);

        _server.Store.SaveShare(bob, alice, null, Access.Read, Access.None, Access.None, false);
        await SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/scheduled/{held.Body.GetProperty("pending").GetProperty("id").GetInt64()}/now", new { });
        // Nothing was delivered; the writer is told why it is back.
        Assert.Equal("A message was not sent", Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox))).Subject);
        Assert.Empty(_server.Store.Messages(bob, _server.Folder("bob", FolderType.Sent)));
        Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Drafts)));
    }

    [Fact]
    public async Task PreviewsOnlyPicturesAndPdfsAndForwardsQuotedPicturesOnce()
    {
        var (browser, _, _) = await EnrolAsync();
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        const string picture = "iVBORw0KGgo=";
        static object File(string name, string text) => new { name, data = Convert.ToBase64String(Encoding.ASCII.GetBytes(text)) };
        await SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/send", new
        {
            to = "alice@example.test", subject = "Files", text = "x", html = $"<img src=\"data:image/png;base64,{picture}\">",
            attachments = new[] { File("a.pdf", "%PDF-1.4 test"), File("b.pdf", "<script>alert(1)</script>") }
        });
        var id = Assert.Single(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox))).Id;
        var list = (await SendAsync(browser, HttpMethod.Get, $"/users/{alice}/mail/messages/{id}")).Body.GetProperty("attachments")
            .EnumerateArray().ToList();
        var responses = new Dictionary<string, HttpResponseMessage>();
        foreach (var attachment in list)
            responses[attachment.GetProperty("name").GetString()!] = await browser.GetAsync(
                $"/mail/api/users/{alice}/mail/messages/{id}/attachments/{attachment.GetProperty("index").GetInt32()}/preview");
        Assert.Equal("application/pdf", responses["a.pdf"].Content.Headers.ContentType!.MediaType);
        Assert.Contains("default-src 'none'", string.Join(";", responses["a.pdf"].Headers.GetValues("Content-Security-Policy")));
        // The name claims a PDF; the content is not one.
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, responses["b.pdf"].StatusCode);
        Assert.Equal("image/png", responses.Single(r => r.Key.EndsWith(".png", StringComparison.Ordinal)).Value.Content.Headers.ContentType!.MediaType);

        await SendAsync(browser, HttpMethod.Post, $"/users/{alice}/mail/send", new
        {
            to = "bob@example.test", subject = "Fwd: Files", text = "x", forward = id, html = $"<img src=\"data:image/png;base64,{picture}\">"
        });
        var received = Assert.Single(_server.Store.Messages(bob, _server.Folder("bob", FolderType.Inbox)));
        using var forwarded = Raw(bob, received.Id);
        Assert.Single(forwarded.BodyParts.OfType<MimePart>(), p => p.ContentType.MimeType == "image/png");
    }
}
