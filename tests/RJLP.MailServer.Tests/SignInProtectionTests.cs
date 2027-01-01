using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace MailServerTests;

/// <summary>Staying signed in, guarding the sign-in pages, countries, and the warning about outside access.</summary>
public sealed class SignInProtectionTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private CookieContainer _cookies = null!;
    private Uri _url = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        _url = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _cookies = new CookieContainer();
        _admin = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = _cookies
        }) { BaseAddress = _url };
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<HttpResponseMessage> PostAsync(string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Admin-Request", "1");
        return await _admin.SendAsync(request);
    }

    private Task<HttpResponseMessage> SetupAsync(int stay) => PostAsync("/api/setup", new
    {
        name = "admin", password = "administrator pass", stay,
        token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"))
    });

    private string Token => _cookies.GetCookies(_url)["__Host-rjlp-mail-admin"]!.Value;

    [Fact]
    public async Task StaysSignedInForTheChosenTime()
    {
        var answer = await SetupAsync(43200);
        var cookie = answer.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("max-age=2592000", cookie);
        Assert.StartsWith("max-age=", answer.Headers.GetValues("Strict-Transport-Security").Single());

        // Kept in the database, so it is still there for the server after a restart.
        var after = new AdminSessions(_server.Store);
        Assert.Equal("admin", after.Find(Token));
        Assert.InRange(after.Remaining(Token)!.Value.TotalDays, 29.9, 30);

        // A password change ends the other sign-ins, and not the one it was made with.
        var sessions = _server.App.Services.GetRequiredService<AdminSessions>();
        var other = sessions.Create("admin", TimeSpan.FromDays(7));
        Assert.True((await PostAsync("/api/admin/password", new { current = "administrator pass", password = "another long password" })).IsSuccessStatusCode);
        Assert.Null(sessions.Find(other));
        Assert.Equal("admin", sessions.Find(Token));

        // Changed some other way, such as from the command line, it ends this one too.
        _server.Store.SetAdmin("admin", Passwords.Hash("set from elsewhere"));
        Assert.Null(sessions.Find(Token));
    }

    [Fact]
    public async Task UsualSignInIsNotKeptAndOddLengthsCountAsUsual()
    {
        var cookie = (await SetupAsync(999999)).Headers.GetValues("Set-Cookie").Single();
        Assert.DoesNotContain("max-age", cookie);
        Assert.Null(new AdminSessions(_server.Store).Find(Token));
        Assert.Null(StaySignedIn.Length(30));
        Assert.Null(StaySignedIn.Length(null));
        Assert.Equal(TimeSpan.FromHours(1), StaySignedIn.Length(60));
    }

    [Fact]
    public void GuardsAnAccountGuessedAtFromManyPlaces()
    {
        var auth = _server.App.Services.GetRequiredService<Authenticator>();
        IPAddress home = IPAddress.Parse("203.0.113.5"), stranger = IPAddress.Parse("198.51.100.9");
        _server.Store.AddSignIn("alice@example.test", home.ToString(), SignInLog.Network(home), "webmail");
        for (var i = 0; i < _server.Options.Security.MaxAuthFailures * 3; i++) auth.RecordGuess("alice@example.test");

        Assert.True(auth.Guarded("Alice@example.test", stranger));
        Assert.Null(auth.Authenticate("alice@example.test", TestServer.Password, stranger, Protocol.Webmail));
        // Its owner, where they have signed in before, and programs that already work are not shut out.
        Assert.NotNull(auth.Authenticate("alice@example.test", TestServer.Password, home, Protocol.Webmail));
        Assert.NotNull(auth.Authenticate("alice@example.test", TestServer.Password, stranger, Protocol.Imap));

        var throttle = new SignInThrottle(3);
        Assert.Equal([true, true, true, false], Enumerable.Range(0, 4).Select(_ => throttle.Allow(stranger)));
        Assert.True(throttle.Allow(IPAddress.Loopback));
    }

    // A database in MaxMind's format with a single node: addresses below 128.0.0.0 are in the US, the rest unknown.
    private static byte[] Database()
    {
        var bytes = new List<byte>();
        void Text(string s) { bytes.Add((byte)(0x40 | s.Length)); bytes.AddRange(Encoding.UTF8.GetBytes(s)); }
        void Map(int count) => bytes.Add((byte)(0xE0 | count));
        void Number(int type, byte value) { bytes.Add((byte)(type << 5 | 1)); bytes.Add(value); }
        bytes.AddRange([0, 0, 17, 0, 0, 1]); // left points at the data, right at nothing
        bytes.AddRange(new byte[16]);
        Map(1); Text("country"); Map(1); Text("iso_code"); Text("US");
        bytes.AddRange([0xAB, 0xCD, 0xEF]); bytes.AddRange("MaxMind.com"u8.ToArray());
        Map(9);
        Text("binary_format_major_version"); Number(5, 2);
        Text("binary_format_minor_version"); bytes.Add(0xA0);
        Text("build_epoch"); bytes.AddRange([0x04, 0x02, 0x70, 0, 0, 0]);
        Text("database_type"); Text("GeoLite2-Country");
        Text("description"); Map(0);
        Text("ip_version"); Number(5, 4);
        Text("languages"); bytes.AddRange([0x00, 0x04]);
        Text("node_count"); Number(6, 1);
        Text("record_size"); Number(5, 24);
        return [.. bytes];
    }

    [Fact]
    public void BlocksCountriesAndKeepsAllowedOnesAWhitelist()
    {
        var file = Path.Combine(_server.Options.DataDirectory, "blocked.mmdb");
        File.WriteAllBytes(file, Database());
        var american = IPAddress.Parse("8.8.8.8");

        var blocked = new SignInRules([], [], file, ["us"]);
        Assert.Null(blocked.Problem);
        Assert.False(blocked.Allows(american));
        Assert.True(blocked.Allows(IPAddress.Loopback));
        Assert.True(blocked.Allows(IPAddress.Parse("192.168.1.5")));
        Assert.True(new SignInRules([], [], file, ["GB"]).Allows(american));
        // Blocked wins over allowed, and a listed network wins over both.
        Assert.False(new SignInRules([], ["US"], file, ["US"]).Allows(american));
        Assert.True(new SignInRules(["8.8.8.0/24"], [], file, ["US"]).Allows(american));
        // A list of networks stays a whitelist when countries are blocked as well.
        Assert.False(new SignInRules(["203.0.113.0/24"], [], file, ["GB"]).Allows(american));
        Assert.NotNull(new SignInRules([], [], file, ["USA"]).Problem);
        Assert.NotNull(new SignInRules([], [], "", ["US"]).Problem);
    }

    [Fact]
    public void LimitsCountriesWithAMaxMindDatabase()
    {
        var file = Path.Combine(_server.Options.DataDirectory, "test.mmdb");
        File.WriteAllBytes(file, Database());
        var us = new SignInRules([], ["US"], file);
        Assert.Null(us.Problem);
        Assert.True(us.Allows(IPAddress.Parse("8.8.8.8")));
        Assert.False(us.Allows(IPAddress.Parse("200.1.1.1")));
        Assert.False(new SignInRules([], ["GB"], file).Allows(IPAddress.Parse("8.8.8.8")));
        Assert.True(new SignInRules([], ["GB"], file).Allows(IPAddress.Loopback));
    }

    [Fact]
    public async Task KeepsNoSignInLongerThanTheServerAllows()
    {
        _server.Options.Security.MaxStayAdminMinutes = 1440;
        var cookie = (await SetupAsync(43200)).Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("max-age=86400", cookie);
        var sessions = _server.App.Services.GetRequiredService<AdminSessions>();
        Assert.Equal("admin", sessions.Find(Token));
        Assert.Equal(1440, (await _admin.GetFromJsonAsync<JsonElement>("/api/session")).GetProperty("maxStay").GetInt32());

        // Lowering it ends what was kept for longer, once it is older than the new longest.
        _server.Options.Security.MaxStayAdminMinutes = 30;
        Assert.Null(sessions.Find(Token));
        Assert.Null(StaySignedIn.Capped(TimeSpan.FromDays(7), 30));
        Assert.Equal(TimeSpan.FromHours(4), StaySignedIn.Capped(TimeSpan.FromDays(7), 240));
    }

    [Fact]
    public async Task FilesMailFromListedCountriesInJunkWithoutRefusingIt()
    {
        var file = Path.Combine(_server.Options.DataDirectory, "test.mmdb");
        File.WriteAllBytes(file, Database());
        _server.Options.Security.CountryFile = file;
        _server.Options.Filtering.SenderChecks = SenderCheckMode.Off;
        _server.Options.Filtering.JunkCountries = ["us"];
        var filter = _server.App.Services.GetRequiredService<InboundFilter>();
        async Task<Screening> From(string address) => await filter.ScreenAsync(IPAddress.Parse(address), "x", "carol@remote.test",
            ["alice@example.test"], TestServer.Message("Hello"), default);

        var listed = await From("8.8.8.8");
        Assert.True(listed.Junk);
        Assert.Null(listed.Refusal);
        Assert.Contains("sent from US", Encoding.ASCII.GetString(listed.Raw));
        Assert.False((await From("200.1.1.1")).Junk); // country not known
        Assert.False((await From("10.0.0.5")).Junk);  // the local network
        _server.Options.Filtering.SpamAllow = ["remote.test"];
        Assert.False((await From("8.8.8.8")).Junk);
    }

    private sealed class MaxMind(byte[] database) : HttpMessageHandler
    {
        public int Downloads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization?.Parameter != Convert.ToBase64String("123:secret"u8.ToArray()))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var ms = new MemoryStream();
            if (request.Method == HttpMethod.Get)
            {
                Downloads++;
                using var zipped = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true);
                using var tar = new TarWriter(zipped);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "GeoLite2-Country_1/GeoLite2-Country.mmdb") { DataStream = new MemoryStream(database) });
            }
            var content = new ByteArrayContent(ms.ToArray());
            content.Headers.LastModified = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }

    [Fact]
    public async Task DownloadsTheDatabaseOnlyWhenThereIsANewerOne()
    {
        var geoip = _server.App.Services.GetRequiredService<GeoIpService>();
        var maxMind = new MaxMind(Database());
        geoip.Http = new HttpClient(maxMind);
        _server.Options.Security.MaxMindAccountId = "123";
        _server.Options.Security.MaxMindLicenseKey = "wrong";
        await geoip.UpdateAsync(default);
        Assert.Contains("did not accept", geoip.Status.Error);
        Assert.False(geoip.Status.Present);

        _server.Options.Security.MaxMindLicenseKey = "secret";
        await geoip.UpdateAsync(default);
        await geoip.UpdateAsync(default);
        Assert.True(geoip.Status.Present);
        Assert.Null(geoip.Status.Error);
        Assert.Equal(1, maxMind.Downloads);
    }

    [Fact]
    public async Task WarnsAboutOutsideAccessUntilItIsAcknowledged()
    {
        await SetupAsync(30);
        async Task<JsonElement> Session() => await _admin.GetFromJsonAsync<JsonElement>("/api/session");
        async Task<JsonElement> Health() => (await _admin.GetFromJsonAsync<JsonElement>("/api/connection-test")).EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "Administration page");
        Assert.Equal(JsonValueKind.Null, (await Session()).GetProperty("exposed").ValueKind);
        Assert.Equal("ok", (await Health()).GetProperty("status").GetString());

        _server.Options.Admin.Address = "0.0.0.0"; // as if it had been started that way
        Assert.StartsWith("0.0.0.0:", (await Session()).GetProperty("exposed").GetString());
        Assert.Equal("warn", (await Health()).GetProperty("status").GetString());

        Assert.True((await PostAsync("/api/admin/exposure/acknowledge", new { })).IsSuccessStatusCode);
        Assert.Equal(JsonValueKind.Null, (await Session()).GetProperty("exposed").ValueKind);
        var check = await Health();
        Assert.Equal("ok", check.GetProperty("status").GetString());
        Assert.Contains("Acknowledged by admin on ", check.GetProperty("detail").GetString());

        // A different address or port has not been acknowledged.
        _server.Options.Admin.Address = "192.0.2.10";
        Assert.Equal("warn", (await Health()).GetProperty("status").GetString());
    }
}
