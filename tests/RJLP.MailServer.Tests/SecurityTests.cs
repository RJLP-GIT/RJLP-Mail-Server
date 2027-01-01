using System.Net;
using System.Net.Http.Headers;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

public sealed class SecurityTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Authenticator Auth => _server.App.Services.GetRequiredService<Authenticator>();

    [Fact]
    public void SigningInDoesNotForgiveGuessesAtOtherMailboxes()
    {
        var address = IPAddress.Parse("203.0.113.5");
        for (var i = 0; i < _server.Options.Security.MaxAuthFailures; i++)
        {
            Assert.NotNull(Auth.Authenticate("alice@example.test", TestServer.Password, address, Protocol.Imap));
            Auth.Authenticate("bob@example.test", "wrong-password", address, Protocol.Imap);
        }
        Assert.True(Auth.IsLockedOut(address));
    }

    [Fact]
    public void OnesOwnTypingMistakesAreForgivenAndAnIpv6NetworkCountsAsOne()
    {
        var address = IPAddress.Parse("203.0.113.6");
        for (var i = 0; i < _server.Options.Security.MaxAuthFailures * 3; i++)
        {
            Auth.Authenticate("alice@example.test", "wrong-password", address, Protocol.Imap);
            Assert.NotNull(Auth.Authenticate("alice@example.test", TestServer.Password, address, Protocol.Imap));
        }
        for (var i = 0; i < _server.Options.Security.MaxAuthFailures; i++)
            Auth.Authenticate("bob@example.test", "wrong-password", IPAddress.Parse($"2001:db8:1:2::{i + 1:x}"), Protocol.Imap);
        Assert.True(Auth.IsLockedOut(IPAddress.Parse("2001:db8:1:2:ffff::1")));
        Assert.False(Auth.IsLockedOut(IPAddress.Parse("2001:db8:1:3::1")));
    }

    [Fact]
    public async Task AWebPageCannotUseARememberedPassword()
    {
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
            { BaseAddress = _server.Https };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("alice@example.test:" + TestServer.Password)));
        client.DefaultRequestHeaders.Add("Origin", "https://elsewhere.test");
        var response = await client.PostAsync("/Microsoft-Server-ActiveSync?Cmd=FolderSync&DeviceId=X1&DeviceType=Web",
            new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
