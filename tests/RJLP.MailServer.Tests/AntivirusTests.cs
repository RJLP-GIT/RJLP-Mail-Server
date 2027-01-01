using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>Virus scanning, against a stand-in for clamd that reports anything holding the word VIRUSMARK.</summary>
public sealed class AntivirusTests : IAsyncLifetime
{
    private readonly TcpListener _clamd = new(IPAddress.Loopback, 0);
    private TestServer _server = null!;
    private int _limit = int.MaxValue;

    public async Task InitializeAsync()
    {
        _clamd.Start();
        _ = ServeAsync();
        _server = await TestServer.StartAsync(o =>
        {
            o.Antivirus.Enabled = true;
            o.Antivirus.Port = ((IPEndPoint)_clamd.LocalEndpoint).Port;
        });
    }

    public async Task DisposeAsync()
    {
        _clamd.Stop();
        await _server.DisposeAsync();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _clamd.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var command = new StringBuilder();
                for (int b; (b = stream.ReadByte()) > 0;) command.Append((char)b);
                var reply = "ClamAV stand-in";
                if (command.ToString() == "zINSTREAM")
                {
                    using var data = new MemoryStream();
                    var length = new byte[4];
                    while (true)
                    {
                        await stream.ReadExactlyAsync(length);
                        var size = BinaryPrimitives.ReadInt32BigEndian(length);
                        if (size == 0) break;
                        var chunk = new byte[size];
                        await stream.ReadExactlyAsync(chunk);
                        data.Write(chunk);
                    }
                    reply = data.Length > _limit ? "INSTREAM size limit exceeded. ERROR"
                        : Encoding.ASCII.GetString(data.ToArray()).Contains("VIRUSMARK") ? "stream: Test.Virus FOUND" : "stream: OK";
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\0"));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { }
    }

    private async Task<string> SendBySmtpAsync(string body)
    {
        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", _server.Smtp.Port, SecureSocketOptions.None);
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("carol@remote.test"));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        message.Subject = body;
        message.Body = new TextPart("plain") { Text = body };
        try
        {
            await client.SendAsync(message);
            return "250";
        }
        catch (SmtpCommandException ex) { return ((int)ex.StatusCode).ToString(); }
    }

    private int Inbox => _server.Store.Messages(_server.User("alice").Id, _server.Folder("alice", FolderType.Inbox)).Count;

    [Fact]
    public async Task RefusesInfectedMailAndKeepsCleanMail()
    {
        Assert.Equal("250", await SendBySmtpAsync("hello"));
        Assert.Equal("550", await SendBySmtpAsync("VIRUSMARK"));
        Assert.Equal(1, Inbox);
        Assert.Contains(_server.Store.SearchTrace(new TraceQuery(To: "alice"), 20), t => t.Outcome == "refused" && t.Detail.Contains("Test.Virus"));

        // Mail written here is checked too.
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        var alice = _server.User("alice");
        Assert.Throws<VirusFoundException>(() => delivery.Route(alice.Email, ["bob@example.test"], TestServer.Message("VIRUSMARK"), alice));
    }

    [Fact]
    public async Task HoldsBackWhatCannotBeCheckedUnlessToldToAccept()
    {
        _limit = 10;
        Assert.Equal("552", await SendBySmtpAsync("too big for the scanner"));
        _clamd.Stop();
        Assert.Equal("451", await SendBySmtpAsync("no scanner"));
        Assert.Equal(0, Inbox);
        _server.Options.Antivirus.AcceptUnscanned = true;
        Assert.Equal("250", await SendBySmtpAsync("no scanner"));
        Assert.Equal(1, Inbox);
    }
}
