using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Storage;

namespace MailServerTests;

/// <summary>The logo, and what people may see and change of their own contact details.</summary>
public sealed class SelfServiceTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private HttpClient _alice = null!;

    private static HttpClient Browser(Uri address)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        return client;
    }

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        _admin = Browser(new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal))));
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        (await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = TestServer.Password, token })).EnsureSuccessStatusCode();
        _alice = Browser(_server.Https);
        var setup = (await (await _alice.PostAsJsonAsync("/mail/api/login", new { email = "alice@example.test", password = TestServer.Password }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setup");
        var code = Totp.Code(setup.GetProperty("secret").GetString()!, Totp.Step(DateTimeOffset.UtcNow));
        (await _alice.PostAsJsonAsync("/mail/api/setup", new { token = setup.GetProperty("token").GetString(), code })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        _alice.Dispose();
        await _server.DisposeAsync();
    }

    private long Alice => _server.User("alice").Id;

    [Fact]
    public async Task ChangesOnlyWhatThePermissionAllows()
    {
        _server.Store.SetProfile(Alice, new Profile { JobTitle = "Clerk", Mobile = "1" });
        // As installed, people see their details and change none.
        Assert.Equal("view", (await _alice.GetFromJsonAsync<JsonElement>("/mail/api/myprofile")).GetProperty("access").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _alice.PutAsJsonAsync("/mail/api/myprofile", new { mobile = "2" })).StatusCode);

        (await _admin.PutAsJsonAsync("/api/organization/profile-policy", new { access = "edit", fields = new[] { "mobile", "nonsense" } }))
            .EnsureSuccessStatusCode();
        (await _alice.PutAsJsonAsync("/mail/api/myprofile", new { mobile = " 2 ", jobTitle = "Chief" })).EnsureSuccessStatusCode();
        Assert.Equal(("2", "Clerk"), (_server.Store.Profile(Alice).Mobile, _server.Store.Profile(Alice).JobTitle));
        Assert.Equal(["mobile"], _server.Store.DefaultProfilePolicy().Fields);

        // A mailbox's own rule wins.
        (await _admin.PutAsJsonAsync($"/api/users/{Alice}/profile-policy", new { access = "hidden" })).EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await _alice.GetFromJsonAsync<JsonElement>("/mail/api/myprofile")).GetProperty("profile").ValueKind);
        (await _admin.PutAsJsonAsync($"/api/users/{Alice}/profile-policy", new { access = "" })).EnsureSuccessStatusCode();
        Assert.Null(_server.Store.OwnProfilePolicy(Alice));
        Assert.False((await _alice.GetAsync("/mail/api/organization")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task AcceptsOnlyAPictureAsTheLogo()
    {
        Task<HttpResponseMessage> Put(byte[] data) => _admin.PutAsJsonAsync("/api/organization/logo", new { data = Convert.ToBase64String(data) });
        Assert.Equal(HttpStatusCode.BadRequest, (await Put("<svg/>"u8.ToArray())).StatusCode);
        (await Put([0x89, (byte)'P', (byte)'N', (byte)'G', 1])).EnsureSuccessStatusCode();
        Assert.StartsWith("data:image/png;base64,", _server.Store.Logo());
        (await _admin.PutAsJsonAsync("/api/organization/logo", new { data = "" })).EnsureSuccessStatusCode();
        Assert.Empty(_server.Store.Logo());
    }
}
