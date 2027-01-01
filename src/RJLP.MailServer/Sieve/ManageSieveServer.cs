using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Sieve;

/// <summary>
/// ManageSieve (RFC 5804): lets a mail program such as Thunderbird edit the rules. There is one script per
/// mailbox, which is its rules; the same ones webmail shows.
/// </summary>
public sealed class ManageSieveServer(ServerOptions options, MailStore store, Authenticator auth, CertificateProvider certificates,
    Sites.SiteHost sites, ILogger<ManageSieveServer> log) : IHostedService
{
    private const int MostScript = 128 * 1024;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(50);
    private TcpListener? _listener;

    /// <summary>The port actually listening, or 0.</summary>
    public int Port { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Sieve.Port == 0 || options.IsSite) return Task.CompletedTask;
        _listener = new TcpListener(IPAddress.Parse(options.Imap.Address), Math.Max(options.Sieve.Port, 0));
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        log.LogInformation("ManageSieve listening on {Endpoint}", _listener.LocalEndpoint);
        _ = AcceptAsync(_listener);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        _listener?.Stop();
        return Task.CompletedTask;
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (!_slots.Wait(0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using (client) await new Session(this, client).RunAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or FormatException
                                               or System.Security.Authentication.AuthenticationException)
                {
                    log.LogDebug("ManageSieve connection ended: {Error}", ex.Message);
                }
                catch (Exception ex) { log.LogError(ex, "ManageSieve session failed"); }
                finally { _slots.Release(); }
            });
        }
    }

    private sealed class Session(ManageSieveServer server, TcpClient client)
    {
        private readonly ManageSieveServer _listener = server;
        private IPAddress _remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        private Stream _stream = client.GetStream();
        private readonly byte[] _buffer = new byte[4096];
        private int _start, _end, _errors;
        private bool _tls;
        private User? _user;

        private bool LoginAllowed => _tls || server.Options.Imap.AllowInsecureAuth;

        public async Task RunAsync(CancellationToken stop)
        {
            if (Mail.ProxyProtocol.Expected(server.Options.Security.TrustedProxies, _remote))
                _remote = await Mail.ProxyProtocol.ReadAsync(_stream, stop) ?? _remote;
            await CapabilitiesAsync("ready", stop);
            while (_errors < 10)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(TimeSpan.FromMinutes(5));
                if (await ReadCommandAsync(idle.Token) is not { } command || command.Count == 0) return;
                if (!await ExecuteAsync(command[0].ToUpperInvariant(), command[1..], idle.Token)) return;
            }
        }

        private Task SendAsync(string text, CancellationToken ct) =>
            _stream.WriteAsync(Encoding.UTF8.GetBytes(text + "\r\n"), ct).AsTask();

        private static string Quote(string s) =>
            "\"" + new string(s.Where(c => !char.IsControl(c)).ToArray()).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private async Task CapabilitiesAsync(string greeting, CancellationToken ct)
        {
            await SendAsync("\"IMPLEMENTATION\" \"RJLP-Mail Server\"", ct);
            await SendAsync($"\"SIEVE\" \"{SieveScript.Extensions}\"", ct);
            await SendAsync($"\"SASL\" \"{(LoginAllowed && _user is null ? "PLAIN" : "")}\"", ct);
            if (!_tls) await SendAsync("\"STARTTLS\"", ct);
            await SendAsync("\"VERSION\" \"1.0\"", ct);
            await SendAsync($"OK {Quote(greeting)}", ct);
        }

        private async Task<bool> ExecuteAsync(string name, List<string> args, CancellationToken ct)
        {
            Task Ok(string text = "Done") => SendAsync($"OK {Quote(text)}", ct);
            Task No(string text) { _errors++; return SendAsync($"NO {Quote(text)}", ct); }

            switch (name)
            {
                case "CAPABILITY": await CapabilitiesAsync("Done", ct); return true;
                case "NOOP": await Ok(); return true;
                case "LOGOUT": await Ok("Bye"); return false;
                case "STARTTLS" when !_tls && _user is null:
                    await Ok("Begin TLS");
                    var tls = new SslStream(_stream);
                    await tls.AuthenticateAsServerAsync((_, hello, _, _) => ValueTask.FromResult(new SslServerAuthenticationOptions
                        {
                            ServerCertificateContext = _listener.Sites.Certificate(hello.ServerName, _listener.Certificates)
                        }), null, ct);
                    _stream = tls;
                    _tls = true;
                    _start = _end = 0; // nothing sent in the clear may be treated as part of the secure session
                    await CapabilitiesAsync("TLS started", ct);
                    return true;
                case "AUTHENTICATE" when _user is null:
                    if (!LoginAllowed) { await No("Use STARTTLS first"); return true; }
                    if (args.Count == 0 || !args[0].Equals("PLAIN", StringComparison.OrdinalIgnoreCase)) { await No("Use PLAIN"); return true; }
                    var response = args.Count > 1 ? args[1] : null;
                    if (response is null)
                    {
                        await SendAsync("\"\"", ct);
                        response = (await ReadCommandAsync(ct))?.FirstOrDefault() ?? "*";
                    }
                    var parts = Encoding.UTF8.GetString(Convert.FromBase64String(response)).Split('\0');
                    if (parts.Length == 3) server = _listener.For(parts[1]);
                    _user = parts.Length == 3 ? server.Auth.Authenticate(parts[1], parts[2], _remote, Protocol.Imap, "ManageSieve") : null;
                    if (_user is null) { _errors += 2; await No("Sign-in failed"); }
                    else await Ok("Signed in");
                    return true;
            }

            if (_user is null) { await No("Sign in first"); return true; }
            // A mailbox disabled or given a new password loses its open connections.
            if (server.Store.GetUser(_user.Id) is not { Enabled: true } now || now.PasswordHash != _user.PasswordHash) return false;
            var key = "sieve.name:" + _user.Id;
            var kept = server.Store.GetMeta(key);
            var rules = MailRules.Load(server.Store, _user.Id);
            var script = kept ?? (rules.Count > 0 ? "rules" : null);

            switch (name)
            {
                case "LISTSCRIPTS":
                    if (script is not null) await SendAsync($"{Quote(script)} ACTIVE", ct);
                    await Ok();
                    return true;
                case "GETSCRIPT" when args.Count == 1:
                    if (args[0] != script) { await No("There is no such script"); return true; }
                    var text = SieveScript.Write(rules, PathOf);
                    await SendAsync($"{{{Encoding.UTF8.GetByteCount(text)}}}\r\n{text}", ct);
                    await Ok();
                    return true;
                case "PUTSCRIPT" when args.Count == 2:
                case "CHECKSCRIPT" when args.Count == 1:
                    var put = name == "PUTSCRIPT";
                    if (put && script is not null && args[0] != script)
                    {
                        await No($"A mailbox has one script, its rules. Change \"{script}\".");
                        return true;
                    }
                    if (put && (args[0].Length is 0 or > 128 || args[0].Any(char.IsControl))) { await No("That name is not allowed"); return true; }
                    try
                    {
                        var read = SieveScript.Read(args[^1], FolderOf);
                        if (read.Count > 50) throw new FormatException("At most 50 rules.");
                        if (put)
                        {
                            MailRules.Save(server.Store, _user.Id, read);
                            server.Store.SetMeta(key, args[0]);
                        }
                        await Ok();
                    }
                    catch (Exception ex) when (ex is FormatException or ArgumentException) { await No(ex.Message); }
                    return true;
                case "SETACTIVE" when args.Count == 1:
                    await (args[0] == script ? Ok() : No("The rules are always active. Disable single rules in the script or in webmail."));
                    return true;
                case "RENAMESCRIPT" when args.Count == 2:
                    if (args[0] != script || args[1].Length is 0 or > 128 || args[1].Any(char.IsControl)) await No("That cannot be renamed");
                    else
                    {
                        server.Store.SetMeta(key, args[1]);
                        await Ok();
                    }
                    return true;
                case "DELETESCRIPT": await No("The active script cannot be deleted. Save an empty one instead."); return true;
                case "HAVESPACE" when args.Count == 2:
                    await (long.TryParse(args[1], out var size) && size <= MostScript ? Ok() : No("Too large"));
                    return true;
                default: await No("Unknown command"); return true;
            }
        }

        // The owner's own mail folders, written as "Parent/Child".
        private string? PathOf(long folderId)
        {
            var folders = server.Store.Folders(_user!.Id).ToDictionary(f => f.Id);
            var names = new List<string>();
            for (var id = folderId; names.Count < 20 && folders.TryGetValue(id, out var folder); id = folder.ParentId)
                names.Insert(0, folder.Name);
            return names.Count > 0 ? string.Join('/', names) : null;
        }

        private long? FolderOf(string path) => server.Store.Folders(_user!.Id)
            .Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail)
            .FirstOrDefault(f => string.Equals(PathOf(f.Id), path, StringComparison.OrdinalIgnoreCase))?.Id;

        private async Task<int> ByteAsync(CancellationToken ct)
        {
            if (_start >= _end)
            {
                _start = 0;
                _end = await _stream.ReadAsync(_buffer, ct);
                if (_end == 0) return -1;
            }
            return _buffer[_start++];
        }

        // A command: words and strings up to the end of a line. A string may be quoted or a counted literal.
        private async Task<List<string>?> ReadCommandAsync(CancellationToken ct)
        {
            var words = new List<string>();
            var word = new MemoryStream();
            var quoted = false;
            var total = 0;
            var most = _user is null ? 8 * 1024 : MostScript + 8 * 1024;
            void End()
            {
                if (word.Length > 0) words.Add(Encoding.UTF8.GetString(word.ToArray()));
                word.SetLength(0);
            }
            while (true)
            {
                var b = await ByteAsync(ct);
                if (b < 0 || ++total > most) return null;
                if (quoted)
                {
                    if (b == '\\') b = await ByteAsync(ct);
                    else if (b == '"')
                    {
                        words.Add(Encoding.UTF8.GetString(word.ToArray()));
                        word.SetLength(0);
                        quoted = false;
                        continue;
                    }
                    if (b < 0 || b is '\r' or '\n') return null;
                    word.WriteByte((byte)b);
                }
                else if (b == '"') quoted = true;
                else if (b == ' ') End();
                else if (b == '\n')
                {
                    End();
                    return words;
                }
                else if (b == '{' && word.Length == 0)
                {
                    var count = new StringBuilder();
                    for (var d = await ByteAsync(ct); d >= 0 && d != '\n'; d = await ByteAsync(ct))
                        if (char.IsAsciiDigit((char)d)) count.Append((char)d);
                        else if (d is not ('+' or '}' or '\r') || count.Length > 9) return null;
                    if (!int.TryParse(count.ToString(), out var length) || length > most - total) return null;
                    var literal = new byte[length];
                    for (var i = 0; i < length; i++)
                    {
                        var next = await ByteAsync(ct);
                        if (next < 0) return null;
                        literal[i] = (byte)next;
                    }
                    total += length;
                    words.Add(Encoding.UTF8.GetString(literal));
                }
                else if (b != '\r') word.WriteByte((byte)b);
            }
        }
    }

    private ServerOptions Options => options;
    private MailStore Store => store;
    private Authenticator Auth => auth;
    private CertificateProvider Certificates => certificates;
    private Sites.SiteHost Sites => sites;
    private ManageSieveServer For(string address) => sites.ForAddress(address).Get<ManageSieveServer>();
}
