using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Pop3;

/// <summary>
/// POP3 (RFC 1939), for programs and equipment that only collect mail. It offers the Inbox and nothing else.
/// Both ports are off until set. Port 110 requires STLS before signing in; port 995 is TLS from the start.
/// A message the program deletes goes to Deleted Items, so a program set to remove what it has collected
/// does not destroy the only copy.
/// </summary>
public sealed class Pop3Server(ServerOptions options, MailStore store, Authenticator auth, CertificateProvider certificates,
    Sites.SiteHost sites, ILogger<Pop3Server> log) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private SemaphoreSlim _slots = new(1);

    /// <summary>The STLS port actually listening, or 0.</summary>
    public int Port { get; private set; }
    /// <summary>The TLS port actually listening, or 0.</summary>
    public int TlsPort { get; private set; }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _slots = new SemaphoreSlim(options.Imap.MaxConnections);
        if (options.IsSite) return Task.CompletedTask;
        Port = Listen(options.Imap.Pop3Port, implicitTls: false);
        TlsPort = Listen(options.Imap.Pop3TlsPort, implicitTls: true);
        return Task.CompletedTask;
    }

    private int Listen(int port, bool implicitTls)
    {
        if (port == 0) return 0;
        var listener = new TcpListener(IPAddress.Parse(options.Imap.Address), Math.Max(port, 0));
        listener.Start();
        _listeners.Add(listener);
        log.LogInformation("POP3{Kind} listening on {Endpoint}", implicitTls ? " over TLS" : "", listener.LocalEndpoint);
        _ = AcceptAsync(listener, implicitTls);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task AcceptAsync(TcpListener listener, bool implicitTls)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException ex)
            {
                log.LogWarning("Accept failed: {Error}", ex.Message);
                continue;
            }
            if (!_slots.Wait(0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                try
                {
                    using (client) await new Session(this, client).RunAsync(implicitTls, _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                               or System.Security.Authentication.AuthenticationException)
                {
                    log.LogDebug("POP3 connection from {Address} ended: {Error}", remote, ex.Message);
                }
                catch (Exception ex) { log.LogError(ex, "POP3 session failed"); }
                finally { _slots.Release(); }
            });
        }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        foreach (var l in _listeners) l.Stop();
        return Task.CompletedTask;
    }

    private sealed class Session(Pop3Server server, TcpClient client)
    {
        // Replaced by the mailbox's own site once the name is known.
        private ServerOptions _options = server.Options;
        private MailStore _store = server.Store;
        private Authenticator _auth = server.Auth;

        private Stream _stream = client.GetStream();
        private readonly byte[] _buffer = new byte[4096];
        private int _start, _end, _errors;
        private bool _tls;
        private IPAddress _remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        private string? _name;
        private User? _user;
        private List<ImapMessage> _messages = [];
        private readonly HashSet<int> _deleted = [];

        private bool LoginAllowed => _tls || _options.Imap.AllowInsecureAuth;

        private async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var line = new MemoryStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await _stream.ReadAsync(_buffer, timeout.Token);
                    if (_end == 0) return null;
                }
                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                var stop = newline < 0 ? _end : newline;
                line.Write(_buffer, _start, stop - _start);
                _start = newline < 0 ? _end : newline + 1;
                if (line.Length > 2048) throw new IOException("Line too long.");
                if (newline >= 0) return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            }
        }

        private async Task WriteAsync(string line, CancellationToken ct) =>
            await _stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), ct);

        private async Task StartTlsAsync(CancellationToken ct)
        {
            var tls = new SslStream(_stream);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await tls.AuthenticateAsServerAsync((_, hello, _, _) => ValueTask.FromResult(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = server.Sites.Certificate(hello.ServerName, server.Certificates)
            }), null, timeout.Token);
            _stream = tls;
            _tls = true;
            _start = _end = 0; // nothing sent in the clear may be treated as part of the secure session
        }

        public async Task RunAsync(bool implicitTls, CancellationToken ct)
        {
            if (Mail.ProxyProtocol.Expected(_options.Security.TrustedProxies, _remote))
                _remote = await Mail.ProxyProtocol.ReadAsync(_stream, ct) ?? _remote;
            if (implicitTls) await StartTlsAsync(ct);
            await WriteAsync($"+OK {_options.Hostname} ready", ct);
            while (!ct.IsCancellationRequested && _errors < 10)
            {
                if (await ReadLineAsync(ct) is not { } line) return;
                var space = line.IndexOf(' ');
                var command = (space < 0 ? line : line[..space]).ToUpperInvariant();
                var argument = space < 0 ? "" : line[(space + 1)..];
                if (!await ExecuteAsync(command, argument, ct)) return;
                await _stream.FlushAsync(ct);
            }
        }

        private async Task<bool> ExecuteAsync(string command, string argument, CancellationToken ct)
        {
            Task Ok(string text = "") => WriteAsync(text.Length > 0 ? "+OK " + text : "+OK", ct);
            Task Error(string text)
            {
                _errors++;
                return WriteAsync("-ERR " + text, ct);
            }

            switch (command)
            {
                case "CAPA":
                    await Ok("Capabilities follow");
                    foreach (var line in new[] { "TOP", "UIDL", "RESP-CODES", "AUTH-RESP-CODE" }) await WriteAsync(line, ct);
                    if (!_tls) await WriteAsync("STLS", ct);
                    if (LoginAllowed)
                    {
                        await WriteAsync("USER", ct);
                        await WriteAsync("SASL PLAIN", ct);
                    }
                    await WriteAsync(".", ct);
                    return true;
                case "QUIT":
                    var removed = Commit();
                    await Ok(removed > 0 ? $"{removed} moved to Deleted Items" : "Goodbye");
                    await _stream.FlushAsync(ct);
                    return false;
                case "STLS" when !_tls && _user is null:
                    await Ok("Begin TLS");
                    await _stream.FlushAsync(ct);
                    await StartTlsAsync(ct);
                    return true;
                case "USER" or "PASS" or "AUTH" when _user is null:
                    if (!LoginAllowed) { await Error("Use STLS first"); return true; }
                    if (command == "USER")
                    {
                        _name = argument.Trim();
                        await Ok("Send the password");
                    }
                    else if (command == "PASS")
                    {
                        if (_name is null) await Error("Send the name first");
                        else await SignInAsync(_name, argument, ct);
                    }
                    else
                    {
                        var parts = argument.Split(' ', 2);
                        if (!parts[0].Equals("PLAIN", StringComparison.OrdinalIgnoreCase)) { await Error("Unsupported mechanism"); return true; }
                        var response = parts.Length > 1 ? parts[1] : null;
                        if (response is null)
                        {
                            await WriteAsync("+ ", ct);
                            await _stream.FlushAsync(ct);
                            response = await ReadLineAsync(ct) ?? "*";
                        }
                        var bytes = new byte[response.Length];
                        var given = Convert.TryFromBase64String(response, bytes, out var length)
                            ? Encoding.UTF8.GetString(bytes, 0, length).Split('\0') : [];
                        if (given.Length != 3) await Error("Bad response");
                        else await SignInAsync(given[1], given[2], ct);
                    }
                    return true;
            }

            if (_user is null) { await Error("Sign in first"); return true; }
            // A mailbox disabled or given a new password loses its open connections.
            if (_store.GetUser(_user.Id) is not { } current || !current.Allows(Protocol.Pop3) || current.PasswordHash != _user.PasswordHash) return false;

            var words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // The message a command names, unless it does not exist or is already marked for deletion.
            int Named() => words.Length > 0 && int.TryParse(words[0], out var n) && n >= 1 && n <= _messages.Count && !_deleted.Contains(n) ? n : 0;
            var standing = Enumerable.Range(1, _messages.Count).Where(n => !_deleted.Contains(n));

            switch (command)
            {
                case "NOOP":
                    await Ok();
                    break;
                case "STAT":
                    await Ok($"{standing.Count()} {standing.Sum(n => (long)_messages[n - 1].Size)}");
                    break;
                case "RSET":
                    _deleted.Clear();
                    await Ok();
                    break;
                case "LIST" or "UIDL":
                    string Entry(int n) => command == "LIST" ? $"{n} {_messages[n - 1].Size}" : $"{n} {_messages[n - 1].Id}";
                    if (words.Length > 0)
                    {
                        if (Named() is var one and > 0) await Ok(Entry(one));
                        else await Error("No such message");
                        break;
                    }
                    await Ok("List follows");
                    foreach (var n in standing) await WriteAsync(Entry(n), ct);
                    await WriteAsync(".", ct);
                    break;
                case "RETR" or "TOP":
                    var lines = 0;
                    if (command == "TOP" && (words.Length < 2 || !int.TryParse(words[1], out lines) || lines < 0)) { await Error("Say how many lines"); break; }
                    if (Named() is not (var number and > 0) || _store.GetRaw(_user.Id, _messages[number - 1].Id) is not { } raw)
                    {
                        await Error("No such message");
                        break;
                    }
                    await Ok("Message follows");
                    await SendAsync(raw, command == "TOP" ? lines : null, ct);
                    if (command == "RETR" && !_messages[number - 1].Read) _store.SetRead(_user.Id, _messages[number - 1].Id, true);
                    break;
                case "DELE":
                    if (Named() is var doomed and > 0)
                    {
                        _deleted.Add(doomed);
                        await Ok();
                    }
                    else await Error("No such message");
                    break;
                default:
                    await Error("Unknown command");
                    break;
            }
            return true;
        }

        private async Task SignInAsync(string name, string password, CancellationToken ct)
        {
            var site = server.Sites.ForAddress(name);
            (_options, _store, _auth) = (site.Options, site.Get<MailStore>(), site.Get<Authenticator>());
            _user = _auth.Authenticate(name, password, _remote, Protocol.Pop3);
            if (_user is null)
            {
                _errors += 4;
                await WriteAsync("-ERR [AUTH] Sign-in failed", ct);
                return;
            }
            _messages = _store.ImapMessages(_user.Id, _store.FolderOfType(_user.Id, FolderType.Inbox).Id);
            await WriteAsync($"+OK {_messages.Count} messages", ct);
        }

        // Deletions take effect only when the program says goodbye; a dropped connection changes nothing.
        private int Commit()
        {
            if (_user is null || _deleted.Count == 0) return 0;
            var bin = _store.FolderOfType(_user.Id, FolderType.Deleted).Id;
            return _deleted.Count(n => _store.MoveMessage(_user.Id, _messages[n - 1].Id, bin));
        }

        // Lines end in CRLF and a leading dot is doubled; TOP stops after that many lines of the body.
        private async Task SendAsync(byte[] raw, int? bodyLines, CancellationToken ct)
        {
            using var output = new MemoryStream(raw.Length + 1024);
            var body = false;
            var sent = 0;
            for (var at = 0; at < raw.Length;)
            {
                var newline = Array.IndexOf(raw, (byte)'\n', at);
                var stop = newline < 0 ? raw.Length : newline;
                var length = stop - at;
                if (length > 0 && raw[stop - 1] == '\r') length--;
                if (body && bodyLines is { } most && sent++ >= most) break;
                if (length > 0 && raw[at] == '.') output.WriteByte((byte)'.');
                output.Write(raw, at, length);
                output.Write("\r\n"u8);
                if (length == 0) body = true;
                at = stop + 1;
            }
            output.Write(".\r\n"u8);
            output.Position = 0;
            await output.CopyToAsync(_stream, ct);
        }
    }

    // What a session needs of the server.
    private ServerOptions Options => options;
    private MailStore Store => store;
    private Authenticator Auth => auth;
    private Sites.SiteHost Sites => sites;
    private CertificateProvider Certificates => certificates;
}
