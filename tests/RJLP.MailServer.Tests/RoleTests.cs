using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Storage;

namespace MailServerTests;

/// <summary>The helpdesk role, password rules and passwords that have to be changed.</summary>
public sealed class RoleTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;

    private static HttpClient Browser(Uri address)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        return client;
    }

    private Uri Administration => new(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
    private long Alice => _server.User("alice").Id;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        _admin = Browser(Administration);
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        (await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = TestServer.Password, token })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task KeepsTheHelpdeskOutOfMailAndSettings()
    {
        (await _admin.PostAsJsonAsync("/api/admins", new { name = "help", password = TestServer.Password, current = TestServer.Password, role = "helpdesk" }))
            .EnsureSuccessStatusCode();
        using var help = Browser(Administration);
        (await help.PostAsJsonAsync("/api/login", new { name = "help", password = TestServer.Password })).EnsureSuccessStatusCode();

        (await help.GetAsync("/api/users")).EnsureSuccessStatusCode();
        (await help.PutAsJsonAsync($"/api/users/{Alice}/profile", new { mobile = "5" })).EnsureSuccessStatusCode();
        (await help.PostAsJsonAsync($"/api/users/{Alice}/helpdesk-reset", new { password = "a fresh password" })).EnsureSuccessStatusCode();
        Assert.True(_server.Store.MustChangePassword(Alice));

        foreach (var path in new[] { $"/api/users/{Alice}/mail/folders", $"/api/users/{Alice}/snippets", $"/api/users/{Alice}/search?q=a",
                     $"/api/users/{Alice}/export", "/api/settings", "/api/admins", "/api/logs", "/api/trace?from=a", "/api/backups" })
            Assert.Equal(HttpStatusCode.Forbidden, (await help.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await help.PutAsJsonAsync($"/api/users/{Alice}", new { enabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await help.PostAsJsonAsync("/api/admins/admin/role",
            new { role = "helpdesk", current = TestServer.Password })).StatusCode);

        (await _admin.PostAsJsonAsync("/api/admins/help/role", new { role = "full", current = TestServer.Password })).EnsureSuccessStatusCode();
        (await help.GetAsync("/api/settings")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admins/admin/role",
            new { role = "helpdesk", current = TestServer.Password })).StatusCode);
    }

    [Fact]
    public async Task ARoleOfItsOwnAllowsWhatWasTickedAndNothingElse()
    {
        object Role(string name, params string[] permissions) => new { name, permissions, current = TestServer.Password };
        var made = await _admin.PostAsJsonAsync("/api/roles", Role("Operator", "server", "groups"));
        var id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        (await _admin.PostAsJsonAsync("/api/admins", new { name = "op", password = TestServer.Password, current = TestServer.Password, role = id }))
            .EnsureSuccessStatusCode();
        using var op = Browser(Administration);
        (await op.PostAsJsonAsync("/api/login", new { name = "op", password = TestServer.Password })).EnsureSuccessStatusCode();

        (await op.GetAsync("/api/settings")).EnsureSuccessStatusCode();
        (await op.GetAsync("/api/groups")).EnsureSuccessStatusCode();
        foreach (var path in new[] { $"/api/users/{Alice}/mail/folders", "/api/admins", "/api/roles", "/api/tokens", "/api/backup", "/api/certificate/download" })
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/roles", Role("More", "content"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync($"/api/users/{Alice}/shares", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/modules/clamav/install", new { })).StatusCode);

        // Settings yes, but not the ones that decide who gets in or what is copied elsewhere.
        // The test server runs on whichever ports are free, which cannot be saved: give the file real ones first.
        // They are high ones, since Linux lets an ordinary user open no port below 1024.
        static int Free()
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }
        var full = (await _admin.GetFromJsonAsync<JsonNode>("/api/settings"))!["settings"]!;
        full["http"]!["httpsPort"] = Free();
        full["smtp"]!["port"] = 0;
        full["smtp"]!["submissionPort"] = 0;
        full["imap"]!["port"] = 0;
        full["imap"]!["tlsPort"] = 0;
        full["admin"]!["port"] = Free();
        (await _admin.PutAsJsonAsync("/api/settings", new { settings = full })).EnsureSuccessStatusCode();
        var settings = (await op.GetFromJsonAsync<JsonNode>("/api/settings"))!["settings"]!;
        var changed = await op.PutAsJsonAsync("/api/settings", new { settings });
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        settings["compliance"]!["journalMailbox"] = "alice@example.test";
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/settings", new { settings })).StatusCode);

        // A change to the role counts at once, and one in use cannot be removed.
        (await _admin.PostAsJsonAsync("/api/roles", new { id, name = "Operator", permissions = new[] { "groups" }, current = TestServer.Password }))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/settings")).StatusCode);
        var confirm = new { current = TestServer.Password };
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/roles/{id}/delete", confirm)).StatusCode);
        (await _admin.PostAsJsonAsync("/api/admins/op/role", new { role = "helpdesk", current = TestServer.Password })).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync($"/api/roles/{id}/delete", confirm)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/roles", Role("Bad", "everything"))).StatusCode);
    }

    // Whatever is added to the administration API has to be given to a permission or be named here as
    // something only a full administrator does.
    [Fact]
    public void EveryCallIsEitherInAPermissionOrForFullAdministratorsOnly()
    {
        string[] fullOnly = ["admins", "roles", "tokens", "upgrade", "backup", "backups", "certificate/download", "sites", "logs/forward", "ha", "ha/connect", "ha/standby", "vulnerabilities", "geoip", "admin/exposure"];
        var every = AdminPermissions.All.Select(p => p.Id).ToList();
        var missing = _server.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/", StringComparison.Ordinal))
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method => (Method: method,
                Path: Regex.Replace("/" + e.RoutePattern.RawText!.TrimStart('/').Replace("{module}", "clamav").Replace("{action}", "start")
                    .Replace("{device}", "d"), @"\{[^}]*\}", "1"))) ?? [])
            .Where(c => !AdminPermissions.Allow(every, c.Method, c.Path))
            .Where(c => !fullOnly.Any(f => c.Path[5..] == f || c.Path[5..].StartsWith(f + "/", StringComparison.Ordinal)))
            .Select(c => $"{c.Method} {c.Path}").Distinct().ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public async Task AsksForANewPasswordBeforeAnythingElse()
    {
        using var alice = Browser(_server.Https);
        var setup = (await (await alice.PostAsJsonAsync("/mail/api/login", new { email = "alice@example.test", password = TestServer.Password }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setup");
        var code = Totp.Code(setup.GetProperty("secret").GetString()!, Totp.Step(DateTimeOffset.UtcNow));
        (await alice.PostAsJsonAsync("/mail/api/setup", new { token = setup.GetProperty("token").GetString(), code })).EnsureSuccessStatusCode();

        (await _admin.PutAsJsonAsync($"/api/users/{Alice}/password-state", new { on = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.GetAsync($"/mail/api/users/{Alice}/mail/folders")).StatusCode);
        Assert.True((await alice.GetFromJsonAsync<JsonElement>("/mail/api/session")).GetProperty("mustChange").GetBoolean());

        (await _admin.PutAsJsonAsync("/api/password-rules", new { minLength = 12, mixed = true })).EnsureSuccessStatusCode();
        Task<HttpResponseMessage> Change(string password) =>
            alice.PostAsJsonAsync("/mail/api/password", new { current = TestServer.Password, password });
        Assert.Equal(HttpStatusCode.BadRequest, (await Change("all small letters here")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Change(TestServer.Password)).StatusCode);
        (await Change("Better Password 9")).EnsureSuccessStatusCode();
        (await alice.GetAsync($"/mail/api/users/{Alice}/mail/folders")).EnsureSuccessStatusCode();
    }
}
