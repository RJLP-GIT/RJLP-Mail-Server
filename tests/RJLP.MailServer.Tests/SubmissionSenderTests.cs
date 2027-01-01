using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace MailServerTests;

public sealed class SubmissionSenderTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    // Signed in as alice, with alice as the envelope sender whatever the message says.
    private async Task SendAsync(string headers)
    {
        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", _server.Smtp.SubmissionPort, SecureSocketOptions.StartTls);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        using var message = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(
            headers + "To: bob@example.test\r\nSubject: Hi\r\n\r\nHello\r\n")));
        await client.SendAsync(message, new MailboxAddress("", "alice@example.test"), [new MailboxAddress("", "bob@example.test")]);
    }

    private int Delivered => _server.Store.Messages(_server.User("bob").Id, _server.Folder("bob", FolderType.Inbox)).Count;

    [Theory]
    [InlineData("From: bob@example.test\r\n")]
    [InlineData("From: \"The boss\" <ceo@elsewhere.test>\r\n")]
    [InlineData("From: alice@example.test, bob@example.test\r\n")]
    [InlineData("From: alice@example.test\r\nFrom: bob@example.test\r\n")]
    [InlineData("From: alice@example.test\r\nSender: bob@example.test\r\n")]
    public async Task SomeoneElsesAddressInTheHeadersIsRefused(string headers)
    {
        await Assert.ThrowsAsync<SmtpCommandException>(() => SendAsync(headers));
        Assert.Equal(0, Delivered);
    }

    [Fact]
    public async Task OnesOwnAddressAndASharedOneAreAccepted()
    {
        await SendAsync("From: Alice <alice@example.test>\r\n");
        _server.Store.SaveShare(_server.User("bob").Id, _server.User("alice").Id, null, Access.None, Access.None, Access.None, sendAs: true);
        await SendAsync("From: bob@example.test\r\n");
        Assert.Equal(2, Delivered);
    }
}
