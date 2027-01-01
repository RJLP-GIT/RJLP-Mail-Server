using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RJLP.MailServer.Storage;

namespace MailServerTests;

/// <summary>Sorting and filtering the message list, whole-folder actions and downloading every attachment.</summary>
public sealed class ListActionTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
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
    }

    private long Alice => _server.User("alice").Id;

    private string Folder(int type) => $"/api/users/{Alice}/mail/folders/{_server.Folder("alice", type)}";

    private async Task<List<string>> Listed(string query) =>
        (await _admin.GetFromJsonAsync<JsonElement>($"{Folder(FolderType.Inbox)}/messages{query}")).GetProperty("messages")
            .EnumerateArray().Select(m => m.GetProperty("subject").GetString()!).ToList();

    [Fact]
    public async Task SortsAndFilters()
    {
        _server.Deliver("alice", TestServer.Message("beta", from: "zoe@remote.test"));
        _server.Deliver("alice", TestServer.Message("Alpha", from: "amy@remote.test", attachment: [1, 2, 3]));
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var beta = _server.Store.Messages(Alice, inbox).Single(m => m.Subject == "beta").Id;
        _server.Store.SetRead(Alice, beta, true);

        Assert.Equal(["Alpha", "beta"], await Listed("?sort=subject"));
        Assert.Equal(["beta", "Alpha"], await Listed("?sort=subject&asc=false"));
        Assert.Equal(["Alpha", "beta"], await Listed("?sort=from"));
        Assert.Equal(["Alpha"], await Listed("?only=unread"));
        Assert.Equal(["Alpha"], await Listed("?only=files"));
        Assert.Empty(await Listed("?only=flagged"));
    }

    [Fact]
    public async Task MarksAllReadAndEmptiesOnlyUnwantedFolders()
    {
        _server.Deliver("alice", TestServer.Message("one"));
        _server.Deliver("alice", TestServer.Message("two"));
        var inbox = _server.Folder("alice", FolderType.Inbox);

        (await _admin.PostAsync(Folder(FolderType.Inbox) + "/read", null)).EnsureSuccessStatusCode();
        Assert.All(_server.Store.Messages(Alice, inbox), m => Assert.True(m.Read));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync(Folder(FolderType.Inbox) + "/empty", null)).StatusCode);
        Assert.Equal(2, _server.Store.Messages(Alice, inbox).Count);

        var trash = _server.Folder("alice", FolderType.Deleted);
        foreach (var message in _server.Store.Messages(Alice, inbox)) _server.Store.MoveMessage(Alice, message.Id, trash);
        (await _admin.PostAsync(Folder(FolderType.Deleted) + "/empty", null)).EnsureSuccessStatusCode();
        Assert.Empty(_server.Store.Messages(Alice, trash));
    }

    [Fact]
    public async Task AsksAboutAReadReceiptOnlyOnce()
    {
        var bob = _server.User("bob").Id;
        (await _admin.PostAsJsonAsync($"/api/users/{bob}/mail/send", new { to = "alice@example.test", subject = "Asking", text = "x", receipt = true }))
            .EnsureSuccessStatusCode();
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var id = _server.Store.Messages(Alice, inbox).Single().Id;
        var path = $"/api/users/{Alice}/mail/messages/{id}";
        async Task<string?> Asked() => (await _admin.GetFromJsonAsync<JsonElement>(path)).GetProperty("receipt").GetString();

        Assert.Equal("bob@example.test", await Asked());
        (await _admin.PostAsJsonAsync(path + "/receipt", new { send = true })).EnsureSuccessStatusCode();
        Assert.Null(await Asked());
        (await _admin.PostAsJsonAsync(path + "/receipt", new { send = true })).EnsureSuccessStatusCode();
        Assert.Equal("Read: Asking", Assert.Single(_server.Store.Messages(bob, _server.Folder("bob", FolderType.Inbox))).Subject);
    }

    [Fact]
    public async Task ShowsTheFormattedVersionWithItsStylingButWithoutScripts()
    {
        using var mime = new MimeKit.MimeMessage { Subject = "Styled" };
        mime.From.Add(MimeKit.MailboxAddress.Parse("news@remote.test"));
        mime.To.Add(MimeKit.MailboxAddress.Parse("alice@example.test"));
        mime.Body = new MimeKit.TextPart("html") { Text = "<style>h1{color:red}</style><h1 style=\"margin:0\">Hi</h1>" };
        var raw = new MemoryStream();
        mime.WriteTo(raw);
        var id = _server.Store.AddMessage(Alice, _server.Folder("alice", FolderType.Inbox), raw.ToArray());

        var response = await _admin.GetAsync($"/api/users/{Alice}/mail/messages/{id}/html");
        response.EnsureSuccessStatusCode();
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.StartsWith("sandbox ", policy);
        Assert.DoesNotContain("allow-scripts", policy);
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("style-src 'unsafe-inline'", policy);
        Assert.Contains("<h1 style=\"margin:0\">Hi</h1>", await response.Content.ReadAsStringAsync());
        // The list shows the words, not the markup.
        var listed = await _admin.GetFromJsonAsync<JsonElement>($"{Folder(FolderType.Inbox)}/messages");
        Assert.Equal("Hi", listed.GetProperty("messages")[0].GetProperty("preview").GetString());
    }

    [Fact]
    public async Task ManagesFoldersAndDeletesByWayOfDeletedItems()
    {
        var all = $"/api/users/{Alice}/mail/folders";
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var trash = _server.Folder("alice", FolderType.Deleted);
        async Task<long> Make(string name, long parent) => (await (await _admin.PostAsJsonAsync(all, new { name, parentId = parent }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        Folder Get(long id) => _server.Store.GetFolder(Alice, id)!;

        var work = await Make("Work", inbox);
        var sub = await Make("Sub", work);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(all, new { name = "work", parentId = inbox })).StatusCode);
        (await _admin.PostAsJsonAsync($"{all}/{work}", new { name = "Jobs" })).EnsureSuccessStatusCode();
        Assert.Equal(("Jobs", inbox), (Get(work).Name, Get(work).ParentId));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"{all}/{work}", new { parentId = sub })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.DeleteAsync($"{all}/{inbox}")).StatusCode);

        (await _admin.DeleteAsync($"{all}/{work}")).EnsureSuccessStatusCode();
        Assert.Equal(trash, Get(work).ParentId);
        (await _admin.DeleteAsync($"{all}/{work}")).EnsureSuccessStatusCode();
        Assert.Null(_server.Store.GetFolder(Alice, work));
        Assert.Null(_server.Store.GetFolder(Alice, sub));
    }

    [Fact]
    public async Task PutsEveryAttachmentInOneArchive()
    {
        _server.Deliver("alice", TestServer.Message("files", attachment: [1, 2, 3]));
        var id = _server.Store.Messages(Alice, _server.Folder("alice", FolderType.Inbox)).Single().Id;
        var bytes = await _admin.GetByteArrayAsync($"/api/users/{Alice}/mail/messages/{id}/attachments.zip");
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal("data.bin", Assert.Single(zip.Entries).Name);
    }
}
