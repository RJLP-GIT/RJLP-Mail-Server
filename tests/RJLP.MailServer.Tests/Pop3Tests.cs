using RJLP.MailServer.Pop3;
using RJLP.MailServer.Storage;
using MailKit.Net.Pop3;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>POP3, driven by MailKit as a real client would.</summary>
public sealed class Pop3Tests : IAsyncLifetime
{
    private TestServer _server = null!;
    private Pop3Server Pop => _server.App.Services.GetRequiredService<Pop3Server>();

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(o => (o.Imap.Pop3Port, o.Imap.Pop3TlsPort) = (-1, -1));
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<Pop3Client> ConnectAsync(bool implicitTls = true)
    {
        var client = new Pop3Client { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 20_000 };
        await client.ConnectAsync("127.0.0.1", implicitTls ? Pop.TlsPort : Pop.Port,
            implicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        return client;
    }

    [Fact]
    public async Task CollectsTheInboxAndKeepsWhatIsDeleted()
    {
        _server.Deliver("alice", TestServer.Message("First", ".a line that starts with a dot\n..and two\nend"));
        _server.Deliver("alice", TestServer.Message("Second", "pears"));
        var alice = _server.User("alice").Id;

        using (var dropped = await ConnectAsync())
        {
            await dropped.DeleteMessageAsync(0);
            await dropped.DisconnectAsync(false);    // no QUIT, so nothing happens
        }
        using (var client = await ConnectAsync(implicitTls: false))
        {
            Assert.Equal(2, client.Count);
            var first = await client.GetMessageAsync(0);
            Assert.Equal("First", first.Subject);
            Assert.Equal([".a line that starts with a dot", "..and two", "end"], first.TextBody!.TrimEnd().ReplaceLineEndings("\n").Split('\n'));
            Assert.Equal("Second", (await client.GetMessageHeadersAsync(1))[MimeKit.HeaderId.Subject]);
            Assert.Equal(2, (await client.GetMessageUidsAsync()).Distinct().Count());
            await client.DeleteMessageAsync(0);
            await client.DisconnectAsync(true);
        }
        Assert.Equal(["Second"], _server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox)).Select(m => m.Subject));
        Assert.Equal(["First"], _server.Store.Messages(alice, _server.Folder("alice", FolderType.Deleted)).Select(m => m.Subject));
    }

    [Fact]
    public async Task CanBeSwitchedOffForOneMailbox()
    {
        var alice = _server.User("alice");
        _server.Store.SetAccess(alice.Id, Protocol.Pop3, directory: false);
        await Assert.ThrowsAsync<AuthenticationException>(() => ConnectAsync());
    }
}
