using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Sieve;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MimeKit.Cryptography;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace MailServerTests;

public sealed class IntegrationFeatureTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private Uri _adminUrl = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync(o =>
        {
            o.Sieve.Port = -1;
            o.Oidc = new OidcOptions
            {
                Enabled = true, Issuer = "https://id.test", ClientId = "mail", Admins = ["boss@example.test=admin"]
            };
        });
        _adminUrl = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private static HttpClient Client(Uri address) => new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new CookieContainer(), AllowAutoRedirect = false
    }) { BaseAddress = address };

    private long Id(string user) => _server.User(user).Id;

    [Fact]
    public async Task ATokenDoesOnlyWhatItWasMadeFor()
    {
        using var admin = Client(_adminUrl);
        async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object? body = null, string? token = null)
        {
            var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            if (token is null) request.Headers.Add("X-Admin-Request", "1");
            else request.Headers.Add("Authorization", "Bearer " + token);
            return await client.SendAsync(request);
        }
        var setup = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        await Send(admin, HttpMethod.Post, "/api/setup", new { name = "admin", password = "administrator pass", token = setup });
        async Task<string> Make(bool manage) => JsonDocument.Parse(await (await Send(admin, HttpMethod.Post, "/api/tokens",
            new { name = "script", manage, days = 30, current = "administrator pass" })).Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        var reading = await Make(manage: false);
        var managing = await Make(manage: true);

        using var script = Client(_adminUrl);
        var group = new { name = "Team", address = "team@example.test", policy = 1, members = new[] { "alice@example.test" } };
        Assert.Equal(HttpStatusCode.OK, (await Send(script, HttpMethod.Get, "/api/users", token: reading)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(script, HttpMethod.Post, "/api/groups", group, reading)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(script, HttpMethod.Post, "/api/groups", group, managing)).StatusCode);
        foreach (var path in new[] { "/api/settings", "/api/tokens", "/api/admins", $"/api/users/{Id("alice")}/mail/folders" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(script, HttpMethod.Get, path, token: managing)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(script, HttpMethod.Get, "/api/users", token: "asm_wrong")).StatusCode);
    }

    [Fact]
    public async Task EveryoneStartsWithTheSitesLookWhichIsOutlookUntilChanged()
    {
        using var admin = Client(_adminUrl);
        async Task<HttpStatusCode> Send(HttpMethod method, string path, object body)
        {
            var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("X-Admin-Request", "1");
            return (await admin.SendAsync(request)).StatusCode;
        }
        using var visitor = Client(_server.Https);
        Assert.Contains("\"look\":\"outlook\"", await visitor.GetStringAsync("/mail/api/session"));

        var setup = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        await Send(HttpMethod.Post, "/api/setup", new { name = "admin", password = "administrator pass", token = setup });
        var wanted = new { look = "firefox", accent = "#123abc", suite = "", rail = "" };
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Put, "/api/organization/appearance", wanted));
        Assert.Contains("\"accent\":\"#123abc\"", await visitor.GetStringAsync("/mail/api/session"));
        Assert.Equal(HttpStatusCode.BadRequest,
            await Send(HttpMethod.Put, "/api/organization/appearance", new { look = "firefox", accent = "red;}", suite = "", rail = "" }));
    }

    [Fact]
    public async Task SingleSignOnSignsInOnlyWhoTheProviderVouchesFor()
    {
        var oidc = _server.App.Services.GetRequiredService<OidcService>();
        var (nonce, email, verified) = ("", "alice@example.test", true);
        static string Part(object value) => System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        oidc.Fetch = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? JsonSerializer.Serialize(new { issuer = "https://id.test", authorization_endpoint = "https://id.test/authorize", token_endpoint = "https://id.test/token" })
            : JsonSerializer.Serialize(new
            {
                id_token = "x." + Part(new { iss = "https://id.test", aud = "mail", nonce, email, email_verified = verified,
                    exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() }) + ".x"
            }));

        async Task<HttpResponseMessage> SignIn(HttpClient client)
        {
            var start = await client.GetAsync("/mail/api/oidc/start");
            var query = System.Web.HttpUtility.ParseQueryString(start.Headers.Location!.Query);
            nonce = query["nonce"]!;
            return await client.GetAsync($"/mail/api/oidc/callback?code=abc&state={query["state"]}");
        }

        using var alice = Client(_server.Https);
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn(alice)).StatusCode);
        Assert.Contains("alice@example.test", await alice.GetStringAsync("/mail/api/session"));

        using var other = Client(_server.Https);
        verified = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await SignIn(other)).StatusCode);
        (verified, email) = (true, "stranger@elsewhere.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await SignIn(other)).StatusCode);
        // An answer the browser did not ask for is not taken.
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/mail/api/oidc/callback?code=abc&state=made-up")).StatusCode);
    }

    [Fact]
    public async Task RulesAreEditedAsASieveScript()
    {
        var store = _server.Store;
        var projects = store.CreateFolder(Id("alice"), 0, "Projects");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _server.App.Services.GetRequiredService<ManageSieveServer>().Port);
        Stream stream = tcp.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        async Task<string> Read()
        {
            var all = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
                all.AppendLine(line);
                if (line.StartsWith("OK", StringComparison.Ordinal) || line.StartsWith("NO", StringComparison.Ordinal)) break;
            }
            return all.ToString();
        }
        async Task<string> Command(string text)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text + "\r\n"));
            return await Read();
        }

        Assert.Contains("\"STARTTLS\"", await Read());
        var sign = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0alice@example.test\0" + TestServer.Password));
        Assert.StartsWith("NO", await Command($"AUTHENTICATE \"PLAIN\" \"{sign}\""));
        Assert.StartsWith("OK", await Command("STARTTLS"));
        var tls = new SslStream(stream, false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("localhost");
        stream = tls;
        reader = new StreamReader(stream, Encoding.ASCII);
        await Read();
        Assert.StartsWith("OK", await Command($"AUTHENTICATE \"PLAIN\" \"{sign}\""));

        var script = "require [\"fileinto\"];\r\n# rule: Work\r\nif header :contains \"subject\" \"project\" {\r\n    fileinto \"Projects\";\r\n}\r\n";
        Assert.StartsWith("OK", await Command($"PUTSCRIPT \"rules\" {{{script.Length}+}}\r\n{script}"));
        var rule = Assert.Single(MailRules.Load(store, Id("alice")));
        Assert.Equal(("Work", "subject", "project", (long?)projects), (rule.Name, rule.Field, rule.Contains, rule.MoveTo));
        Assert.Contains("fileinto \"Projects\"", await Command("GETSCRIPT \"rules\""));
        var bad = "if size :over 1M { discard; }\r\n";
        Assert.Contains("not supported", await Command($"CHECKSCRIPT {{{bad.Length}+}}\r\n{bad}"));
    }

    [Fact]
    public void EveryRuleSurvivesBeingWrittenAsSieveAndReadBack()
    {
        List<MailRule> rules =
        [
            new("A \"quoted\" one", "from", "boss\\ \"x\"", MoveTo: 5, MarkRead: true, Flag: true, Stop: true, Id: 1),
            new("B", "to", "list@", Delete: true, Id: 2, More: [new RuleTest("body", "unsubscribe")], AnyOf: true),
            new("C", "any", "", ForwardTo: "x@elsewhere.test", Id: 3, Disabled: true),
            new("D", "any", "win", ForwardTo: "x@elsewhere.test", Delete: true, CopyTo: 5, Id: 4)
        ];
        var script = SieveScript.Write(rules, _ => "Some/Folder");
        var read = SieveScript.Read(script, _ => 5);
        Assert.Equal(JsonSerializer.Serialize(rules), JsonSerializer.Serialize(read));
    }

    [Fact]
    public void SharedTaskListsAndNotesAppearWhenGranted()
    {
        var store = _server.Store;
        bool Sees(int type) => store.VisibleFolders(Id("alice")).Any(f => f.OwnerId == Id("bob") && f.Type == type);
        store.SaveShare(Id("bob"), Id("alice"), null, Access.None, Access.None, Access.None, false, tasks: Access.Read);
        Assert.True(Sees(FolderType.UserTasks));
        Assert.False(Sees(FolderType.UserNotes));
        store.SaveShare(Id("bob"), Id("alice"), null, Access.None, Access.None, Access.None, false, notes: Access.Write);
        Assert.True(Sees(FolderType.UserNotes));
        Assert.False(Sees(FolderType.UserTasks));
    }

    private sealed class Records() : DnsLookup(new ServerOptions())
    {
        public Dictionary<string, string> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);
        public override Task<List<string>> TxtAsync(string name, CancellationToken ct) =>
            Task.FromResult(Txt.TryGetValue(name, out var value) ? new List<string> { value } : []);
    }

    [Fact]
    public async Task ForwardedMailCarriesASealThatVerifies()
    {
        using var key = RSA.Create(2048);
        var keyFile = Path.Combine(_server.Options.DataDirectory, "dkim.pem");
        File.WriteAllText(keyFile, key.ExportRSAPrivateKeyPem());
        _server.Options.Outbound.DkimSelector = "s1";
        _server.Options.Outbound.DkimKeyFile = keyFile;
        var dns = new Records();
        dns.Txt["s1._domainkey.example.test"] = "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var arc = new ArcSealing(_server.Options, dns, NullLogger<ArcSealing>.Instance);

        var raw = Encoding.ASCII.GetBytes("Authentication-Results: localhost; spf=pass; dkim=pass; dmarc=pass header.from=remote.test\r\n")
            .Concat(TestServer.Message("Passed on")).ToArray();
        using var message = MimeMessage.Load(new MemoryStream(raw));
        message.Prepare(EncodingConstraint.SevenBit);
        await arc.SealAsync(message, "example.test", CancellationToken.None);

        Assert.Contains(message.Headers, h => h.Id == HeaderId.ArcSeal);
        var result = await new ArcVerifier(new SenderChecks.Resolver(dns)).VerifyAsync(message);
        Assert.Equal(ArcSignatureValidationResult.Pass, result.Chain);

        // Mail this server did not check on arrival is not vouched for.
        using var unchecked_ = MimeMessage.Load(new MemoryStream(TestServer.Message("Plain")));
        await arc.SealAsync(unchecked_, "example.test", CancellationToken.None);
        Assert.DoesNotContain(unchecked_.Headers, h => h.Id == HeaderId.ArcSeal);
    }

    [Fact]
    public void DaneAllowsOnlyTheCertificateTheRecordNames()
    {
        static X509Certificate2 Certificate()
        {
            using var key = RSA.Create(2048);
            return new CertificateRequest("CN=mx.remote.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }
        using var right = Certificate();
        using var wrong = Certificate();
        byte[] record = [3, 1, 1, .. SHA256.HashData(right.PublicKey.ExportSubjectPublicKeyInfo())];
        const SslPolicyErrors errors = SslPolicyErrors.RemoteCertificateChainErrors;
        Assert.True(Dane.Allows([record], right, [right], errors));
        Assert.False(Dane.Allows([record], wrong, [wrong], errors));
        Assert.False(Dane.Usable([1, 1, 1, 0]));
    }

    [Fact]
    public async Task ADomainThatAsksIsSentYesterdaysTlsReport()
    {
        _server.Options.Outbound.TlsReports = true;
        var dns = new Records();
        dns.Txt["_smtp._tls.remote.test"] = "v=TLSRPTv1; rua=mailto:reports@remote.test";
        var reports = new TlsReporting(_server.Store, _server.Options, dns,
            _server.App.Services.GetRequiredService<Delivery>(), NullLogger<TlsReporting>.Instance);
        reports.Record("remote.test", "mx.remote.test", null, "");
        reports.Record("remote.test", "mx.remote.test", null, "");
        reports.Record("remote.test", "mx.remote.test", null, "starttls-not-supported");

        await reports.SendDueAsync(DateTime.UtcNow, CancellationToken.None);
        Assert.Empty(_server.Store.DueQueue(10)); // today is not over
        await reports.SendDueAsync(DateTime.UtcNow.AddDays(1), CancellationToken.None);

        var sent = Assert.Single(_server.Store.DueQueue(10));
        Assert.Equal("reports@remote.test", sent.Recipient);
        using var message = MimeMessage.Load(new MemoryStream(sent.Raw));
        var part = message.BodyParts.OfType<MimePart>().Single(p => p.ContentType.MediaSubtype == "tlsrpt+gzip");
        var packed = new MemoryStream();
        part.Content.DecodeTo(packed);
        packed.Position = 0;
        using var document = JsonDocument.Parse(new GZipStream(packed, CompressionMode.Decompress));
        var summary = document.RootElement.GetProperty("policies")[0].GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("total-successful-session-count").GetInt32());
        Assert.Equal(1, summary.GetProperty("total-failure-session-count").GetInt32());
    }
}
