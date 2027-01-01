using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace MailServerTests;

internal sealed class FakeDns() : DnsLookup(new ServerOptions())
{
    public Dictionary<string, string> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override Task<List<string>> TxtAsync(string name, CancellationToken ct) =>
        Task.FromResult(Txt.TryGetValue(name, out var value) ? new List<string> { value } : []);
    public override Task<List<IPAddress>> AddressesAsync(string name, AddressFamily family, CancellationToken ct) =>
        Task.FromResult(Hosts.TryGetValue(name, out var value) && IPAddress.Parse(value).AddressFamily == family
            ? new List<IPAddress> { IPAddress.Parse(value) } : []);
    public override Task<List<string>> MxAsync(string name, CancellationToken ct) => Task.FromResult(new List<string> { "mx." + name });
}

/// <summary>SPF, DKIM, DMARC and the spam filter.</summary>
public sealed class FilteringTests
{
    private static readonly IPAddress Sender = IPAddress.Parse("192.0.2.10");

    [Theory]
    [InlineData("v=spf1 ip4:192.0.2.0/24 -all", CheckResult.Pass)]
    [InlineData("v=spf1 ip4:198.51.100.1 -all", CheckResult.Fail)]
    [InlineData("v=spf1 a:host.test ~all", CheckResult.Pass)]
    [InlineData("v=spf1 mx/24 -all", CheckResult.Pass)]
    [InlineData("v=spf1 include:other.test -all", CheckResult.Pass)]
    [InlineData("v=spf1 redirect=other.test", CheckResult.Pass)]
    [InlineData("v=spf1 include:sender.test -all", CheckResult.PermError)] // a loop stops at the lookup limit
    public async Task EvaluatesSpf(string record, CheckResult expected)
    {
        var dns = new FakeDns
        {
            Txt = { ["sender.test"] = record, ["other.test"] = "v=spf1 ip4:192.0.2.10 -all" },
            Hosts = { ["host.test"] = "192.0.2.10", ["mx.sender.test"] = "192.0.2.99" }
        };
        Assert.Equal(expected, await new SenderChecks(dns).SpfAsync(Sender, "sender.test", "a@sender.test", default));
    }

    private static byte[] Signed(FakeDns dns, string from)
    {
        using var rsa = RSA.Create(2048);
        var key = DotNetUtilities.GetRsaKeyPair(rsa.ExportParameters(true)).Private;
        dns.Txt["s._domainkey.sender.test"] = "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        using var message = MimeMessage.Load(new MemoryStream(TestServer.Message("Signed", from: from)));
        message.Prepare(EncodingConstraint.SevenBit);
        new DkimSigner(key, "sender.test", "s").Sign(message, [HeaderId.From, HeaderId.Subject]);
        using var ms = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task AppliesDmarcWithSpfOrDkim()
    {
        var dns = new FakeDns { Txt = { ["_dmarc.sender.test"] = "v=DMARC1; p=reject; sp=quarantine" } };
        var checks = new SenderChecks(dns);
        Task<SenderVerdict> Check(byte[] raw) => checks.CheckAsync(Sender, "relay.test", "bounce@elsewhere.test", raw, default);

        var signed = Signed(dns, "news@sender.test");
        var good = await Check(signed);
        Assert.Equal((CheckResult.Pass, CheckResult.Pass), (good.Dkim, good.Dmarc));

        var changed = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(signed).Replace("Hello", "Hallo"));
        var bad = await Check(changed);
        Assert.Equal((CheckResult.Fail, DmarcAction.Reject), (bad.Dkim, bad.Action));
        Assert.Equal(DmarcAction.Junk, (await Check(TestServer.Message("x", from: "a@sub.sender.test"))).Action);
        Assert.Equal(DmarcAction.Deliver, (await Check(TestServer.Message("x", from: "a@unprotected.test"))).Action);

        var options = new ServerOptions { Hostname = "mail.example.test" };
        var filter = new InboundFilter(options, checks, new ModuleControl(options), NullLogger<InboundFilter>.Instance);
        var forged = Encoding.ASCII.GetBytes("Authentication-Results: mail.example.test; dmarc=pass\r\n" + Encoding.ASCII.GetString(changed));
        var marked = await filter.ScreenAsync(Sender, "relay.test", "bounce@elsewhere.test", ["alice@example.test"], forged, default);
        Assert.True(marked.Junk);
        Assert.Null(marked.Refusal);
        var text = Encoding.ASCII.GetString(marked.Raw);
        Assert.Contains("dmarc=fail", text);
        Assert.DoesNotContain("dmarc=pass", text);

        options.Filtering.SenderChecks = SenderCheckMode.Enforce;
        var refused = await filter.ScreenAsync(Sender, "relay.test", "bounce@elsewhere.test", ["alice@example.test"], changed, default);
        Assert.StartsWith("550", refused.Refusal);
    }

    [Fact]
    public async Task ObeysTheSpamFilter()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        await using var scanner = builder.Build();
        // Answers as Spam Scanner does, going by who the message is from.
        scanner.MapPost("/scan", (HttpContext http) => http.Request.Query["from"].ToString().StartsWith("broken", StringComparison.Ordinal)
            ? Results.StatusCode(500)
            : Results.Json(new
            {
                isSpam = http.Request.Query["from"].ToString().StartsWith("spam", StringComparison.Ordinal),
                score = 12.25,
                tests = new[] { new { name = "BAYES_999" }, new { name = "DECEPTIVE_LINK" } }
            }));
        await scanner.StartAsync();
        var url = scanner.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        await using var server = await TestServer.StartAsync(o => (o.Filtering.SpamScannerUrl, o.Filtering.SenderChecks) = (url, SenderCheckMode.Off));

        using var smtp = new SmtpClient();
        await smtp.ConnectAsync("127.0.0.1", server.Smtp.Port, MailKit.Security.SecureSocketOptions.None);
        async Task SendAsync(string from)
        {
            using var message = MimeMessage.Load(new MemoryStream(TestServer.Message("From " + from, from: from)));
            await smtp.SendAsync(message);
        }
        await SendAsync("friend@remote.test");
        await SendAsync("spam@remote.test");
        // A scanner in trouble holds nothing up.
        await SendAsync("broken@remote.test");

        var alice = server.User("alice").Id;
        Assert.Equal(["From broken@remote.test", "From friend@remote.test"],
            server.Store.Messages(alice, server.Folder("alice", FolderType.Inbox)).Select(m => m.Subject).Order());
        var junk = server.Store.Folders(alice).Single(f => f.Name == "Junk Email").Id;
        Assert.Equal("From spam@remote.test", server.Store.Messages(alice, junk).Single().Subject);
    }
}
