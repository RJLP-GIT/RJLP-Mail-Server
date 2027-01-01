using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using RJLP.MailServer.Acme;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailServerTests;

/// <summary>
/// A minimal certificate authority speaking ACME. Like the real one it verifies every signature and nonce,
/// fetches the challenge over HTTP, and signs the key in the certificate request.
/// </summary>
public sealed class AcmeTests : IDisposable
{
    private readonly string _authorityName = "CN=Fake Authority " + Guid.NewGuid().ToString("N")[..8];

    public void Dispose() => TestCertificates.RemoveStored(c => c.Subject == _authorityName);

    private static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<WebApplication> AuthorityAsync(int challengePort, bool rejectChallenge)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        var nonces = new HashSet<string>();
        ECDsa? account = null;
        string thumbprint = "", status = "pending", certificate = "";
        using var authorityKey = RSA.Create(2048);
        var request = new CertificateRequest(_authorityName, authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

        string Base(HttpContext c) => $"http://{c.Request.Host}";
        void Nonce(HttpContext c)
        {
            var nonce = Guid.NewGuid().ToString("N");
            nonces.Add(nonce);
            c.Response.Headers["Replay-Nonce"] = nonce;
        }

        // Returns the payload after checking the signature, nonce and target address.
        async Task<JsonElement> ReadAsync(HttpContext c)
        {
            var jws = (await JsonDocument.ParseAsync(c.Request.Body)).RootElement;
            string head = jws.GetProperty("protected").GetString()!, payload = jws.GetProperty("payload").GetString()!;
            var header = JsonDocument.Parse(Decode(head)).RootElement;
            Assert.True(nonces.Remove(header.GetProperty("nonce").GetString()!), "nonce reused or unknown");
            Assert.Equal(Base(c) + c.Request.Path, header.GetProperty("url").GetString());
            if (header.TryGetProperty("jwk", out var jwk))
            {
                string x = jwk.GetProperty("x").GetString()!, y = jwk.GetProperty("y").GetString()!;
                account = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = Decode(x), Y = Decode(y) } });
                thumbprint = AcmeClient.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes($"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}")));
            }
            Assert.True(account!.VerifyData(Encoding.ASCII.GetBytes($"{head}.{payload}"), Decode(jws.GetProperty("signature").GetString()!),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "bad signature");
            Nonce(c);
            return payload.Length == 0 ? default : JsonDocument.Parse(Decode(payload)).RootElement;
        }

        app.MapGet("/directory", (HttpContext c) => Results.Json(new
            { newNonce = Base(c) + "/nonce", newAccount = Base(c) + "/account", newOrder = Base(c) + "/order" }));
        app.MapMethods("/nonce", ["HEAD"], (HttpContext c) => Nonce(c));
        app.MapPost("/account", async (HttpContext c) =>
        {
            Assert.True((await ReadAsync(c)).GetProperty("termsOfServiceAgreed").GetBoolean());
            c.Response.Headers.Location = Base(c) + "/account/1";
            return Results.Json(new { status = "valid" });
        });
        object Order(HttpContext c) => new
        {
            status = certificate.Length > 0 ? "valid" : "pending",
            authorizations = new[] { Base(c) + "/authz" }, finalize = Base(c) + "/finalize", certificate = Base(c) + "/certificate"
        };
        app.MapPost("/order", async (HttpContext c) =>
        {
            await ReadAsync(c);
            c.Response.Headers.Location = Base(c) + "/order/1";
            return Results.Json(Order(c), statusCode: 201);
        });
        app.MapPost("/order/1", async (HttpContext c) => { await ReadAsync(c); return Results.Json(Order(c)); });
        app.MapPost("/authz", async (HttpContext c) =>
        {
            await ReadAsync(c);
            return Results.Json(new
            {
                status, identifier = new { type = "dns", value = "mail.example.test" },
                challenges = new[] { new { type = "http-01", url = Base(c) + "/challenge", token = "tok123",
                    error = status == "invalid" ? new { detail = "wrong response" } : null } }
            });
        });
        app.MapPost("/challenge", async (HttpContext c) =>
        {
            await ReadAsync(c);
            using var http = new HttpClient();
            var answer = await http.GetStringAsync($"http://127.0.0.1:{challengePort}/.well-known/acme-challenge/tok123");
            status = !rejectChallenge && answer == $"tok123.{thumbprint}" ? "valid" : "invalid";
            return Results.Json(new { status });
        });
        app.MapPost("/finalize", async (HttpContext c) =>
        {
            var csr = CertificateRequest.LoadSigningRequest(Decode((await ReadAsync(c)).GetProperty("csr").GetString()!),
                HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
            using var leaf = csr.Create(authority, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(90), [9, 9]);
            certificate = leaf.ExportCertificatePem() + "\n" + authority.ExportCertificatePem();
            return Results.Json(Order(c));
        });
        app.MapPost("/certificate", async (HttpContext c) => { await ReadAsync(c); return Results.Text(certificate, "application/pem-certificate-chain"); });

        await app.StartAsync();
        return app;
    }

    private static Task<TestServer> ServerAsync(int port) => TestServer.StartAsync(o =>
    {
        o.Hostname = "mail.example.test";
        o.Acme = new() { AgreeToTerms = true, Email = "admin@example.test", Names = ["mail.example.test"], HttpPort = port };
    });

    [Fact]
    public async Task ObtainsAndInstallsACertificate()
    {
        var port = FreePort();
        await using var authority = await AuthorityAsync(port, rejectChallenge: false);
        await using var server = await ServerAsync(port);
        server.Options.Acme.DirectoryUrl = authority.Urls.First() + "/directory";
        var service = server.App.Services.GetRequiredService<AcmeService>();
        Assert.True(service.NeedsCertificate()); // still self-signed

        await service.RequestAsync(CancellationToken.None);

        var certificates = server.App.Services.GetRequiredService<RJLP.MailServer.CertificateProvider>();
        Assert.Equal(_authorityName, certificates.Leaf.Issuer);
        Assert.False(service.NeedsCertificate());
        Assert.Contains("server-certificate.pfx", File.ReadAllText(server.Options.ConfigFile));
    }

    [Fact]
    public async Task ReportsWhyValidationFailedAndKeepsTheOldCertificate()
    {
        var port = FreePort();
        await using var authority = await AuthorityAsync(port, rejectChallenge: true);
        await using var server = await ServerAsync(port);
        server.Options.Acme.DirectoryUrl = authority.Urls.First() + "/directory";
        var service = server.App.Services.GetRequiredService<AcmeService>();

        var error = await Assert.ThrowsAsync<AcmeException>(() => service.RequestAsync(CancellationToken.None));
        Assert.Contains("wrong response", error.Message);
        Assert.Contains("wrong response", service.LastError);
        var leaf = server.App.Services.GetRequiredService<RJLP.MailServer.CertificateProvider>().Leaf;
        Assert.Equal(leaf.Subject, leaf.Issuer);
    }

    [Fact]
    public async Task RefusesWithoutAcceptedTermsOrPublicNames()
    {
        await using var server = await ServerAsync(FreePort());
        var service = server.App.Services.GetRequiredService<AcmeService>();
        server.Options.Acme.Names = ["localhost"];
        await Assert.ThrowsAsync<AcmeException>(() => service.RequestAsync(CancellationToken.None));
        server.Options.Acme.AgreeToTerms = false;
        await Assert.ThrowsAsync<AcmeException>(() => service.RequestAsync(CancellationToken.None));
    }
}
