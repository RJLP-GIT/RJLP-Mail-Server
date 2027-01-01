using System.Net;
using System.Net.Sockets;
using HttpStatusCode = System.Net.HttpStatusCode;
using System.Text;
using RJLP.MailServer.Mail;

namespace MailServerTests;

public sealed class ProxyProtocolTests
{
    private static byte[] Two(byte command, params byte[] address) =>
        [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A, (byte)(0x20 | command), 0x11, 0, (byte)address.Length, .. address];

    [Fact]
    public void ReadsBothVersions()
    {
        var one = "PROXY TCP4 203.0.113.7 10.0.0.1 5555 25\r\nEHLO x\r\n"u8.ToArray();
        Assert.Equal(one.Length - 8, ProxyProtocol.Parse(one, out var source));
        Assert.Equal("203.0.113.7:5555", source!.ToString());
        var two = Two(1, 203, 0, 113, 9, 10, 0, 0, 1, 0x15, 0xB3, 0, 25);
        Assert.Equal(two.Length, ProxyProtocol.Parse(two, out source));
        Assert.Equal("203.0.113.9:5555", source!.ToString());
        Assert.Equal(16, ProxyProtocol.Parse(Two(0), out source)); // the balancer's own health check
        Assert.Null(source);
        for (var i = 0; i < two.Length; i++) Assert.Equal(0, ProxyProtocol.Parse(two.AsSpan(0, i), out _));
    }

    [Theory]
    [InlineData("EHLO mail.example\r\n")]
    [InlineData("PROXY TCP4 nonsense 10.0.0.1 1 2\r\n")]
    [InlineData("PROXY TCP6 203.0.113.7 10.0.0.1 1 2\r\n")]
    public void RefusesWhatIsNotAHeader(string text) =>
        Assert.Throws<IOException>(() => ProxyProtocol.Parse(Encoding.ASCII.GetBytes(text), out _));

    [Fact]
    public void IsBelievedOnlyFromListedAddresses()
    {
        string[] proxies = ["10.0.0.0/28", "192.168.1.5"];
        Assert.True(ProxyProtocol.Expected(proxies, IPAddress.Parse("10.0.0.3")));
        Assert.True(ProxyProtocol.Expected(proxies, IPAddress.Parse("::ffff:192.168.1.5")));
        Assert.False(ProxyProtocol.Expected(proxies, IPAddress.Parse("10.0.1.3")));
        Assert.False(ProxyProtocol.Expected([], IPAddress.Loopback));
    }

    [Theory]
    [InlineData("203.0.113.7", HttpStatusCode.OK)]
    [InlineData("198.51.100.7", HttpStatusCode.Forbidden)]
    public async Task PasswordResetIsLimitedLikeWebmail(string visitor, HttpStatusCode expected)
    {
        var server = await TestServer.StartAsync(o =>
        {
            o.Security.TrustedProxies = ["127.0.0.1"];
            o.Security.PasswordReset = true;
            o.Security.WebmailNetworks = ["203.0.113.0/24"];
        });
        try
        {
            var handler = new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                ConnectCallback = async (context, cancel) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancel);
                    await socket.SendAsync(Encoding.ASCII.GetBytes($"PROXY TCP4 {visitor} 127.0.0.1 5555 443\r\n"), cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
            };
            using var client = new HttpClient(handler) { BaseAddress = server.Https };
            using var reply = await client.GetAsync("/reset");
            Assert.Equal(expected, reply.StatusCode);
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    public async Task MailAndWebPortsTakeTheHeaderFromAProxy()
    {
        var server = await TestServer.StartAsync(o => o.Security.TrustedProxies = ["127.0.0.1"]);
        try
        {
            using var smtp = new TcpClient();
            await smtp.ConnectAsync(IPAddress.Loopback, server.Smtp.Port);
            await smtp.GetStream().WriteAsync("PROXY TCP4 203.0.113.7 127.0.0.1 5555 25\r\n"u8.ToArray());
            using var reader = new StreamReader(smtp.GetStream(), Encoding.Latin1);
            Assert.StartsWith("220 ", await reader.ReadLineAsync(new CancellationTokenSource(10_000).Token));

            var handler = new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                ConnectCallback = async (context, cancel) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancel);
                    await socket.SendAsync("PROXY TCP4 203.0.113.7 127.0.0.1 5555 443\r\n"u8.ToArray(), cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
            };
            using var client = new HttpClient(handler) { BaseAddress = server.Https };
            using var reply = await client.GetAsync("/mail/");
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        }
        finally { await server.DisposeAsync(); }
    }
}
