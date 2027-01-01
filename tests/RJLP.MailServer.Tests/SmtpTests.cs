using System.Net;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace MailServerTests;

public sealed class SmtpTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private static MimeMessage Mime(string from, string to) =>
        MimeMessage.Load(new MemoryStream(TestServer.Message("SMTP", from: from, to: to)));

    private async Task<SmtpClient> ConnectAsync(int port)
    {
        var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.StartTls);
        return client;
    }

    private int Count(string user) =>
        _server.Store.Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox)).Count;

    [Fact]
    public async Task AcceptsMailForLocalUsersAndAliases()
    {
        _server.Store.AddAlias("sales@example.test", _server.User("bob").Id);
        using var client = await ConnectAsync(_server.Smtp.Port);
        await client.SendAsync(Mime("carol@remote.test", "alice@example.test"));
        await client.SendAsync(Mime("carol@remote.test", "sales@example.test"));
        Assert.Equal(1, Count("alice"));
        Assert.Equal(1, Count("bob"));
    }

    [Theory]
    [InlineData("victim@elsewhere.test")]
    [InlineData("nobody@example.test")]
    public async Task DoesNotRelayOrAcceptUnknownUsers(string recipient)
    {
        using var client = await ConnectAsync(_server.Smtp.Port);
        await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(Mime("carol@remote.test", recipient)));
    }

    [Fact]
    public async Task SubmissionRequiresAuthenticationAndOwnSender()
    {
        using var client = await ConnectAsync(_server.Smtp.SubmissionPort);
        await Assert.ThrowsAnyAsync<Exception>(() => client.SendAsync(Mime("alice@example.test", "bob@example.test")));
        if (!client.IsConnected) await client.ConnectAsync("127.0.0.1", _server.Smtp.SubmissionPort, SecureSocketOptions.StartTls);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(Mime("bob@example.test", "bob@example.test")));
        await client.SendAsync(Mime("alice@example.test", "bob@example.test"));
        await client.SendAsync(Mime("alice@example.test", "friend@elsewhere.test"));
        Assert.Equal(1, Count("bob"));
        Assert.Contains(_server.Store.QueueSummary(), q => q.Recipient == "friend@elsewhere.test");
    }

    private async Task<string> TalkAsync(string script)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.Smtp.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(script));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task BareLineFeedCannotSmuggleASecondMessage()
    {
        var replies = await TalkAsync("EHLO x\r\nMAIL FROM:<c@remote.test>\r\nRCPT TO:<alice@example.test>\r\nDATA\r\n" +
            "Subject: a\r\n\r\nbody\n.\nMAIL FROM:<evil@remote.test>\r\nRCPT TO:<bob@example.test>\r\nDATA\r\nx\r\n.\r\nQUIT\r\n");
        Assert.Contains("554 5.6.0", replies);
        Assert.Equal(0, Count("alice"));
        Assert.Equal(0, Count("bob"));
    }

    [Fact]
    public async Task OffersNoAuthenticationWithoutTls()
    {
        var replies = await TalkAsync("EHLO x\r\nQUIT\r\n");
        Assert.Contains("STARTTLS", replies);
        Assert.DoesNotContain("AUTH", replies);
    }

    [Fact]
    public async Task RelaysQueuedMailThroughSmartHostAndBouncesRefusals()
    {
        using var smartHost = new TcpListener(IPAddress.Loopback, 0);
        smartHost.Start();
        var relayed = new List<string>();
        var relay = Task.Run(async () =>
        {
            for (var connection = 0; connection < 2; connection++)
            {
                using var tcp = await smartHost.AcceptTcpClientAsync();
                using var reader = new StreamReader(tcp.GetStream(), Encoding.Latin1);
                using var writer = new StreamWriter(tcp.GetStream(), Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 fake");
                var data = false;
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (data)
                    {
                        if (line != ".") continue;
                        data = false;
                        await writer.WriteLineAsync("250 ok");
                    }
                    else if (line.StartsWith("RCPT", StringComparison.Ordinal) && line.Contains("refused@"))
                        await writer.WriteLineAsync("550 no");
                    else if (line.StartsWith("DATA", StringComparison.Ordinal)) { data = true; await writer.WriteLineAsync("354 go"); }
                    else if (line.StartsWith("QUIT", StringComparison.Ordinal)) { await writer.WriteLineAsync("221 bye"); break; }
                    else
                    {
                        if (line.StartsWith("RCPT", StringComparison.Ordinal)) relayed.Add(line);
                        await writer.WriteLineAsync("250 ok");
                    }
                }
            }
        });
        _server.Options.Outbound.SmartHost = "127.0.0.1";
        _server.Options.Outbound.SmartHostPort = ((IPEndPoint)smartHost.LocalEndpoint).Port;

        _server.Store.Enqueue("alice@example.test", "ok@elsewhere.test", TestServer.Message("out"));
        _server.Store.Enqueue("alice@example.test", "refused@elsewhere.test", TestServer.Message("out"));

        for (var i = 0; i < 200 && (_server.Store.QueueSummary().Count > 0 || Count("alice") == 0); i++) await Task.Delay(100);
        Assert.Empty(_server.Store.QueueSummary());
        Assert.Contains(relayed, l => l.Contains("ok@elsewhere.test"));
        var bounce = _server.Store.Messages(_server.User("alice").Id, _server.Folder("alice", FolderType.Inbox)).Single();
        Assert.Equal("Undeliverable message", bounce.Subject);
    }
}
