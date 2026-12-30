using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RJLP.MailServer.Backup;

/// <summary>
/// As much FTP as sending backups needs: sign in (with TLS unless told otherwise), upload, read back, list,
/// rename and delete, always in passive mode.
/// </summary>
internal sealed class FtpClient : IFileTransfer
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly FtpOptions _options;
    private readonly TcpClient _tcp = new();
    private Stream _control = Stream.Null;
    private string? _untrusted;

    private FtpClient(FtpOptions options) => _options = options;

    private bool Encrypted => _options.Security != "none";

    /// <summary>Connects, signs in and moves to the folder, making it if need be.</summary>
    public static async Task<FtpClient> ConnectAsync(FtpOptions options, CancellationToken stop)
    {
        var client = new FtpClient(options);
        try
        {
            await client.OpenAsync(stop);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task OpenAsync(CancellationToken stop)
    {
        using (var limit = Limit(stop))
        {
            try { await _tcp.ConnectAsync(_options.Host, _options.Port, limit.Token); }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !stop.IsCancellationRequested)
            {
                throw new IOException($"Could not connect to {_options.Host} on port {_options.Port}.");
            }
        }
        _control = _tcp.GetStream();
        if (_options.Security == "implicit") _control = await SecureAsync(_control, stop);
        Expect(await ReadReplyAsync(stop), "greeting", 220);
        if (_options.Security == "explicit")
        {
            Expect(await SendAsync("AUTH TLS", stop), "request for encryption", 234);
            _control = await SecureAsync(_control, stop);
        }
        var user = await SendAsync($"USER {_options.User}", stop);
        if (user.Code == 331) user = await SendAsync($"PASS {_options.Password}", stop);
        Expect(user, "sign-in", 230);
        if (Encrypted)
        {
            Expect(await SendAsync("PBSZ 0", stop), "encryption settings", 200);
            Expect(await SendAsync("PROT P", stop), "request to encrypt files", 200);
        }
        Expect(await SendAsync("TYPE I", stop), "binary mode", 200);

        if (_options.Folder.StartsWith('/')) Expect(await SendAsync("CWD /", stop), "folder /", 250);
        foreach (var part in _options.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if ((await SendAsync($"CWD {part}", stop)).Code == 250) continue;
            await SendAsync($"MKD {part}", stop);
            Expect(await SendAsync($"CWD {part}", stop), $"folder {part}", 250);
        }
    }

    private static CancellationTokenSource Limit(CancellationToken stop)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Patience);
        return limit;
    }

    private async Task<Stream> SecureAsync(Stream plain, CancellationToken stop)
    {
        var secure = new SslStream(plain);
        using var limit = Limit(stop);
        try
        {
            // The same options for every connection, so that file transfers can resume the first one's
            // TLS session, which many servers insist on.
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _options.Host,
                RemoteCertificateValidationCallback = Trusted
            }, limit.Token);
        }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            await secure.DisposeAsync();
            throw new IOException(_untrusted is null ? $"Encryption could not be set up: {ex.Message}"
                : "The FTP server's certificate is not trusted. If this is your own server, enter its fingerprint " +
                  $"in the FTP settings: {_untrusted}");
        }
        return secure;
    }

    private bool Trusted(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null) return false;
        var seen = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        var accepted = _options.Fingerprint.Replace(":", "").Replace(" ", "");
        if (seen.Equals(accepted, StringComparison.OrdinalIgnoreCase)) return true;
        _untrusted = seen;
        return false;
    }

    private async Task<(int Code, string Text)> SendAsync(string command, CancellationToken stop)
    {
        // A line break would smuggle in a second command.
        if (command.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new IOException("FTP names and passwords cannot contain line breaks.");
        using var limit = Limit(stop);
        await _control.WriteAsync(Encoding.UTF8.GetBytes(command + "\r\n"), limit.Token);
        await _control.FlushAsync(limit.Token);
        return await ReadReplyAsync(stop);
    }

    private async Task<string> ReadLineAsync(CancellationToken stop)
    {
        using var limit = Limit(stop);
        var line = new MemoryStream();
        var one = new byte[1];
        while (line.Length < 4096)
        {
            if (await _control.ReadAsync(one, limit.Token) == 0) throw new IOException("The FTP server closed the connection.");
            if (one[0] == '\n') return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            line.WriteByte(one[0]);
        }
        throw new IOException("The FTP server sent an overlong reply.");
    }

    // A reply is "123 text", or several lines from "123-" up to "123 ".
    private async Task<(int Code, string Text)> ReadReplyAsync(CancellationToken stop)
    {
        var first = await ReadLineAsync(stop);
        if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            throw new IOException("That does not look like an FTP server.");
        if (first.Length > 3 && first[3] == '-')
        {
            var last = first[..3] + " ";
            for (var i = 0; !(await ReadLineAsync(stop)).StartsWith(last, StringComparison.Ordinal); i++)
                if (i > 200) throw new IOException("The FTP server sent an endless reply.");
        }
        return (code, first);
    }

    private static void Expect((int Code, string Text) reply, string what, params int[] codes)
    {
        if (!codes.Contains(reply.Code)) throw new IOException($"The FTP server refused the {what}: {reply.Text}");
    }

    // Always to the address already connected to: what a server behind a router offers is often wrong.
    private async Task<int> PassivePortAsync(CancellationToken stop)
    {
        var reply = await SendAsync("EPSV", stop);
        if (reply.Code == 229)
        {
            var parts = reply.Text[(reply.Text.IndexOf('(') + 1)..].Split('|');
            if (parts.Length > 3 && int.TryParse(parts[3], out var port)) return port;
        }
        reply = await SendAsync("PASV", stop);
        Expect(reply, "passive mode", 227);
        var numbers = System.Text.RegularExpressions.Regex.Match(reply.Text, @"(\d+),(\d+),(\d+),(\d+),(\d+),(\d+)");
        return numbers.Success
            ? int.Parse(numbers.Groups[5].Value, CultureInfo.InvariantCulture) * 256 + int.Parse(numbers.Groups[6].Value, CultureInfo.InvariantCulture)
            : throw new IOException("The FTP server's passive mode reply could not be read.");
    }

    private async Task TransferAsync(string command, Func<Stream, CancellationToken, Task> move, CancellationToken stop)
    {
        var port = await PassivePortAsync(stop);
        using var data = new TcpClient();
        var address = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        using (var limit = Limit(stop)) await data.ConnectAsync(address, port, limit.Token);
        Expect(await SendAsync(command, stop), command.Split(' ')[0] + " command", 125, 150);
        Stream stream = data.GetStream();
        if (Encrypted) stream = await SecureAsync(stream, stop);
        await using (stream)
        {
            // The limit is on silence, not on how long a large backup takes.
            using var idle = Limit(stop);
            await move(stream, idle.Token);
            if (stream is SslStream secure) await secure.ShutdownAsync();
            await CloseAsync(data, stop);
        }
        Expect(await ReadReplyAsync(stop), "transfer", 226, 250);
    }

    // Closing with anything unread (TLS sends notes of its own) resets the connection, and the end of an upload
    // can be lost with it. So: say we are done, then read until the server says the same.
    private static async Task CloseAsync(TcpClient data, CancellationToken stop)
    {
        using var limit = Limit(stop);
        try
        {
            var incoming = data.GetStream(); // not to be had once shut down
            data.Client.Shutdown(SocketShutdown.Send);
            var rest = new byte[4096];
            while (await incoming.ReadAsync(rest, limit.Token) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException) { /* the server's reply tells how it went */ }
    }

    private static async Task PumpAsync(Stream from, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> to,
        CancellationToken stop)
    {
        using var idle = Limit(stop);
        var buffer = new byte[81920];
        for (int read; (read = await from.ReadAsync(buffer, idle.Token)) > 0; idle.CancelAfter(Patience))
        {
            idle.CancelAfter(Patience);
            await to(buffer.AsMemory(0, read), idle.Token);
        }
    }

    public Task UploadAsync(string name, Stream content, CancellationToken stop) =>
        TransferAsync($"STOR {name}", (stream, _) => PumpAsync(content, stream.WriteAsync, stop), stop);

    public async Task<byte[]> HashAsync(string name, CancellationToken stop)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await TransferAsync($"RETR {name}", (stream, _) => PumpAsync(stream, (chunk, _) =>
        {
            hash.AppendData(chunk.Span);
            return ValueTask.CompletedTask;
        }, stop), stop);
        return hash.GetHashAndReset();
    }

    public async Task<List<string>> ListAsync(CancellationToken stop)
    {
        var listing = new MemoryStream();
        await TransferAsync("NLST", (stream, _) => PumpAsync(stream, (chunk, token) =>
        {
            if (listing.Length > 4 * 1024 * 1024) throw new IOException("The FTP folder holds too many files.");
            return listing.WriteAsync(chunk, token);
        }, stop), stop);
        // Some servers give paths rather than names.
        return Encoding.UTF8.GetString(listing.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).Select(line => line[(line.LastIndexOf('/') + 1)..]).ToList();
    }

    public async Task RenameAsync(string from, string to, CancellationToken stop)
    {
        Expect(await SendAsync($"RNFR {from}", stop), "rename", 350);
        Expect(await SendAsync($"RNTO {to}", stop), "rename", 250);
    }

    /// <summary>Removes a file; says nothing if it was not there.</summary>
    public async Task TryDeleteAsync(string name, CancellationToken stop) => await SendAsync($"DELE {name}", stop);

    public async Task DeleteAsync(string name, CancellationToken stop) => Expect(await SendAsync($"DELE {name}", stop), "delete", 250);

    public void Dispose()
    {
        _control.Dispose();
        _tcp.Dispose();
    }
}
