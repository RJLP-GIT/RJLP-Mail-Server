using System.Net;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailServerTests;

/// <summary>What the log says about connections, for working out why a mail program cannot connect.</summary>
public sealed class ConnectionLogTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        Log.Level = LogLevel.Debug;
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private LogBuffer Log => _server.App.Services.GetRequiredService<LogBuffer>();

    private async Task<string> LoggedAsync(string expected)
    {
        for (var i = 0; ; i++)
        {
            var all = string.Join('\n', Log.Recent().Select(e => $"{e.Level} {e.Source} {e.Message}"));
            if (all.Contains(expected) || i == 100) return all;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task RecordsAutodiscoverRequestsAndUnknownAddresses()
    {
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        { BaseAddress = _server.Https };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Probe/1.0");
        await client.PostAsync("/autodiscover/autodiscover.xml", new StringContent(
            "<Autodiscover><Request><EMailAddress>alice@example.test</EMailAddress><AcceptableResponseSchema>" +
            RJLP.MailServer.ClientSetup.OutlookSchema + "</AcceptableResponseSchema></Request></Autodiscover>", Encoding.UTF8, "text/xml"));
        await client.GetAsync("/nothing/here?secret=1");

        var log = await LoggedAsync("/nothing/here");
        Assert.Contains("Autodiscover for alice@example.test", log);
        Assert.Contains("Outlook (IMAP) settings: asked to sign in (401)", log);
        Assert.Matches("GET https://[^ ]+/nothing/here from .* \\(Probe/1.0\\) -> 404", log);
        Assert.DoesNotContain("secret=1", log);
    }

    [Fact]
    public async Task RecordsImapAndSmtpStepsAndFailedHandshakesWithoutPasswords()
    {
        var port = _server.App.Services.GetRequiredService<RJLP.MailServer.Imap.ImapServer>().Port;
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.Latin1);
            await reader.ReadLineAsync();
            await stream.WriteAsync("a1 LOGIN alice@example.test hunter2-secret\r\n"u8.ToArray());
            await reader.ReadLineAsync();
        }
        var log = await LoggedAsync("LOGIN ->");
        Assert.Contains("IMAP connection from 127.0.0.1", log);
        Assert.Contains("LOGIN -> NO [PRIVACYREQUIRED]", log);
        Assert.DoesNotContain("hunter2-secret", log);

        // Something that is not TLS where TLS is expected.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, _server.Https.Port);
            await client.GetStream().WriteAsync("hello, not TLS\r\n\r\n"u8.ToArray());
            await client.GetStream().ReadAsync(new byte[64]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Contains("HttpsConnectionMiddleware", await LoggedAsync("HttpsConnectionMiddleware"));
    }
}
