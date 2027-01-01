using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace MailServerTests;

public sealed class AdminTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private Uri _adminUrl = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        // Two HTTPS listeners: phones first, administration second.
        _adminUrl = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = Client(_adminUrl);
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private static HttpClient Client(Uri address) => new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        CookieContainer = new CookieContainer()
    }) { BaseAddress = address };

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool header = true)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (header) request.Headers.Add("X-Admin-Request", "1");
        return await _admin.SendAsync(request);
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null)
    {
        var response = await SendAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private string SetupToken => File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));

    private Task SignInAsync() =>
        JsonAsync(HttpMethod.Post, "/api/setup", new { name = "admin", password = "administrator pass", token = SetupToken });

    [Fact]
    public async Task PublicListenerDoesNotServeAdministration()
    {
        using var publicClient = Client(_server.Https);
        foreach (var path in new[] { "/api/session", "/api/users", "/API/session", "/app.js" })
            Assert.Equal(HttpStatusCode.NotFound, (await publicClient.GetAsync(path)).StatusCode);
        Assert.DoesNotContain("<html", await publicClient.GetStringAsync("/"));
    }

    [Fact]
    public async Task AdministratorsAreManagedOnlyWithThePasswordAndNeverRemoveThemselves()
    {
        await SignInAsync();
        async Task<HttpStatusCode> Post(string path, object body) => (await SendAsync(HttpMethod.Post, path, body)).StatusCode;

        Assert.Equal(HttpStatusCode.Forbidden, await Post("/api/admins", new { name = "second", password = "another admin pass", current = "wrong" }));
        Assert.Equal(HttpStatusCode.OK, await Post("/api/admins", new { name = "Second", password = "another admin pass", current = "administrator pass" }));
        // An existing name must not have its password replaced.
        Assert.Equal(HttpStatusCode.BadRequest, await Post("/api/admins", new { name = "second", password = "taken over pass", current = "administrator pass" }));
        Assert.Equal(2, (await JsonAsync(HttpMethod.Get, "/api/admins")).GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, await Post("/api/admins/admin/delete", new { current = "administrator pass" }));
        Assert.Equal(HttpStatusCode.Forbidden, await Post("/api/admins/second/delete", new { current = "wrong" }));
        Assert.Equal(HttpStatusCode.OK, await Post("/api/admins/second/delete", new { current = "administrator pass" }));
        Assert.Equal(1, (await JsonAsync(HttpMethod.Get, "/api/admins")).GetArrayLength());

        _server.Deliver("alice", TestServer.Message("Quarterly zebra report"));
        var hits = await JsonAsync(HttpMethod.Get, $"/api/users/{_server.User("alice").Id}/search?q=zebra");
        Assert.Equal("Quarterly zebra report", hits.EnumerateArray().Single().GetProperty("title").GetString());
    }

    [Fact]
    public async Task ServesPagesWithRestrictivePolicy()
    {
        var page = await _admin.GetAsync("/");
        Assert.Contains("app.js", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/app.css")).StatusCode);
    }

    [Fact]
    public async Task SetupNeedsTheCodeAndHappensOnce()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _admin.GetAsync("/api/users")).StatusCode);
        var wrong = await SendAsync(HttpMethod.Post, "/api/setup", new { name = "x", password = "long password", token = "nope" });
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        var token = SetupToken;
        await SignInAsync();
        var again = await SendAsync(HttpMethod.Post, "/api/setup", new { name = "y", password = "long password", token });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/api/users")).StatusCode);

        await JsonAsync(HttpMethod.Post, "/api/logout");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _admin.GetAsync("/api/users")).StatusCode);
        await JsonAsync(HttpMethod.Post, "/api/login", new { name = "admin", password = "administrator pass" });
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task RefusesChangesWithoutTheRequestHeader()
    {
        await SignInAsync();
        var response = await SendAsync(HttpMethod.Post, "/api/users",
            new { email = "eve@example.test", password = "long password" }, header: false);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_server.Store.FindUser("eve@example.test"));
    }

    [Fact]
    public async Task ManagesMailboxes()
    {
        await SignInAsync();
        var created = await JsonAsync(HttpMethod.Post, "/api/users",
            new { email = "dave@example.test", displayName = "Dave", password = TestServer.Password, quotaMb = 5 });
        var id = created.GetProperty("id").GetInt64();
        await JsonAsync(HttpMethod.Post, $"/api/users/{id}/aliases", new { alias = "info@example.test" });
        Assert.Equal("dave@example.test", _server.Store.FindRecipient("info@example.test")!.Email);

        using var phone = new Phone(_server, "dave");
        var options = () => phone.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/Microsoft-Server-ActiveSync"));
        Assert.Equal(HttpStatusCode.OK, (await options()).StatusCode);
        await JsonAsync(HttpMethod.Put, $"/api/users/{id}", new { displayName = "David", enabled = false, quotaMb = 0 });
        Assert.Equal(HttpStatusCode.Unauthorized, (await options()).StatusCode);

        var list = (await JsonAsync(HttpMethod.Get, "/api/users")).EnumerateArray().Single(u => u.GetProperty("id").GetInt64() == id);
        Assert.Equal("David", list.GetProperty("displayName").GetString());
        Assert.False(list.TryGetProperty("passwordHash", out _));

        await JsonAsync(HttpMethod.Delete, $"/api/users/{id}");
        Assert.Null(_server.Store.FindUser("dave@example.test"));
    }

    [Fact]
    public async Task FullMailboxRefusesMoreMail()
    {
        var bob = _server.User("bob");
        _server.Store.UpdateUser(bob.Id, "bob", true, 1);
        _server.Deliver("bob", TestServer.Message("big", new string('x', 1_100_000)));
        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", _server.Smtp.Port, SecureSocketOptions.StartTls);
        var message = MimeMessage.Load(new MemoryStream(TestServer.Message("more", to: "bob@example.test")));
        var error = await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(message));
        Assert.Equal(452, (int)error.StatusCode);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>The server's settings with the test-only "any port" values replaced by real ones.</summary>
    private static ServerOptions ValidSettings(JsonElement data)
    {
        var settings = ConfigFile.Parse(data.GetProperty("settings").GetRawText());
        settings.Http.HttpsPort = FreePort();
        settings.Smtp.Port = settings.Smtp.SubmissionPort = 0;
        settings.Imap.Port = settings.Imap.TlsPort = 0;
        settings.Admin.Port = FreePort();
        return settings;
    }

    [Fact]
    public async Task SavesValidSettingsAndKeepsThePasswordPrivate()
    {
        await SignInAsync();
        var data = await JsonAsync(HttpMethod.Get, "/api/settings");
        var settings = ValidSettings(data);
        settings.Hostname = "mail.example.test";
        settings.Outbound.SmartHost = "relay.example.test";
        settings.Outbound.SmartHostPassword = "s3cret-relay";
        settings.DataDirectory = "somewhere-else"; // not editable from the web
        await JsonAsync(HttpMethod.Put, "/api/settings", new { settings });

        var saved = ConfigFile.Parse(File.ReadAllText(_server.Options.ConfigFile));
        Assert.Equal("mail.example.test", saved.Hostname);
        Assert.NotEqual("somewhere-else", saved.DataDirectory);
        var reread = await JsonAsync(HttpMethod.Get, "/api/settings");
        Assert.DoesNotContain("s3cret-relay", reread.GetRawText());
        Assert.True(reread.GetProperty("restartRequired").GetBoolean());

        // Saving again without retyping the password keeps it.
        settings.Outbound.SmartHostPassword = "";
        await JsonAsync(HttpMethod.Put, "/api/settings", new { settings });
        Assert.Equal("s3cret-relay", ConfigFile.Parse(File.ReadAllText(_server.Options.ConfigFile)).Outbound.SmartHostPassword);
    }

    [Fact]
    public async Task RejectsSettingsThatWouldStopTheServer()
    {
        await SignInAsync();
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var data = await JsonAsync(HttpMethod.Get, "/api/settings");
        var taken = ((IPEndPoint)occupied.LocalEndpoint).Port;
        foreach (var (breakIt, expected) in new (Action<ServerOptions>, string)[]
                 {
                     (s => s.Http.HttpsPort = taken, $"HTTPS port {taken} is unavailable"),
                     (s => s.Admin.Port = 0, "administration port cannot be disabled"),
                     (s => s.Smtp.Address = "not-an-address", "SMTP listen address"),
                     (s => s.Smtp.Port = s.Smtp.SubmissionPort = FreePort(), "used more than once"),
                     (s => s.Hostname = "not a host", "Server name")
                 })
        {
            var settings = ValidSettings(data);
            breakIt(settings);
            var response = await SendAsync(HttpMethod.Put, "/api/settings", new { settings });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(expected, await response.Content.ReadAsStringAsync());
        }
        Assert.False(File.Exists(_server.Options.ConfigFile));
        await JsonAsync(HttpMethod.Put, "/api/settings", new { settings = ValidSettings(data) });
        Assert.True(File.Exists(_server.Options.ConfigFile));
    }

    [Fact]
    public void RestoresPreviousSettingsAfterAFailedRestart()
    {
        var file = Path.Combine(_server.Options.DataDirectory, "rollback.json");
        File.WriteAllText(file, "{ \"Hostname\": \"good.example.test\" }");
        ConfigFile.MarkGood(file);
        Assert.False(ConfigFile.TryRollBack(file)); // no restart was pending
        ConfigFile.Save(file, new ServerOptions { Hostname = "bad.example.test" });
        ConfigFile.PrepareRestart(file);
        Assert.True(ConfigFile.TryRollBack(file));
        Assert.Equal("good.example.test", ConfigFile.Load(file).Hostname);
        Assert.False(ConfigFile.TryRollBack(file));
    }

    /// <summary>What a client that does not know the certificate receives in the TLS handshake.</summary>
    private static async Task<(string Subject, List<string> Chain)> HandshakeAsync(Uri address)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, address.Port);
        var chain = new List<string>();
        await using var tls = new SslStream(tcp.GetStream(), false, (_, _, built, _) =>
        {
            chain.AddRange(built!.ChainElements.Select(e => e.Certificate.Subject));
            return true;
        });
        await tls.AuthenticateAsClientAsync("localhost");
        return (tls.RemoteCertificate!.Subject, chain);
    }

    [Fact]
    public async Task InstallsAPemChainWithoutRestarting()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        CertificateRequest Authority(string name, RSA key)
        {
            var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            return request;
        }
        using var rootKey = RSA.Create(2048);
        using var middleKey = RSA.Create(2048);
        using var leafKey = RSA.Create(2048);
        var rootRequest = Authority($"CN=Test Root {suffix}", rootKey);
        rootRequest.CertificateExtensions.RemoveAt(0);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var root = rootRequest.CreateSelfSigned(from, from.AddDays(30));
        using var middlePublic = Authority($"CN=Test Intermediate {suffix}", middleKey).Create(root, from, from.AddDays(20), [1, 2, 3]);
        using var middle = middlePublic.CopyWithPrivateKey(middleKey);
        using var leaf = CertificateProvider.Request(leafKey, ["localhost"]).Create(middle, from, from.AddDays(10), [4, 5, 6]);

        try
        {
            await SignInAsync();
            await JsonAsync(HttpMethod.Post, "/api/certificate/upload", new
            {
                certificatePem = leaf.ExportCertificatePem() + "\n" + middlePublic.ExportCertificatePem(),
                keyPem = leafKey.ExportPkcs8PrivateKeyPem()
            });
            var (subject, chain) = await HandshakeAsync(_server.Https);
            Assert.Equal("CN=localhost", subject);
            Assert.Contains($"CN=Test Intermediate {suffix}", chain);
            var info = await JsonAsync(HttpMethod.Get, "/api/certificate");
            Assert.False(info.GetProperty("selfSigned").GetBoolean());

            await JsonAsync(HttpMethod.Post, "/api/certificate/self-signed");
            Assert.True((await JsonAsync(HttpMethod.Get, "/api/certificate")).GetProperty("selfSigned").GetBoolean());
        }
        finally
        {
            TestCertificates.RemoveStored(c => c.Subject.Contains(suffix));
        }
    }

    [Fact]
    public async Task CreatesSigningRequestsDkimKeysBackupsAndDnsAdvice()
    {
        await SignInAsync();
        var request = await JsonAsync(HttpMethod.Post, "/api/certificate/request");
        Assert.Contains("BEGIN CERTIFICATE REQUEST", request.GetProperty("pem").GetString());

        await JsonAsync(HttpMethod.Post, "/api/dkim");
        var dns = await JsonAsync(HttpMethod.Get, "/api/dns");
        Assert.Contains(dns.GetProperty("records").EnumerateArray(),
            r => r.GetProperty("name").GetString() == "mail._domainkey.example.test");

        var backup = await _admin.GetByteArrayAsync("/api/backup");
        Assert.Equal("SQLite format 3"u8.ToArray(), backup[..15]);
        var dashboard = await JsonAsync(HttpMethod.Get, "/api/dashboard");
        Assert.Equal(2, dashboard.GetProperty("mailboxes").GetInt32());
        Assert.NotEmpty((await JsonAsync(HttpMethod.Get, "/api/logs")).GetProperty("entries").EnumerateArray());
        await JsonAsync(HttpMethod.Post, "/api/test-mail", new { to = "alice@example.test" });
        Assert.Single(_server.Store.Messages(_server.User("alice").Id, _server.Folder("alice", FolderType.Inbox)));
    }
}
