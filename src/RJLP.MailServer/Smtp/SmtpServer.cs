using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Smtp;

/// <summary>
/// SMTP receiver. Port 25 accepts mail for local users only (never relays); the submission port
/// requires authentication and may send anywhere.
/// </summary>
public sealed class SmtpServer(ServerOptions options, MailStore store, Delivery delivery, Authenticator auth,
    CertificateProvider certificates, InboundFilter filter, Gatekeeper gatekeeper, Sites.SiteHost sites, Replication.Replicator replica, ILogger<SmtpServer> log) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private SemaphoreSlim _slots = new(1);

    /// <summary>The inbound port actually listening, or 0.</summary>
    public int Port { get; private set; }
    /// <summary>The submission port actually listening, or 0.</summary>
    public int SubmissionPort { get; private set; }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _slots = new SemaphoreSlim(options.Smtp.MaxConnections);
        // A further site listens through the first, which hands it the connections that are its own.
        if (options.IsSite) return Task.CompletedTask;
        Port = Listen(options.Smtp.Port, submission: false);
        SubmissionPort = Listen(options.Smtp.SubmissionPort, submission: true);
        return Task.CompletedTask;
    }

    /// <summary>Port 0 disables a listener; a negative port picks a free one (used by tests).</summary>
    private int Listen(int port, bool submission)
    {
        if (port == 0) return 0;
        var listener = new TcpListener(IPAddress.Parse(options.Smtp.Address), Math.Max(port, 0));
        listener.Start();
        _listeners.Add(listener);
        log.LogInformation("SMTP {Kind} listening on {Endpoint}", submission ? "submission" : "inbound", listener.LocalEndpoint);
        _ = AcceptAsync(listener, submission);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task AcceptAsync(TcpListener listener, bool submission)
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
                var kind = submission ? "submission" : "inbound";
                log.LogDebug("SMTP {Kind} connection from {Address}", kind, remote);
                try
                {
                    using (client) await new Session(this, client, submission).RunAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                               or System.Security.Authentication.AuthenticationException)
                {
                    log.LogDebug("SMTP {Kind} connection from {Address} ended: {Error}", kind, remote, ex.Message);
                }
                catch (Exception ex) { log.LogError(ex, "SMTP session failed"); }
                finally
                {
                    log.LogDebug("SMTP {Kind} connection from {Address} closed", kind, remote);
                    _slots.Release();
                }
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

    private sealed class Session(SmtpServer server, TcpClient client, bool submission)
    {
        private const int MaxLine = 4096, MaxRecipients = 100;
        // The first site's receiver took the connection; "server" becomes another site's once it is known whose it is.
        private readonly SmtpServer _listener = server;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

        private Stream _stream = client.GetStream();
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _start, _end;
        private bool _tls;
        private string? _helo;
        private User? _user;
        private string? _sender;
        private readonly List<string> _recipients = [];
        // What each recipient's sender asked to be told (RFC 3461).
        private readonly Dictionary<string, Mail.Notify> _notify = new(StringComparer.OrdinalIgnoreCase);
        private int _errors;

        private IPAddress _remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        private ServerOptions Options => server.Options;

        private bool AuthAllowed => submission && (_tls || Options.Smtp.AllowInsecureAuth);

        public async Task RunAsync(CancellationToken ct)
        {
            if (Mail.ProxyProtocol.Expected(Options.Security.TrustedProxies, _remote))
                _remote = await Mail.ProxyProtocol.ReadAsync(_stream, ct) ?? _remote;
            if (server.Store.IpRule(_remote) == false)
            {
                await ReplyAsync("554 5.7.1 Connections from this address are not accepted", ct);
                return;
            }
            await ReplyAsync($"220 {Options.Hostname} ESMTP ready", ct);
            while (!ct.IsCancellationRequested && _errors < 10)
            {
                var line = await ReadLineAsync(MaxLine, ct);
                if (line is null) return;
                if (line.Value.BareNewline)
                {
                    await ReplyAsync("500 5.5.2 Lines must end with CRLF", ct);
                    return;
                }
                if (line.Value.TooLong)
                {
                    await ReplyAsync("500 5.5.6 Line too long", ct);
                    return;
                }
                var text = Encoding.UTF8.GetString(line.Value.Data);
                var space = text.IndexOf(' ');
                var verb = (space < 0 ? text : text[..space]).ToUpperInvariant();
                var arg = space < 0 ? "" : text[(space + 1)..].Trim();
                _verb = verb.Length <= 10 && verb.All(char.IsAsciiLetter) ? verb : "(unknown)";

                switch (verb)
                {
                    case "EHLO" or "HELO":
                        if (arg.Length == 0) { await ErrorAsync("501 5.5.4 Domain required", ct); break; }
                        _helo = new string(arg.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '[' or ']' or ':').Take(255).ToArray());
                        Reset();
                        if (verb == "HELO") { await ReplyAsync($"250 {Options.Hostname}", ct); break; }
                        var extensions = new List<string> { Options.Hostname, $"SIZE {Options.MaxMessageBytes}", "8BITMIME", "SMTPUTF8", "ENHANCEDSTATUSCODES", "DSN" };
                        if (!_tls) extensions.Add("STARTTLS");
                        if (AuthAllowed && _user is null) extensions.Add("AUTH PLAIN LOGIN");
                        await ReplyAsync(string.Join("\r\n", extensions.Select((e, i) => (i == extensions.Count - 1 ? "250 " : "250-") + e)), ct);
                        break;
                    case "STARTTLS":
                        if (_tls) { await ErrorAsync("503 5.5.1 TLS already active", ct); break; }
                        await ReplyAsync("220 2.0.0 Ready to start TLS", ct);
                        var ssl = new SslStream(_stream, false);
                        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            handshake.CancelAfter(TimeSpan.FromSeconds(30));
                            try
                            {
                                await ssl.AuthenticateAsServerAsync((_, hello, _, _) => ValueTask.FromResult(new SslServerAuthenticationOptions
                                {
                                    ServerCertificateContext = _listener.Sites.Certificate(hello.ServerName, _listener.Certificates)
                                }), null, handshake.Token);
                            }
                            catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException or OperationCanceledException)
                            {
                                server.Log.LogWarning("SMTP TLS handshake with {Address} failed: {Error}", _remote, ex.InnerException?.Message ?? ex.Message);
                                throw;
                            }
                        }
                        server.Log.LogDebug("SMTP TLS with {Address}: {Protocol}, {Cipher}", _remote, ssl.SslProtocol, ssl.NegotiatedCipherSuite);
                        _stream = ssl;
                        _tls = true;
                        _start = _end = 0; // discard anything pipelined in cleartext
                        _helo = null;
                        _user = null;
                        Reset();
                        break;
                    case "AUTH":
                        await AuthAsync(arg, ct);
                        break;
                    case "MAIL":
                        await MailAsync(arg, ct);
                        break;
                    case "RCPT":
                        await RecipientAsync(arg, ct);
                        break;
                    case "DATA":
                        if (_recipients.Count == 0) { await ErrorAsync("503 5.5.1 Need RCPT first", ct); break; }
                        if (!await DataAsync(ct)) return;
                        break;
                    case "RSET":
                        Reset();
                        await ReplyAsync("250 2.0.0 OK", ct);
                        break;
                    case "NOOP":
                        await ReplyAsync("250 2.0.0 OK", ct);
                        break;
                    case "QUIT":
                        await ReplyAsync("221 2.0.0 Bye", ct);
                        return;
                    default:
                        await ErrorAsync("502 5.5.2 Command not recognized", ct);
                        break;
                }
            }
        }

        private void Reset()
        {
            if (_user is null) server = _listener;
            _sender = null;
            _recipients.Clear();
            _notify.Clear();
        }

        private async Task AuthAsync(string arg, CancellationToken ct)
        {
            if (!AuthAllowed) { await ErrorAsync("538 5.7.11 Encryption required", ct); return; }
            if (_user is not null) { await ErrorAsync("503 5.5.1 Already authenticated", ct); return; }
            var parts = arg.Split(' ', 2);
            string login, password;
            try
            {
                if (parts[0].Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
                {
                    var blob = parts.Length > 1 ? parts[1] : await ChallengeAsync("", ct);
                    var fields = Encoding.UTF8.GetString(Convert.FromBase64String(blob)).Split('\0');
                    if (fields.Length != 3) throw new FormatException();
                    (login, password) = (fields[1], fields[2]);
                }
                else if (parts[0].Equals("LOGIN", StringComparison.OrdinalIgnoreCase))
                {
                    var first = parts.Length > 1 ? parts[1] : await ChallengeAsync("VXNlcm5hbWU6", ct);
                    login = Encoding.UTF8.GetString(Convert.FromBase64String(first));
                    password = Encoding.UTF8.GetString(Convert.FromBase64String(await ChallengeAsync("UGFzc3dvcmQ6", ct)));
                }
                else { await ErrorAsync("504 5.5.4 Unknown mechanism", ct); return; }
            }
            catch (FormatException) { await ErrorAsync("501 5.5.2 Invalid response", ct); return; }

            server = _listener.For(login);
            _user = server.Auth.Authenticate(login, password, _remote, Protocol.Smtp);
            if (_user is null)
            {
                server = _listener;
                await Task.Delay(1000, ct);
                await ErrorAsync("535 5.7.8 Authentication failed", ct);
            }
            else await ReplyAsync("235 2.7.0 Authenticated", ct);
        }

        private async Task<string> ChallengeAsync(string prompt, CancellationToken ct)
        {
            await ReplyAsync("334 " + prompt, ct);
            var line = await ReadLineAsync(MaxLine, ct) ?? throw new IOException("Connection closed during AUTH");
            return Encoding.ASCII.GetString(line.Data);
        }

        /// <summary>Extracts the address from "FROM:&lt;a@b&gt; PARAMS".</summary>
        private static bool TryParsePath(string arg, string prefix, out string address, out string parameters)
        {
            address = parameters = "";
            if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var rest = arg[prefix.Length..].TrimStart();
            var close = rest.IndexOf('>');
            if (!rest.StartsWith('<') || close < 0) return false;
            address = rest[1..close];
            parameters = rest[(close + 1)..].Trim();
            var colon = address.StartsWith('@') ? address.IndexOf(':') : -1; // obsolete source route
            if (colon >= 0) address = address[(colon + 1)..];
            return address.Length <= 320 && !address.Any(c => char.IsControl(c) || c is ' ' or '<' or '>');
        }

        private async Task MailAsync(string arg, CancellationToken ct)
        {
            if (_helo is null) { await ErrorAsync("503 5.5.1 Say EHLO first", ct); return; }
            if (submission && _user is null) { await ErrorAsync("530 5.7.0 Authentication required", ct); return; }
            if (!TryParsePath(arg, "FROM:", out var address, out var parameters))
            {
                await ErrorAsync("501 5.5.4 Syntax: MAIL FROM:<address>", ct);
                return;
            }
            var size = parameters.Split(' ').FirstOrDefault(p => p.StartsWith("SIZE=", StringComparison.OrdinalIgnoreCase));
            if (size is not null && long.TryParse(size[5..], out var declared) && declared > Options.MaxMessageBytes)
            {
                await ErrorAsync("552 5.3.4 Message too large", ct);
                return;
            }
            if (submission && !server.Store.CanSendAs(_user!.Id, address))
            {
                await ErrorAsync("553 5.7.1 Sender address is not yours", ct);
                return;
            }
            // Said before the message is sent, to save sending it for nothing.
            if (!server.Replica.CanAccept)
            {
                await ReplyAsync("451 4.3.0 Not taking mail at the moment, try again later", ct);
                return;
            }
            Reset();
            _sender = address;
            await ReplyAsync("250 2.1.0 OK", ct);
        }

        // The envelope sender is not what the reader sees. From, and Sender if there is one, must also be addresses
        // the signed-in person may send from.
        private bool MayClaim(byte[] raw)
        {
            try
            {
                using var message = MimeKit.MimeMessage.Load(new MemoryStream(raw));
                // A second From header could be the one a reader's program shows.
                if (message.Headers.Count(h => h.Id == MimeKit.HeaderId.From) != 1 ||
                    message.Headers.Count(h => h.Id == MimeKit.HeaderId.Sender) > 1) return false;
                var from = message.From.Mailboxes.ToList();
                if (from.Count == 0 || from.Count != message.From.Count) return false;
                var claimed = from.Select(m => m.Address);
                if (message.Sender is { } sender) claimed = claimed.Append(sender.Address);
                return claimed.All(a => server.Store.CanSendAs(_user!.Id, a));
            }
            catch (FormatException) { return false; }
        }

        // Mail written for a mailbox one may only send on behalf of is marked with the writer's own name.
        private byte[] OnBehalf(byte[] raw)
        {
            try
            {
                using var message = Eas.EmailData.Parse(raw);
                var addresses = message.From.Mailboxes.Select(m => m.Address).Append(_sender!);
                return addresses.Any(a => server.Store.FindRecipient(a) is { } owner && server.Store.OnlyOnBehalf(_user!.Id, owner.Id))
                    ? Mail.Notices.OnBehalf(raw, _user!) : raw;
            }
            catch (FormatException) { return raw; }
        }

        private async Task RecipientAsync(string arg, CancellationToken ct)
        {
            if (_sender is null) { await ErrorAsync("503 5.5.1 Need MAIL first", ct); return; }
            if (!TryParsePath(arg, "TO:", out var address, out var parameters) || !address.Contains('@') || address.StartsWith('@') || address.EndsWith('@'))
            {
                await ErrorAsync("501 5.5.4 Syntax: RCPT TO:<address>", ct);
                return;
            }
            if (_recipients.Count >= MaxRecipients) { await ErrorAsync("452 4.5.3 Too many recipients", ct); return; }
            // Incoming mail goes to the recipient's site. One delivery serves one site: the rest are asked for again.
            if (_user is null && _listener.For(address) is var target && target != server)
            {
                if (_recipients.Count > 0) { await ReplyAsync("452 4.5.3 Send this recipient separately", ct); return; }
                if (target.Store.IpRule(_remote) == false) { await ErrorAsync("554 5.7.1 Connections from this address are not accepted", ct); return; }
                server = target;
            }
            var mailbox = server.Delivery.Mailbox(address);
            if (mailbox is not null && server.Store.IsOverQuota(mailbox))
            {
                await ErrorAsync("452 4.2.2 Mailbox is full", ct);
                return;
            }
            var list = mailbox is null ? server.Store.FindGroup(address) : null;
            if (list is not null && !server.Delivery.MayPost(list, _user))
            {
                await ErrorAsync("550 5.7.1 You are not allowed to post to this list", ct);
                return;
            }
            var local = mailbox is not null || list is not null;
            if (!local && server.Delivery.IsLocalDomain(Mail.Delivery.DomainOf(address)))
            {
                await ErrorAsync("550 5.1.1 No such user", ct);
                return;
            }
            if (!local && !submission) { await ErrorAsync("550 5.7.1 Relaying denied", ct); return; }
            // Mail from other servers only: our own people, signed in, are never turned away by these.
            if (!submission && _user is null && await server.Gatekeeper.CheckAsync(_remote, _sender, address, ct) is { } refusal)
            {
                await ReplyAsync(refusal, ct);
                return;
            }
            if (Asked(parameters) is not { } asked)
            {
                await ErrorAsync("501 5.5.4 NOTIFY is NEVER, or any of SUCCESS, FAILURE and DELAY", ct);
                return;
            }
            _recipients.Add(address);
            if (asked != Mail.Notify.Default) _notify[address] = asked;
            await ReplyAsync("250 2.1.5 OK", ct);
        }

        private static Mail.Notify? Asked(string parameters)
        {
            var given = parameters.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(p => p.StartsWith("NOTIFY=", StringComparison.OrdinalIgnoreCase));
            var asked = Mail.Notify.Default;
            foreach (var word in given?[7..].Split(',') ?? [])
            {
                var one = word.ToUpperInvariant() switch
                {
                    "NEVER" => Mail.Notify.Never, "SUCCESS" => Mail.Notify.Success,
                    "FAILURE" => Mail.Notify.Failure, "DELAY" => Mail.Notify.Delay, _ => Mail.Notify.Default
                };
                if (one == Mail.Notify.Default) return null;
                asked |= one;
            }
            return asked.HasFlag(Mail.Notify.Never) && asked != Mail.Notify.Never ? null : asked;
        }

        private async Task<bool> DataAsync(CancellationToken ct)
        {
            await ReplyAsync("354 End data with <CR><LF>.<CR><LF>", ct);
            var protocol = _tls ? (_user is null ? "ESMTPS" : "ESMTPSA") : (_user is null ? "ESMTP" : "ESMTPA");
            var data = new MemoryStream();
            data.Write(Encoding.ASCII.GetBytes(
                $"Received: from {_helo} ([{_remote}])\r\n\tby {Options.Hostname} with {protocol};\r\n\t{DateTimeOffset.UtcNow:ddd, dd MMM yyyy HH:mm:ss} +0000\r\n"));
            var tooLarge = false;
            var invalid = false;
            while (true)
            {
                var line = await ReadLineAsync(MaxLine * 16, ct);
                if (line is null) return false;
                var (bytes, bare, truncated) = line.Value;
                // Only CRLF.CRLF ends the message; bare CR/LF is rejected to prevent SMTP smuggling.
                if (!bare && !truncated && bytes is [(byte)'.']) break;
                invalid |= bare || truncated;
                var offset = bytes.Length > 0 && bytes[0] == '.' ? 1 : 0;
                if (data.Length + bytes.Length > Options.MaxMessageBytes) tooLarge = true;
                if (tooLarge || invalid) continue;
                data.Write(bytes, offset, bytes.Length - offset);
                data.Write("\r\n"u8);
            }
            if (tooLarge) await ReplyAsync("552 5.3.4 Message too large", ct);
            else if (invalid) await ReplyAsync("554 5.6.0 Message has bare line endings or over-long lines", ct);
            else
            {
                try
                {
                    var raw = data.ToArray();
                    var junk = false;
                    string? refusal = null;
                    TraceOrigin.From(_remote);
                    if (_user is null) (raw, junk, refusal) = await server.Filter.ScreenAsync(_remote, _helo ?? "", _sender!, _recipients, raw, ct);
                    if (_user is null)
                    {
                        // The server's own lists: a blocked sender is turned away, an allowed one is not filtered as spam.
                        var rule = server.Store.SenderRule(0, _sender!);
                        if (rule == false) refusal = "550 5.7.1 This sender is blocked here";
                        else if (rule == true) junk = false;
                    }
                    if (_user is not null && !MayClaim(raw)) refusal = "550 5.7.1 The From address is not yours";
                    else if (_user is not null) raw = OnBehalf(raw);
                    Mail.DeliveryRequest.Wanted = _notify.Count > 0 ? _notify : null;
                    if (refusal is null) server.Delivery.Route(_sender!, _recipients, _user is null ? raw : server.Delivery.Sign(_user, raw), _user, junk);
                    else
                        foreach (var recipient in _recipients)
                            server.Store.Trace(_sender!, recipient, Mail.Delivery.Describe(raw), "refused", refusal,
                                server.Delivery.Direction(recipient, _user is not null));
                    server.Log.Log(refusal is null ? LogLevel.Debug : LogLevel.Information,
                        "SMTP message from <{Sender}> for {Count} recipient(s) from {Address}: {Result}",
                        _sender, _recipients.Count, _remote, refusal ?? "accepted");
                    // "Accepted" means the standby has it too; otherwise the sender keeps it and tries again.
                    if (refusal is null && !await server.Replica.CommittedAsync()) refusal = "451 4.3.0 The message could not be stored safely, try again later";
                    await ReplyAsync(refusal ?? "250 2.0.0 Message accepted", ct);
                }
                catch (Mail.VirusFoundException ex)
                {
                    await ReplyAsync($"550 5.7.1 Message refused, virus found: {ServerHost.Printable(ex.Virus)}", ct);
                }
                catch (Mail.NotScannedException ex)
                {
                    await ReplyAsync(ex.TooLarge ? "552 5.3.4 Message too large to be checked for viruses"
                        : "451 4.7.1 The virus scanner is not available, try again later", ct);
                }
                catch (Replication.StandbyUnavailableException)
                {
                    await ReplyAsync("451 4.3.0 Not taking mail at the moment, try again later", ct);
                }
                catch (Mail.SendLimitException)
                {
                    await ReplyAsync("451 4.7.1 Sending limit reached, try again later", ct);
                }
                catch (SqliteException ex)
                {
                    server.Log.LogError(ex, "Could not store message");
                    await ReplyAsync("451 4.3.0 Temporary storage failure", ct);
                }
            }
            Reset();
            return true;
        }

        private async Task ErrorAsync(string reply, CancellationToken ct)
        {
            _errors++;
            await ReplyAsync(reply, ct);
        }

        private string _verb = "(greeting)";

        private async Task ReplyAsync(string reply, CancellationToken ct)
        {
            // Sign-in prompts are left out. Refusals to signed-in programs matter enough to show without Debug;
            // other mail servers probing this one would make far too much noise for that.
            if (!reply.StartsWith("334", StringComparison.Ordinal))
                server.Log.Log(submission && reply[0] is '4' or '5' ? LogLevel.Information : LogLevel.Debug,
                    "SMTP {Address} {User} {Command} -> {Reply}", _remote, _user?.Email ?? "(not signed in)", _verb,
                    ServerHost.Printable(reply.Split('\r')[0]));
            await _stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\r\n"), ct);
            await _stream.FlushAsync(ct);
        }

        private readonly record struct Line(byte[] Data, bool BareNewline, bool TooLong);

        /// <summary>Reads up to CRLF. Returns null when the peer closes the connection.</summary>
        private async Task<Line?> ReadLineAsync(int max, CancellationToken ct)
        {
            var line = new MemoryStream();
            bool bare = false, tooLong = false, pendingCr = false;
            var overflow = 0;
            while (true)
            {
                if (_start == _end)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(IdleTimeout);
                    _end = await _stream.ReadAsync(_buffer, idle.Token);
                    _start = 0;
                    if (_end == 0) return null;
                }
                var b = _buffer[_start++];
                if (pendingCr)
                {
                    if (b == '\n') return new Line(line.ToArray(), bare, tooLong);
                    bare = true;
                    pendingCr = false;
                }
                if (b == '\r') { pendingCr = true; continue; }
                if (b == '\n') bare = true;
                if (line.Length < max) line.WriteByte(b);
                else if (++overflow > max) throw new IOException("Line flood");
                else tooLong = true;
            }
        }
    }

    private ServerOptions Options => options;
    private InboundFilter Filter => filter;
    private MailStore Store => store;
    private Sites.SiteHost Sites => sites;

    // The receiver of the site an address belongs to.
    private SmtpServer For(string address) => sites.ForAddress(address).Get<SmtpServer>();
    private Gatekeeper Gatekeeper => gatekeeper;
    private Delivery Delivery => delivery;
    private Replication.Replicator Replica => replica;
    private Authenticator Auth => auth;
    private CertificateProvider Certificates => certificates;
    private ILogger Log => log;
}
