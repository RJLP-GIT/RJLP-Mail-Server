using System.Net;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Admin;

namespace MailServerTests;

public sealed class SyslogTests
{
    private static readonly LogBuffer.Entry Line = new(new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc), "Warning", "Smtp",
        "refused a message", "a@example.test");

    [Fact]
    public async Task SendsOverUdp()
    {
        using var collector = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var forwarder = new SyslogForwarder();
        forwarder.Configure(new SyslogOptions { Host = "127.0.0.1", Port = ((IPEndPoint)collector.Client.LocalEndPoint!).Port }, "mail.test");
        forwarder.Send(Line);
        var got = await collector.ReceiveAsync(new CancellationTokenSource(10_000).Token);
        var text = Encoding.UTF8.GetString(got.Buffer);
        Assert.StartsWith("<132>1 2027-01-02T03:04:05.000Z mail.test rjlp-mail ", text);
        Assert.EndsWith(" Smtp - [a@example.test] refused a message", text);
    }

    [Fact]
    public async Task SendsOverTcpWithItsLengthFirst()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var forwarder = new SyslogForwarder();
        forwarder.Configure(new SyslogOptions { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Transport = "tcp" }, "mail.test");
        forwarder.Send(Line);
        using var client = await listener.AcceptTcpClientAsync(new CancellationTokenSource(10_000).Token);
        var expected = SyslogForwarder.Format(Line, "mail.test");
        var wanted = $"{expected.Length} {expected}";
        var buffer = new byte[wanted.Length];
        await client.GetStream().ReadExactlyAsync(buffer, new CancellationTokenSource(10_000).Token);
        Assert.Equal(wanted, Encoding.UTF8.GetString(buffer));
        listener.Stop();
    }
}
