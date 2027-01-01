using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace MailServerTests;

/// <summary>Writing mail on the web: blind copies, pictures, signatures and suggestions; and Autodiscover's address.</summary>
public sealed class ComposeTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        var address = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        _admin.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        (await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = "administrator pass", token })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private MimeMessage Only(string user, int folder)
    {
        var id = _server.User(user).Id;
        var message = Assert.Single(_server.Store.Messages(id, _server.Folder(user, folder)));
        return MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(id, message.Id)!));
    }

    [Fact]
    public async Task SendsBlindCopiesAndPicturesInTheText()
    {
        var alice = _server.User("alice").Id;
        var sent = await _admin.PostAsJsonAsync($"/api/users/{alice}/mail/send", new
        {
            to = "", bcc = "bob@example.test", subject = "Quietly", text = "Hello", importance = "high",
            html = "<div>Hello <img src=\"data:image/png;base64,iVBORw0KGgo=\"></div>"
        });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        using var received = Only("bob", FolderType.Inbox);
        Assert.Empty(received.Bcc);
        Assert.Equal(MessageImportance.High, received.Importance);
        var picture = Assert.Single(received.BodyParts.OfType<MimePart>(), p => p.ContentType.MimeType == "image/png");
        Assert.Contains("cid:" + picture.ContentId, received.HtmlBody);
        Assert.DoesNotContain("data:image", received.HtmlBody);

        using var copy = Only("alice", FolderType.Sent);
        Assert.Equal("bob@example.test", copy.Bcc.Mailboxes.Single().Address);
        // Shown again, the picture is back in the page, as the sandboxed frame needs.
        var id = _server.Store.Messages(alice, _server.Folder("alice", FolderType.Sent)).Single().Id;
        var shown = await _admin.GetFromJsonAsync<JsonElement>($"/api/users/{alice}/mail/messages/{id}");
        Assert.Contains("data:image/png;base64,iVBORw0KGgo=", shown.GetProperty("html").GetString());
    }

    [Fact]
    public async Task KeepsSignaturesAndSuggestsOnlyTheOwnersContacts()
    {
        var alice = _server.User("alice").Id;
        var snippets = $"/api/users/{alice}/snippets";
        Assert.Empty((await _admin.GetFromJsonAsync<JsonElement>(snippets)).GetProperty("items").EnumerateArray());
        var added = await _admin.PostAsJsonAsync(snippets, new { kind = "signature", name = "Work", html = "<div>Alice</div>" });
        var signature = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        (await _admin.PostAsJsonAsync(snippets, new { id = signature, kind = "signature", name = "Work", html = "<div>Alice Jones</div>" }))
            .EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"/api/users/{alice}/signaturechoice", new { @new = signature, reply = 0 })).EnsureSuccessStatusCode();
        var stored = await _admin.GetFromJsonAsync<JsonElement>(snippets);
        Assert.Equal("<div>Alice Jones</div>", Assert.Single(stored.GetProperty("items").EnumerateArray()).GetProperty("html").GetString());
        Assert.Equal(signature, stored.GetProperty("choice").GetProperty("new").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PostAsJsonAsync(snippets, new { kind = "template", name = "Big", html = new string('x', 500_001) })).StatusCode);
        // Another mailbox's signature cannot be chosen, and removing one removes the choice of it.
        Assert.Equal(HttpStatusCode.NotFound,
            (await _admin.PutAsJsonAsync($"/api/users/{_server.User("bob").Id}/signaturechoice", new { @new = signature, reply = 0 })).StatusCode);
        (await _admin.DeleteAsync($"{snippets}/{signature}")).EnsureSuccessStatusCode();
        Assert.Equal(0, _server.Store.SignatureChoice(alice).New);

        foreach (var (owner, address) in new[] { ("alice", "zed.mine@remote.test"), ("bob", "zed.theirs@remote.test") })
            _server.Store.AddItem(_server.User(owner).Id, _server.Folder(owner, FolderType.Contacts), PimData.Serialize(
                [new WbxmlNode("Contacts:LastName", "Young, Zed"), new WbxmlNode("Contacts:Email1Address", address)]));
        var found = (await _admin.GetFromJsonAsync<JsonElement>($"/api/users/{alice}/addresses?q=zed")).EnumerateArray().Single();
        Assert.Equal("zed.mine@remote.test", found.GetProperty("address").GetString());
        // A comma in a name must not split the recipient in two.
        Assert.Equal("\"Young, Zed\" <zed.mine@remote.test>", found.GetProperty("value").GetString());
    }

    [Fact]
    public void KeepsTheSignatureOfAnOlderDatabase()
    {
        var folder = Directory.CreateTempSubdirectory("eas-old-").FullName;
        var file = Path.Combine(folder, "old.db");
        long user;
        using (var store = new MailStore(file)) user = store.CreateUser("old@example.test", "Old", "x").Id;
        // As earlier versions kept it: one signature for each mailbox, here not wanted on replies.
        using (var db = new SqliteDb(file))
        {
            db.Script("CREATE TABLE signatures(user_id INTEGER PRIMARY KEY, html TEXT NOT NULL, on_replies INTEGER NOT NULL)");
            db.Execute("INSERT INTO signatures VALUES(?,?,0)", user, "<div>Kept</div>");
        }
        for (var opened = 0; opened < 2; opened++)
        {
            using var store = new MailStore(file);
            var signature = Assert.Single(store.Snippets(user));
            Assert.Equal("<div>Kept</div>", signature.Html);
            Assert.Equal(new SignatureChoice(signature.Id, 0), store.SignatureChoice(user));
        }
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public async Task AutodiscoverAnswersAVisitAndAsksProgramsToSignIn()
    {
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        { BaseAddress = _server.Https };
        var visit = await client.GetAsync("/Autodiscover/Autodiscover.xml");
        Assert.Equal(HttpStatusCode.OK, visit.StatusCode);
        Assert.Contains("<ErrorCode>600</ErrorCode>", await visit.Content.ReadAsStringAsync());
        var post = await client.PostAsync("/autodiscover/autodiscover.xml", new StringContent("<x/>", Encoding.UTF8, "text/xml"));
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
    }
}
