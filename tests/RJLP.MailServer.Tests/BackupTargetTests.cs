using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Mail;
using Microsoft.Extensions.DependencyInjection;
using Dns = RJLP.MailServer.Mail.Dns;

namespace MailServerTests;

/// <summary>Sending backups to FTP and network shares, and checking the DNS records.</summary>
public sealed class BackupTargetTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Theory]
    [InlineData("none")]
    [InlineData("explicit")]
    public async Task UploadsOverFtpAndKeepsAsManyAsAskedFor(string security)
    {
        using var ftp = new FakeFtp();
        ftp.Files["rjlp-mail-full-20200101-000000.zip.enc"] = [1];
        ftp.Files["rjlp-mail-diff-20200102-000000-of-20200101-000000.zip.enc"] = [2];
        ftp.Files["holiday.jpg"] = [3];
        _server.Options.Backup.Passphrase = "a long passphrase";
        _server.Options.Backup.KeepFull = 1;
        _server.Options.Backup.Ftp = new FtpOptions
        {
            Host = "127.0.0.1", Port = ftp.Port, Security = security, User = "backup", Password = "secret", Folder = "/mail/backups",
            Fingerprint = ftp.Fingerprint
        };
        var service = _server.App.Services.GetRequiredService<BackupService>();

        var file = await service.CreateAsync(full: true);

        Assert.True(service.LastResult!.Ok, service.LastResult.Message + " | " + string.Join(" | ", ftp.Commands));
        Assert.Equal(["holiday.jpg", file.Name], ftp.Files.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(BackupService.Destination(_server.Options), file.Name)), ftp.Files[file.Name]);
        Assert.Contains("CWD backups", ftp.Commands);
        Assert.Equal(security == "explicit", ftp.Commands.Contains("PROT P"));
    }

    [Fact]
    public async Task RefusesAnUnknownCertificateAndSaysWhatItSaw()
    {
        using var ftp = new FakeFtp();
        var options = new FtpOptions { Host = "127.0.0.1", Port = ftp.Port, User = "backup", Password = "secret" };

        var refused = await Assert.ThrowsAsync<IOException>(() => RemoteCopy.ProbeFtpAsync(options, default));

        Assert.Contains(ftp.Fingerprint, refused.Message);
        Assert.DoesNotContain(ftp.Commands, c => c.StartsWith("PASS"));
    }

    [Fact]
    public async Task AFailedShareSignInIsReportedAndDoesNotStopTheOtherCopies()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ftp = new FakeFtp();
        _server.Options.Backup.Passphrase = "a long passphrase";
        _server.Options.Backup.CopyTo = @"\\127.0.0.1\as-no-such-share";
        _server.Options.Backup.CopyUser = "nobody-here";
        _server.Options.Backup.CopyPassword = "wrong";
        _server.Options.Backup.Ftp = new FtpOptions
        {
            Host = "127.0.0.1", Port = ftp.Port, Security = "none", User = "backup", Password = "secret"
        };
        var service = _server.App.Services.GetRequiredService<BackupService>();

        var file = await service.CreateAsync(full: true);

        Assert.False(service.LastResult!.Ok);
        Assert.Contains("as-no-such-share", service.LastResult.Message);
        Assert.True(ftp.Files.ContainsKey(file.Name));
    }

    [Fact]
    public async Task SaysWhenAnSftpServerCannotBeReached()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var options = new FtpOptions { Host = "127.0.0.1", Port = port, Security = "sftp", User = "backup", Password = "secret" };

        var failed = await Assert.ThrowsAsync<IOException>(() => RemoteCopy.ProbeFtpAsync(options, default));

        Assert.StartsWith("SFTP:", failed.Message);
    }

    private sealed class Records() : DnsLookup(new ServerOptions())
    {
        public override Task<List<string>> MxAsync(string name, CancellationToken ct) => Task.FromResult(new List<string> { "Mail.Example.test" });
        public override Task<List<string>> CnameAsync(string name, CancellationToken ct) =>
            Task.FromResult(name.StartsWith("autodiscover.") ? new List<string> { "mail.example.test" } : []);
        public override Task<List<IPAddress>> AddressesAsync(string name, AddressFamily family, CancellationToken ct) =>
            Task.FromResult(new List<IPAddress>());
        public override Task<List<(string Target, int Port)>> SrvAsync(string name, CancellationToken ct) =>
            Task.FromResult(new List<(string, int)> { ("mail.example.test", 993) });
        public override Task<List<string>> TxtAsync(string name, CancellationToken ct) => name.StartsWith("_dmarc.")
            ? throw new IOException("no answer") : Task.FromResult(new List<string> { "v=spf1 include:elsewhere -all" });
    }

    [Fact]
    public async Task MarksWhichDnsRecordsArePublished()
    {
        const string host = "mail.example.test";
        DnsRecord[] records =
        [
            new("example.test", "MX", $"10 {host}."), new("autodiscover.example.test", "CNAME", host + "."),
            new("autoconfig.example.test", "CNAME", host + "."), new("_imaps._tcp.example.test", "SRV", $"0 1 993 {host}."),
            new("_caldavs._tcp.example.test", "SRV", $"0 1 443 {host}."), new("example.test", "TXT", "v=spf1 mx -all"),
            new("_dmarc.example.test", "TXT", "v=DMARC1; p=quarantine")
        ];

        var result = await DnsRecordCheck.RunAsync(records, host, new Records(), default);

        Assert.Equal(["ok", "ok", "missing", "ok", "different", "ok", "unknown"], result.Select(r => r.Status).ToArray());
    }

    [Fact]
    public void ReadsTheNameAtTheEndOfARecord()
    {
        // One SRV answer whose target points back at the name in the question.
        byte[] answer =
        [
            0, 7, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0,
            4, (byte)'h', (byte)'o', (byte)'s', (byte)'t', 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0, 0, 33, 0, 1,
            0xC0, 12, 0, 33, 0, 1, 0, 0, 0, 60, 0, 8, 0, 0, 0, 1, 0x03, 0xE1, 0xC0, 12
        ];

        var record = Assert.Single(Dns.ParseNames(7, 33, 6, answer));

        Assert.Equal("host.test", record.Name);
        Assert.Equal(993, record.Head[4] << 8 | record.Head[5]);
    }
}

/// <summary>Enough of an FTP server, with explicit TLS, to receive backups.</summary>
internal sealed class FakeFtp : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;

    public FakeFtp()
    {
        using var key = RSA.Create(2048);
        using var made = new CertificateRequest("CN=nas", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows cannot serve TLS with a key that exists only in memory.
        _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        Fingerprint = Convert.ToHexString(SHA256.HashData(_certificate.RawData));
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Fingerprint { get; }
    public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files { get; } = new();
    public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync());
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private async Task<Stream> SecureAsync(Stream stream)
    {
        var secure = new SslStream(stream);
        await secure.AuthenticateAsServerAsync(_certificate);
        return secure;
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        Stream control = client.GetStream();
        var encrypted = false;
        TcpListener? passive = null;
        var from = "";
        Task Say(string line) => control.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n")).AsTask();
        async Task<string?> Hear()
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (await control.ReadAsync(one) > 0)
                if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                else line.Append((char)one[0]);
            return null;
        }
        async Task Transfer(Func<Stream, Task> move)
        {
            using var data = await passive!.AcceptTcpClientAsync();
            await Say("150 Here it comes");
            Stream stream = data.GetStream();
            if (encrypted) stream = await SecureAsync(stream);
            await using (stream)
            {
                await move(stream);
                if (stream is SslStream secure) await secure.ShutdownAsync();
            }
            data.Close();
            passive.Stop();
            await Say("226 Done");
        }
        try
        {
            await Say("220-Welcome\r\n220 Ready");
            while (await Hear() is { } line)
            {
                Commands.Enqueue(line);
                var (verb, argument) = line.Split(' ', 2) is [var v, var a] ? (v, a) : (line, "");
                switch (verb)
                {
                    case "AUTH": await Say("234 Go ahead"); control = await SecureAsync(control); break;
                    case "USER": await Say("331 Password?"); break;
                    case "PASS": await Say(argument == "secret" ? "230 Hello" : "530 No"); break;
                    case "PBSZ" or "TYPE": await Say("200 Fine"); break;
                    case "PROT": encrypted = true; await Say("200 Fine"); break;
                    case "CWD": await Say("250 There"); break;
                    case "EPSV":
                        passive = new TcpListener(IPAddress.Loopback, 0);
                        passive.Start();
                        await Say($"229 Entering (|||{((IPEndPoint)passive.LocalEndpoint).Port}|)");
                        break;
                    case "STOR":
                        await Transfer(async stream =>
                        {
                            var received = new MemoryStream();
                            await stream.CopyToAsync(received);
                            Files[argument] = received.ToArray();
                        });
                        break;
                    case "RETR": await Transfer(stream => stream.WriteAsync(Files[argument]).AsTask()); break;
                    case "NLST":
                        await Transfer(stream => stream.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Files.Keys.Select(k => k + "\r\n")))).AsTask());
                        break;
                    case "DELE": await Say(Files.TryRemove(argument, out var gone) ? "250 Gone" : "550 No such file"); break;
                    case "RNFR": from = argument; await Say("350 To what?"); break;
                    case "RNTO": Files.TryRemove(from, out var moved); Files[argument] = moved!; await Say("250 Renamed"); break;
                    default: await Say("502 No"); break;
                }
            }
        }
        catch (Exception ex) { Commands.Enqueue("FAKE " + ex); }
        finally { passive?.Stop(); }
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
    }
}
