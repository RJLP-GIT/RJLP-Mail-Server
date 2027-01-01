using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace MailServerTests;

/// <summary>Site and company details, contact details, and the signatures handed out to mailboxes.</summary>
public sealed class OrganizationTests : IAsyncLifetime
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

    private async Task<JsonElement> GetAsync(string path) => await _admin.GetFromJsonAsync<JsonElement>(path);

    private long Alice => _server.User("alice").Id;

    [Fact]
    public void LeavesOutLinesWithNothingToShow()
    {
        var values = SignatureFields.Values(new User(1, "a@example.test", "Alice <A>", ""),
            new Profile { JobTitle = "R&D", Phone = "" }, new Organization { Address = "1 High St\nTown" });
        Assert.Equal("<div><b>Alice &lt;A&gt;</b></div><div>R&amp;D</div><div></div><div>1 High St<br>Town</div>{Unknown}",
            SignatureFields.Render("<div><b>{FullName}</b></div><div>{jobtitle}</div><div>Phone: {Phone}</div><div>{CompanyAddress}</div>{Unknown}", values));
        Assert.Equal("Kept<br>", SignatureFields.Render("Mobile: {Mobile}<br>Kept<br>", values));
    }

    [Fact]
    public async Task HandsOutSignaturesByMailboxThenGroupThenEveryone()
    {
        async Task<long> Template(string name) => (await (await _admin.PostAsJsonAsync("/api/signature-templates",
            new { name, html = $"<div>{name}: {{FirstName}} at {{Company}}</div>" })).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt64();
        async Task Assign(string kind, long target, long? templateId, bool onReplies = true) =>
            (await _admin.PutAsJsonAsync("/api/signature-assignments", new { kind, target, templateId, onReplies })).EnsureSuccessStatusCode();
        async Task<JsonElement> Company() => (await GetAsync($"/api/users/{Alice}/snippets")).GetProperty("company");

        (await _admin.PutAsJsonAsync("/api/organization", new { siteName = "Acme Mail", company = "Acme" })).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"/api/users/{Alice}/profile", new { firstName = " Alice ", jobTitle = "Engineer" })).EnsureSuccessStatusCode();
        Assert.Equal("Alice", (await GetAsync($"/api/users/{Alice}/profile")).GetProperty("firstName").GetString());
        Assert.Equal(JsonValueKind.Null, (await Company()).ValueKind);

        var all = await Template("All");
        await Assign("all", 0, all, onReplies: false);
        Assert.Equal("<div>All: Alice at Acme</div>", (await Company()).GetProperty("html").GetString());
        Assert.False((await Company()).GetProperty("onReplies").GetBoolean());

        var group = _server.Store.SaveGroup(0, "Sales", null, PostPolicy.Anyone, ["alice@example.test"]);
        await Assign("group", group, await Template("Team"));
        Assert.Equal("Team", (await Company()).GetProperty("name").GetString());

        await Assign("user", Alice, 0);
        Assert.Equal(JsonValueKind.Null, (await Company()).ValueKind);
        await Assign("user", Alice, null);
        Assert.Equal("Team", (await Company()).GetProperty("name").GetString());

        var assigned = (await GetAsync("/api/organization")).GetProperty("assignments");
        Assert.Equal(2, assigned.GetArrayLength());
        (await _admin.DeleteAsync($"/api/signature-templates/{all}")).EnsureSuccessStatusCode();
        Assert.Single(_server.Store.SignatureAssignments());

        // Pages name themselves before anyone signs in; the installed app takes the same name.
        Assert.Equal("Acme Mail", (await GetAsync("/api/session")).GetProperty("organization").GetProperty("siteName").GetString());
        using var visitor = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        { BaseAddress = _server.Https };
        Assert.Equal("Acme", (await visitor.GetFromJsonAsync<JsonElement>("/mail/api/session"))
            .GetProperty("organization").GetProperty("company").GetString());
        Assert.Equal("Acme Mail", (await visitor.GetFromJsonAsync<JsonElement>("/mail/manifest.webmanifest")).GetProperty("name").GetString());
        // Webmail visitors have no way to the administrator's lists.
        Assert.False((await visitor.GetAsync("/mail/api/organization")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task RefusesWhatDoesNotFit()
    {
        async Task<HttpStatusCode> Put(string path, object body) => (await _admin.PutAsJsonAsync(path, body)).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Put("/api/organization", new { siteName = new string('x', 61) }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put($"/api/users/{Alice}/profile", new { city = new string('x', 201) }));
        Assert.Equal(HttpStatusCode.NotFound, await Put("/api/signature-assignments", new { kind = "user", target = 999, templateId = 0 }));
        Assert.Equal(HttpStatusCode.NotFound, await Put("/api/signature-assignments", new { kind = "all", target = 0, templateId = 5 }));
    }
}
