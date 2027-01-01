using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Imap;

/// <summary>One IMAP connection.</summary>
internal sealed class ImapSession(ServerOptions options, MailStore store, Authenticator auth, CertificateProvider certificates,
    ChangeNotifier notifier, TcpClient client, ILogger log, Sites.SiteHost sites)
{
    // The connection arrived at the first site; what serves it is chosen by the address that signs in.
    private readonly CertificateProvider _shared = certificates;

    private void UseSiteOf(string login)
    {
        var site = sites.ForAddress(login);
        (options, store, auth, notifier) = (site.Options, site.Get<MailStore>(), site.Get<Authenticator>(), site.Get<ChangeNotifier>());
    }
    private const int MaxLine = 16 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(31);

    private Stream _stream = client.GetStream();
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start, _end;
    private bool _tls;
    private User? _user;
    private FolderView? _selected;
    private bool _readOnly;
    private List<ImapMessage> _messages = [];
    private int _errors;
    private IPAddress _remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;

    // Switched on by the client: change numbers are shown, and removals are told by message number (RFC 7162).
    private bool _condstore, _qresync;

    private bool LoginAllowed => _tls || options.Imap.AllowInsecureAuth;

    private string Capabilities => "IMAP4rev1 LITERAL+ SASL-IR IDLE UIDPLUS MOVE NAMESPACE ID UNSELECT CHILDREN SPECIAL-USE ENABLE CONDSTORE QRESYNC" +
                                   (_tls ? "" : " STARTTLS") + (LoginAllowed ? " AUTH=PLAIN" : " LOGINDISABLED");

    // ---- input and output ----

    private async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => await _stream.WriteAsync(data, ct);
    private Task WriteAsync(string line, CancellationToken ct)
    {
        LogReply(line);
        return WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), ct);
    }

    // The command being answered. Only its name is recorded: arguments can hold passwords and message text.
    private string? _tag, _command;

    private void LogReply(string line)
    {
        if (_tag is null || !line.StartsWith(_tag + " ", StringComparison.Ordinal)) return;
        var reply = line[(_tag.Length + 1)..];
        // A successful reply needs no detail; a refusal says why.
        if (reply.StartsWith("OK", StringComparison.Ordinal)) reply = "OK";
        log.LogDebug("IMAP {Address} {User} {Command} -> {Reply}", _remote, _user?.Email ?? "(not signed in)", _command,
            ServerHost.Printable(reply));
        _tag = null;
    }

    private async Task<int> FillAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IdleTimeout);
        _start = 0;
        _end = await _stream.ReadAsync(_buffer, timeout.Token);
        return _end;
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start == _end && await FillAsync(ct) == 0) return null;
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var stop = newline < 0 ? _end : newline;
            line.Write(_buffer, _start, stop - _start);
            _start = newline < 0 ? _end : newline + 1;
            if (line.Length > MaxLine) throw new IOException("Line too long.");
            if (newline >= 0) return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
        }
    }

    private async Task<byte[]> ReadBytesAsync(int count, CancellationToken ct)
    {
        var result = new byte[count];
        var done = 0;
        while (done < count)
        {
            if (_start == _end && await FillAsync(ct) == 0) throw new IOException("Connection closed.");
            var take = Math.Min(count - done, _end - _start);
            Array.Copy(_buffer, _start, result, done, take);
            _start += take;
            done += take;
        }
        return result;
    }

    /// <summary>Reads a whole command, including literals. Literal positions are marked with a NUL character.</summary>
    private async Task<(string Text, Queue<byte[]> Literals)?> ReadCommandAsync(CancellationToken ct)
    {
        var literals = new Queue<byte[]>();
        var text = new StringBuilder();
        long total = 0;
        while (true)
        {
            if (await ReadLineAsync(ct) is not { } line) return null;
            line = line.Replace("\0", "");
            var brace = line.EndsWith('}') ? line.LastIndexOf('{') : -1;
            var plus = brace >= 0 && line[^2] == '+';
            if (brace < 0 || !int.TryParse(line[(brace + 1)..^(plus ? 2 : 1)], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                text.Append(line);
                return (text.ToString(), literals);
            }
            // Before signing in there is nothing large to send.
            var limit = _user is null ? 1024 : options.MaxMessageBytes + 1024;
            total += size;
            if (size > limit || total > limit || literals.Count >= 32 || text.Length > MaxLine)
            {
                await WriteAsync($"{text.ToString().Split(' ')[0] switch { "" => line.Split(' ')[0], var tag => tag }} NO [TOOBIG] Too large", ct);
                if (plus) return null; // the data is already coming; the only safe thing is to disconnect
                text.Clear();
                literals.Clear();
                total = 0;
                continue;
            }
            text.Append(line[..brace]).Append('\0');
            if (!plus) await WriteAsync("+ Ready", ct);
            literals.Enqueue(await ReadBytesAsync(size, ct));
        }
    }

    private async Task StartTlsAsync(CancellationToken ct)
    {
        var tls = new SslStream(_stream);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await tls.AuthenticateAsServerAsync((_, hello, _, _) => ValueTask.FromResult(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = sites.Certificate(hello.ServerName, _shared)
            }), null, timeout.Token);
        }
        catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException or OperationCanceledException)
        {
            log.LogWarning("IMAP TLS handshake with {Address} failed: {Error}", _remote, ex.InnerException?.Message ?? ex.Message);
            throw;
        }
        log.LogDebug("IMAP TLS with {Address}: {Protocol}, {Cipher}", _remote, tls.SslProtocol, tls.NegotiatedCipherSuite);
        _stream = tls;
        _tls = true;
        _start = _end = 0; // nothing sent in the clear may be treated as part of the secure session
    }

    public async Task RunAsync(bool implicitTls, CancellationToken ct)
    {
        if (Mail.ProxyProtocol.Expected(options.Security.TrustedProxies, _remote))
            _remote = await Mail.ProxyProtocol.ReadAsync(_stream, ct) ?? _remote;
        if (implicitTls) await StartTlsAsync(ct);
        await WriteAsync($"* OK [CAPABILITY {Capabilities}] {options.Hostname} ready", ct);
        while (!ct.IsCancellationRequested && _errors < 20)
        {
            if (await ReadCommandAsync(ct) is not { } command) return;
            var space = command.Text.IndexOf(' ');
            var tag = space < 0 ? command.Text : command.Text[..space];
            if (tag.Length is 0 or > 64 || tag.Any(c => c is <= ' ' or '*' or '+' or '{' or '\0')) { await WriteAsync("* BAD Missing tag", ct); _errors++; continue; }
            try
            {
                var tokens = ImapSyntax.Tokenize(space < 0 ? "" : command.Text[(space + 1)..], command.Literals);
                if (tokens.Count == 0) throw new FormatException("Missing command.");
                var name = tokens[0].Upper;
                tokens.RemoveAt(0);
                (_tag, _command) = (tag, name.Length <= 20 && name.All(char.IsAsciiLetter) ? name : "(unknown)");
                if (!await ExecuteAsync(tag, name, tokens, ct)) return;
                await _stream.FlushAsync(ct);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or IndexOutOfRangeException)
            {
                _errors++;
                await WriteAsync($"{tag} BAD {(ex is FormatException ? ex.Message : "Invalid arguments")}", ct);
            }
        }
    }

    // ---- commands ----

    private async Task<bool> ExecuteAsync(string tag, string name, List<Token> args, CancellationToken ct)
    {
        Task Ok(string text = "") => WriteAsync($"{tag} OK {(text.Length > 0 ? text : name + " completed")}", ct);
        Task No(string text) => WriteAsync($"{tag} NO {text}", ct);

        switch (name)
        {
            case "CAPABILITY":
                await WriteAsync("* CAPABILITY " + Capabilities, ct);
                await Ok();
                return true;
            case "NOOP" or "CHECK":
                await RefreshAsync(ct);
                await Ok();
                return true;
            case "LOGOUT":
                await WriteAsync("* BYE Logging out", ct);
                await Ok();
                return false;
            case "ID":
                await WriteAsync("* ID (\"name\" \"RJLP-Mail Server\")", ct);
                await Ok();
                return true;
            case "STARTTLS" when !_tls && _user is null:
                await Ok("Begin TLS");
                await _stream.FlushAsync(ct);
                await StartTlsAsync(ct);
                return true;
            case "LOGIN" or "AUTHENTICATE" when _user is null:
                if (!LoginAllowed) { await No("[PRIVACYREQUIRED] Use STARTTLS first"); return true; }
                string login, password;
                if (name == "LOGIN") (login, password) = (args[0].Text, args[1].Text);
                else
                {
                    if (args[0].Upper != "PLAIN") { await No("Unsupported mechanism"); return true; }
                    var response = args.Count > 1 ? args[1].Text : null;
                    if (response is null)
                    {
                        await WriteAsync("+ ", ct);
                        await _stream.FlushAsync(ct);
                        response = await ReadLineAsync(ct) ?? "*";
                    }
                    var parts = Encoding.UTF8.GetString(Convert.FromBase64String(response)).Split('\0');
                    if (parts.Length != 3) throw new FormatException("Bad response.");
                    (login, password) = (parts[1], parts[2]);
                }
                UseSiteOf(login);
                _user = auth.Authenticate(login, password, _remote, Protocol.Imap);
                if (_user is null)
                {
                    _errors += 4;
                    await No("[AUTHENTICATIONFAILED] Sign-in failed");
                }
                else await Ok($"[CAPABILITY {Capabilities}] Signed in");
                return true;
        }

        if (_user is null) { await No("Sign in first"); _errors++; return true; }
        // A mailbox disabled or given a new password loses its open connections.
        if (store.GetUser(_user.Id) is not { } current || !current.Allows(Protocol.Imap) || current.PasswordHash != _user.PasswordHash) return false;

        var uid = false;
        if (name == "UID")
        {
            uid = true;
            name = args[0].Upper;
            args.RemoveAt(0);
        }

        switch (name)
        {
            case "NAMESPACE":
                await WriteAsync("* NAMESPACE ((\"\" \"/\")) NIL NIL", ct);
                await Ok();
                break;
            case "ENABLE":
                var enabled = new List<string>();
                foreach (var wanted in args.Select(a => a.Upper))
                {
                    if (wanted == "CONDSTORE") _condstore = true;
                    else if (wanted == "QRESYNC") _qresync = _condstore = true;
                    else continue;
                    enabled.Add(wanted);
                }
                if (enabled.Count > 0) await WriteAsync("* ENABLED " + string.Join(' ', enabled), ct);
                await Ok();
                break;
            case "LIST" or "LSUB":
                await ListAsync(name, args[0].Text, ImapSyntax.DecodeName(args[1].Text), ct);
                await Ok();
                break;
            case "SUBSCRIBE" or "UNSUBSCRIBE": // every folder is always subscribed
                await Ok();
                break;
            case "CREATE":
                if (Create(ImapSyntax.DecodeName(args[0].Text))) await Ok(); else await No("[ALREADYEXISTS] Cannot create that folder");
                break;
            case "DELETE":
                if (Find(args[0]) is { } doomed && doomed.OwnerId == _user.Id && FolderType.IsUserCreated(doomed.Folder.Type))
                {
                    store.DeleteFolder(_user.Id, doomed.Id);
                    await Ok();
                }
                else await No("That folder cannot be deleted");
                break;
            case "RENAME":
                if (Rename(args[0], ImapSyntax.DecodeName(args[1].Text))) await Ok(); else await No("That folder cannot be renamed");
                break;
            case "STATUS":
                if (Find(args[0]) is not { } asked) { await No("No such folder"); break; }
                var list = store.ImapMessages(asked.OwnerId, asked.Id);
                var values = args[1].List!.Select(a => a.Upper + " " + (a.Upper switch
                {
                    "MESSAGES" => list.Count,
                    "UNSEEN" => list.Count(m => !m.Read),
                    "RECENT" => 0,
                    "UIDNEXT" => store.UidNext(asked.Id),
                    "UIDVALIDITY" => (long)Validity(asked.Id),
                    "HIGHESTMODSEQ" => store.HighestModSeq(asked.Id),
                    _ => throw new FormatException("Unknown status item.")
                }));
                await WriteAsync($"* STATUS {MimeTree.Quote(args[0].Text)} ({string.Join(' ', values)})", ct);
                await Ok();
                break;
            case "SELECT" or "EXAMINE":
                _selected = null;
                var choices = args.Count > 1 ? args[1].List ?? throw new FormatException("Bad SELECT options.") : [];
                Token? resync = null;
                for (var i = 0; i < choices.Count; i++)
                {
                    if (choices[i].Upper == "CONDSTORE") _condstore = true;
                    else if (choices[i].Upper == "QRESYNC" && _qresync && i + 1 < choices.Count && choices[i + 1].List is { Count: >= 2 })
                        resync = choices[++i];
                    else throw new FormatException("Unknown SELECT option, or QRESYNC has not been enabled.");
                }
                if (Find(args[0]) is not { } folder) { await No("[NONEXISTENT] No such folder"); break; }
                _selected = folder;
                _readOnly = name == "EXAMINE" || !folder.CanWrite;
                _messages = store.ImapMessages(folder.OwnerId, folder.Id);
                await WriteAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)", ct);
                await WriteAsync(_readOnly ? "* OK [PERMANENTFLAGS ()] Read only"
                    : "* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)] Kept", ct);
                await WriteAsync($"* {_messages.Count} EXISTS", ct);
                await WriteAsync("* 0 RECENT", ct);
                if (_messages.FindIndex(m => !m.Read) is >= 0 and var unseen) await WriteAsync($"* OK [UNSEEN {unseen + 1}] First unread", ct);
                await WriteAsync($"* OK [UIDVALIDITY {Validity(folder.Id)}] Valid", ct);
                await WriteAsync($"* OK [UIDNEXT {store.UidNext(folder.Id)}] Next", ct);
                // Read before the messages are, so that nothing can fall between the two.
                await WriteAsync($"* OK [HIGHESTMODSEQ {store.HighestModSeq(folder.Id)}] Highest", ct);
                if (resync?.List is { } known) await ResyncAsync(known, ct);
                await Ok($"[{(_readOnly ? "READ-ONLY" : "READ-WRITE")}] {name} completed");
                break;
            case "APPEND":
                await AppendAsync(tag, args, ct);
                break;
            case "IDLE":
                await IdleAsync(tag, ct);
                break;
            default:
                if (_selected is null) { await No("Select a folder first"); break; }
                await SelectedAsync(tag, name, args, uid, ct);
                break;
        }
        return true;
    }

    private async Task SelectedAsync(string tag, string name, List<Token> args, bool uid, CancellationToken ct)
    {
        Task Ok(string text = "") => WriteAsync($"{tag} OK {(text.Length > 0 ? text : name + " completed")}", ct);
        Task No(string text) => WriteAsync($"{tag} NO {text}", ct);
        var folder = _selected!;
        // Access may have been withdrawn since the folder was selected.
        if (store.FindFolder(_user!.Id, folder.Id) is not { } now) { _selected = null; await No("The folder is gone"); return; }
        if (!now.CanWrite) _readOnly = true;

        switch (name)
        {
            case "CLOSE" or "UNSELECT":
                if (name == "CLOSE" && !_readOnly)
                    foreach (var m in store.ImapMessages(folder.OwnerId, folder.Id).Where(m => (m.Flags & ImapMessage.Deleted) != 0))
                        store.DeleteMessage(folder.OwnerId, m.Id);
                _selected = null;
                await Ok();
                break;
            case "EXPUNGE":
                if (_readOnly) { await No("Read only"); break; }
                var limit = uid ? ImapSyntax.Set(args[0].Text, _messages.Count == 0 ? 0 : _messages[^1].Uid) : _ => true;
                await RefreshAsync(ct);
                foreach (var m in _messages.Where(m => (m.Flags & ImapMessage.Deleted) != 0 && limit(m.Uid)))
                    store.DeleteMessage(folder.OwnerId, m.Id);
                await RefreshAsync(ct);
                await Ok();
                break;
            case "FETCH":
                long? since = null;
                var vanished = false;
                if (args.Count > 2)
                {
                    var modifiers = args[2].List ?? throw new FormatException("Bad FETCH modifiers.");
                    for (var i = 0; i < modifiers.Count; i++)
                    {
                        if (modifiers[i].Upper == "CHANGEDSINCE" && i + 1 < modifiers.Count) since = Number(modifiers[++i]);
                        else if (modifiers[i].Upper == "VANISHED" && uid && _qresync) vanished = true;
                        else throw new FormatException("Unknown FETCH modifier.");
                    }
                    _condstore = true;
                }
                if (vanished && since is not null) await VanishedAsync(args[0].Text, ct);
                foreach (var (number, message) in Matching(args[0].Text, uid).ToList())
                    if (since is null || message.ModSeq > since)
                        await FetchAsync(number, message, args[1], uid, since is not null, ct);
                await Ok();
                break;
            case "STORE":
                if (_readOnly) { await No("Read only"); break; }
                var changedFirst = await StoreAsync(args, uid, ct);
                await Ok(changedFirst.Count > 0 ? $"[MODIFIED {string.Join(',', changedFirst)}] Some had changed" : "");
                break;
            case "SEARCH":
                if (args.Count > 1 && args[0].Upper == "CHARSET")
                {
                    if (args[1].Upper is not ("UTF-8" or "US-ASCII")) { await No("[BADCHARSET] Use UTF-8"); break; }
                    args.RemoveRange(0, 2);
                }
                var position = 0;
                var tests = new List<Func<int, ImapMessage, bool>>();
                while (position < args.Count) tests.Add(Criterion(args, ref position, 0));
                var found = _messages.Select((m, i) => (Number: i + 1, Message: m))
                    .Where(x => tests.All(t => t(x.Number, x.Message))).ToList();
                var highest = args.Any(a => a.Upper == "MODSEQ") && found.Count > 0 ? $" (MODSEQ {found.Max(x => x.Message.ModSeq)})" : "";
                await WriteAsync("* SEARCH" + string.Concat(found.Select(x => " " + (uid ? x.Message.Uid : x.Number))) + highest, ct);
                await Ok();
                break;
            case "COPY" or "MOVE":
                if (Find(args[1]) is not { CanWrite: true } target) { await No("[TRYCREATE] No such folder"); break; }
                if (name == "MOVE" && _readOnly) { await No("Read only"); break; }
                var sources = new List<long>();
                var copies = new List<long>();
                foreach (var (_, message) in Matching(args[0].Text, uid).ToList())
                {
                    if (name == "MOVE")
                    {
                        if (!store.MoveMessage(folder.OwnerId, message.Id, target.Id)) continue;
                        copies.Add(store.ImapMessages(target.OwnerId, target.Id).First(m => m.Id == message.Id).Uid);
                    }
                    else
                    {
                        if (store.GetRaw(folder.OwnerId, message.Id) is not { } raw) continue;
                        if (OverQuota(target.OwnerId)) { await No("[OVERQUOTA] The mailbox is full"); return; }
                        var id = store.AddMessage(target.OwnerId, target.Id, raw, message.Read, new DateTime(message.ReceivedTicks, DateTimeKind.Utc));
                        store.SetImapFlags(target.OwnerId, id, message.Read, message.Flagged, message.Flags);
                        copies.Add(store.ImapMessages(target.OwnerId, target.Id).First(m => m.Id == id).Uid);
                    }
                    sources.Add(message.Uid);
                }
                var code = sources.Count > 0 ? $"[COPYUID {Validity(target.Id)} {string.Join(',', sources)} {string.Join(',', copies)}] " : "";
                if (name == "MOVE")
                {
                    if (code.Length > 0) await WriteAsync($"* OK {code}Moved", ct);
                    await RefreshAsync(ct);
                    await Ok();
                }
                else await Ok(code + "COPY completed");
                break;
            default:
                _errors++;
                await WriteAsync($"{tag} BAD Unknown command", ct);
                break;
        }
    }

    private bool OverQuota(long userId) => store.GetUser(userId) is { } owner && store.IsOverQuota(owner);

    private uint Validity(long folderId)
    {
        // Changes after a restore, when numbers may be handed out again.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{store.GetMeta("generation")}/{folderId}"));
        return Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(hash) & 0x7FFFFFFF);
    }

    // ---- folders ----

    /// <summary>Mail folders by their IMAP path, including folders shared with this user.</summary>
    private List<(string Path, FolderView Folder)> Folders()
    {
        var views = store.VisibleFolders(_user!.Id).Where(f => f.Kind == FolderKind.Mail).ToList();
        var byId = views.ToDictionary(f => f.Id);
        string Path(FolderView f, int depth)
        {
            if (f.OwnerId == _user.Id && f.Type == FolderType.Inbox) return "INBOX";
            var name = f.Name.Replace('/', '_');
            return depth < 20 && byId.TryGetValue(f.ParentId, out var parent) ? Path(parent, depth + 1) + "/" + name : name;
        }
        return views.Select(f => (Path(f, 0), f)).ToList();
    }

    private static bool SamePath(string a, string b)
    {
        static string Canonical(string p) => p.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX"
            : p.StartsWith("INBOX/", StringComparison.OrdinalIgnoreCase) ? "INBOX" + p[5..] : p;
        return Canonical(a) == Canonical(b);
    }

    private FolderView? Find(Token name)
    {
        var wanted = ImapSyntax.DecodeName(name.Text);
        return Folders().FirstOrDefault(f => SamePath(f.Path, wanted)).Folder;
    }

    private async Task ListAsync(string command, string reference, string pattern, CancellationToken ct)
    {
        if (pattern.Length == 0)
        {
            await WriteAsync($"* {command} (\\Noselect) \"/\" \"\"", ct);
            return;
        }
        var expression = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(reference + pattern)
            .Replace("\\*", ".*").Replace("%", "[^/]*") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        var all = Folders();
        foreach (var (path, folder) in all)
        {
            if (!expression.IsMatch(path)) continue;
            var flags = all.Any(f => f.Path.StartsWith(path + "/", StringComparison.Ordinal)) ? "\\HasChildren" : "\\HasNoChildren";
            if (folder.OwnerId == _user!.Id)
                flags += folder.Folder.Type switch
                {
                    FolderType.Drafts => " \\Drafts", FolderType.Sent => " \\Sent", FolderType.Deleted => " \\Trash",
                    FolderType.UserMail when folder.Name == "Junk Email" => " \\Junk", _ => ""
                };
            await WriteAsync($"* {command} ({flags}) \"/\" {MimeTree.Quote(ImapSyntax.EncodeName(path))}", ct);
        }
    }

    private static bool ValidName(string name) => name.Length is > 0 and <= 256 && !name.Any(char.IsControl) && name.Trim().Length > 0;

    private bool Create(string path)
    {
        var names = path.TrimEnd('/').Split('/');
        if (names.Length > 10 || !names.All(ValidName)) return false;
        long parent = 0;
        var created = false;
        var prefix = "";
        foreach (var name in names)
        {
            prefix = prefix.Length == 0 ? name : prefix + "/" + name;
            if (Folders().FirstOrDefault(f => SamePath(f.Path, prefix)).Folder is { } existing)
            {
                if (existing.OwnerId != _user!.Id) return false;
                parent = existing.Id;
                continue;
            }
            if (store.FolderNameTaken(_user!.Id, parent, name)) return false;
            parent = store.CreateFolder(_user.Id, parent, name);
            created = true;
        }
        return created;
    }

    private bool Rename(Token from, string to)
    {
        if (Find(from) is not { } folder || folder.OwnerId != _user!.Id || !FolderType.IsUserCreated(folder.Folder.Type)) return false;
        var slash = to.LastIndexOf('/');
        var name = to[(slash + 1)..];
        long parent = 0;
        if (slash > 0)
        {
            if (Folders().FirstOrDefault(f => SamePath(f.Path, to[..slash])).Folder is not { } above || above.OwnerId != _user.Id) return false;
            parent = above.Id;
        }
        if (!ValidName(name) || store.IsDescendant(_user.Id, parent, folder.Id) || store.FolderNameTaken(_user.Id, parent, name, folder.Id))
            return false;
        store.UpdateFolder(_user.Id, folder.Id, parent, name);
        return true;
    }

    // ---- messages ----

    private IEnumerable<(int Number, ImapMessage Message)> Matching(string set, bool uid)
    {
        var contains = ImapSyntax.Set(set, uid ? _messages.Count == 0 ? 0 : _messages[^1].Uid : _messages.Count);
        for (var i = 0; i < _messages.Count; i++)
            if (contains(uid ? _messages[i].Uid : i + 1))
                yield return (i + 1, _messages[i]);
    }

    private static string Flags(ImapMessage m)
    {
        var flags = new List<string>();
        if (m.Read) flags.Add("\\Seen");
        if (m.Flagged) flags.Add("\\Flagged");
        if ((m.Flags & ImapMessage.Answered) != 0) flags.Add("\\Answered");
        if ((m.Flags & ImapMessage.Deleted) != 0) flags.Add("\\Deleted");
        if ((m.Flags & ImapMessage.Draft) != 0) flags.Add("\\Draft");
        return "(" + string.Join(' ', flags) + ")";
    }

    private static (bool Read, bool Flagged, int Flags) ParseFlags(IEnumerable<Token> tokens)
    {
        var names = tokens.Select(t => t.Upper).ToHashSet();
        return (names.Contains("\\SEEN"), names.Contains("\\FLAGGED"),
            (names.Contains("\\DELETED") ? ImapMessage.Deleted : 0) | (names.Contains("\\ANSWERED") ? ImapMessage.Answered : 0) |
            (names.Contains("\\DRAFT") ? ImapMessage.Draft : 0));
    }

    private static string InternalDate(long ticks) =>
        new DateTime(ticks, DateTimeKind.Utc).ToString("dd-MMM-yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture);

    private async Task FetchAsync(int number, ImapMessage message, Token what, bool uid, bool changes, CancellationToken ct)
    {
        var items = (what.List ?? [what]).Select(t => t.Text).SelectMany(t => t.ToUpperInvariant() switch
        {
            "ALL" => new[] { "FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE" },
            "FAST" => ["FLAGS", "INTERNALDATE", "RFC822.SIZE"],
            "FULL" => ["FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE", "BODY"],
            _ => [t]
        }).ToList();
        if (uid && !items.Any(i => i.Equals("UID", StringComparison.OrdinalIgnoreCase))) items.Insert(0, "UID");
        if (items.Any(i => i.Equals("MODSEQ", StringComparison.OrdinalIgnoreCase))) _condstore = true;
        else if (changes || _condstore && items.Any(i => i.Equals("FLAGS", StringComparison.OrdinalIgnoreCase))) items.Add("MODSEQ");

        MimeTree? tree = null;
        MimeTree Tree() => tree ??= MimeTree.Parse(store.GetRaw(_selected!.OwnerId, message.Id) ?? []);

        // Reading content marks a message read unless the client asks to peek.
        var reads = items.Any(i => i.StartsWith("BODY[", StringComparison.OrdinalIgnoreCase) ||
                                   i.Equals("RFC822", StringComparison.OrdinalIgnoreCase) || i.Equals("RFC822.TEXT", StringComparison.OrdinalIgnoreCase));
        if (reads && !message.Read && !_readOnly)
        {
            store.SetRead(_selected!.OwnerId, message.Id, true);
            message = message with { Read = true, ModSeq = store.MessageModSeq(_selected!.OwnerId, message.Id) };
            _messages[number - 1] = message;
            if (!items.Any(i => i.Equals("FLAGS", StringComparison.OrdinalIgnoreCase))) items.Add("FLAGS");
            if (_condstore && !items.Any(i => i.Equals("MODSEQ", StringComparison.OrdinalIgnoreCase))) items.Add("MODSEQ");
        }

        await WriteAsync(Encoding.UTF8.GetBytes($"* {number} FETCH ("), ct);
        var first = true;
        foreach (var item in items)
        {
            var upper = item.ToUpperInvariant();
            var text = (first ? "" : " ");
            first = false;
            ReadOnlyMemory<byte>? literal = null;
            switch (upper)
            {
                case "FLAGS": text += "FLAGS " + Flags(message); break;
                case "UID": text += "UID " + message.Uid; break;
                case "MODSEQ": text += $"MODSEQ ({message.ModSeq})"; break;
                case "INTERNALDATE": text += $"INTERNALDATE \"{InternalDate(message.ReceivedTicks)}\""; break;
                case "RFC822.SIZE": text += "RFC822.SIZE " + message.Size; break;
                case "ENVELOPE": text += "ENVELOPE " + Tree().Envelope(); break;
                case "BODY" or "BODYSTRUCTURE": text += upper + " " + Tree().Structure(upper == "BODYSTRUCTURE"); break;
                case "RFC822": text += "RFC822 "; literal = Tree().Section(""); break;
                case "RFC822.HEADER": text += "RFC822.HEADER "; literal = Tree().Section("HEADER"); break;
                case "RFC822.TEXT": text += "RFC822.TEXT "; literal = Tree().Section("TEXT"); break;
                default:
                    var open = item.IndexOf('[');
                    var close = item.LastIndexOf(']');
                    if (open < 0 || close < open || upper[..open] is not ("BODY" or "BODY.PEEK")) throw new FormatException("Unknown fetch item.");
                    var section = item[(open + 1)..close];
                    var data = Tree().Section(section);
                    text += $"BODY[{section.ToUpperInvariant()}]";
                    var partial = item[(close + 1)..].Trim('<', '>').Split('.');
                    if (partial.Length == 2 && int.TryParse(partial[0], out var from) && int.TryParse(partial[1], out var count) && from >= 0 && count >= 0)
                    {
                        text += $"<{from}>";
                        data = from >= data.Length ? default : data.Slice(from, Math.Min(count, data.Length - from));
                    }
                    text += " ";
                    literal = data;
                    break;
            }
            await WriteAsync(Encoding.UTF8.GetBytes(literal is { } l ? $"{text}{{{l.Length}}}\r\n" : text), ct);
            if (literal is { } content) await WriteAsync(content, ct);
        }
        await WriteAsync(")\r\n"u8.ToArray(), ct);
    }

    // Returns the messages left alone because they changed after the number the client gave.
    private async Task<List<long>> StoreAsync(List<Token> args, bool uid, CancellationToken ct)
    {
        long? unchanged = null;
        if (args.Count > 2 && args[1].List is { Count: 2 } modifier)
        {
            if (modifier[0].Upper != "UNCHANGEDSINCE") throw new FormatException("Unknown STORE modifier.");
            unchanged = Number(modifier[1]);
            _condstore = true;
            args.RemoveAt(1);
        }
        var left = new List<long>();
        var mode = args[1].Upper;
        var silent = mode.EndsWith(".SILENT");
        if (silent) mode = mode[..^7];
        if (mode is not ("FLAGS" or "+FLAGS" or "-FLAGS")) throw new FormatException("Unknown STORE mode.");
        var given = ParseFlags(args[2].List ?? args.Skip(2).ToList());
        foreach (var (number, message) in Matching(args[0].Text, uid).ToList())
        {
            if (unchanged is not null && store.MessageModSeq(_selected!.OwnerId, message.Id) > unchanged)
            {
                left.Add(uid ? message.Uid : number);
                continue;
            }
            var (read, flagged, flags) = mode switch
            {
                "+FLAGS" => (message.Read || given.Read, message.Flagged || given.Flagged, message.Flags | given.Flags),
                "-FLAGS" => (message.Read && !given.Read, message.Flagged && !given.Flagged, message.Flags & ~given.Flags),
                _ => given
            };
            store.SetImapFlags(_selected!.OwnerId, message.Id, read, flagged, flags);
            var updated = message with { Read = read, Flagged = flagged, Flags = flags, ModSeq = store.MessageModSeq(_selected!.OwnerId, message.Id) };
            _messages[number - 1] = updated;
            var change = _condstore ? $" MODSEQ ({updated.ModSeq})" : "";
            if (!silent) await WriteAsync($"* {number} FETCH ({(uid ? $"UID {updated.Uid} " : "")}FLAGS {Flags(updated)}{change})", ct);
            else if (_condstore) await WriteAsync($"* {number} FETCH (UID {updated.Uid}{change})", ct);
        }
        return left;
    }

    private static long Number(Token token) =>
        long.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value
            : throw new FormatException("A number was expected.");

    // The messages of the set, or of every number given out so far, that are no longer in the folder.
    private async Task VanishedAsync(string? set, CancellationToken ct)
    {
        var next = store.UidNext(_selected!.Id);
        var wanted = set is null ? _ => true : ImapSyntax.Set(set, Math.Max(next - 1, 1));
        var ranges = new List<string>();
        long start = 0, end = 0;
        void Flush()
        {
            if (start > 0) ranges.Add(start == end ? $"{start}" : $"{start}:{end}");
            start = 0;
        }
        var present = 0;
        for (long uid = 1; uid < next; uid++)
        {
            while (present < _messages.Count && _messages[present].Uid < uid) present++;
            if (present < _messages.Count && _messages[present].Uid == uid || !wanted(uid)) Flush();
            else
            {
                if (start == 0) start = uid;
                end = uid;
            }
        }
        Flush();
        if (ranges.Count > 0) await WriteAsync($"* VANISHED (EARLIER) {string.Join(',', ranges)}", ct);
    }

    // What a returning client missed: the numbers it should drop, and the messages that changed or arrived.
    private async Task ResyncAsync(List<Token> known, CancellationToken ct)
    {
        // Numbers from before a restore mean nothing now; the client starts again.
        if (Number(known[0]) != Validity(_selected!.Id)) return;
        var since = Number(known[1]);
        var set = known.Count > 2 && known[2].List is null ? known[2].Text : null;
        await VanishedAsync(set, ct);
        var wanted = set is null ? _ => true : ImapSyntax.Set(set, Math.Max(store.UidNext(_selected.Id) - 1, 1));
        for (var i = 0; i < _messages.Count; i++)
            if (_messages[i] is var m && m.ModSeq > since && wanted(m.Uid))
                await WriteAsync($"* {i + 1} FETCH (UID {m.Uid} FLAGS {Flags(m)} MODSEQ ({m.ModSeq}))", ct);
    }

    private Func<int, ImapMessage, bool> Criterion(List<Token> args, ref int position, int depth)
    {
        if (depth > 20 || position >= args.Count) throw new FormatException("Bad search.");
        var token = args[position++];
        if (token.List is { } group)
        {
            var inner = new List<Func<int, ImapMessage, bool>>();
            for (var i = 0; i < group.Count;) inner.Add(Criterion(group, ref i, depth + 1));
            return (n, m) => inner.All(t => t(n, m));
        }
        var key = token.Upper;
        var next = position;
        string Value() => next < args.Count ? args[next++].Text : throw new FormatException("Bad search.");
        DateTime Day() => DateTime.ParseExact(Value(), "d-MMM-yyyy", CultureInfo.InvariantCulture);
        var owner = _selected!.OwnerId;
        MimeTree Tree(ImapMessage m) => MimeTree.Parse(store.GetRaw(owner, m.Id) ?? []);
        bool Has(string haystack, string needle) => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
        MimeKit.MimeMessage Mime(ImapMessage m) => EmailData.Parse(store.GetRaw(owner, m.Id) ?? []);
        static DateTime Received(ImapMessage m) => new DateTime(m.ReceivedTicks, DateTimeKind.Utc).Date;
        DateTime Sent(ImapMessage m) => Mime(m) is var mime && mime.Date != DateTimeOffset.MinValue ? mime.Date.Date : Received(m);

        Func<int, ImapMessage, bool> result;
        switch (key)
        {
            case "ALL" or "OLD": result = (_, _) => true; break;
            case "NEW" or "RECENT": result = (_, _) => false; break;
            case "SEEN": result = (_, m) => m.Read; break;
            case "UNSEEN": result = (_, m) => !m.Read; break;
            case "FLAGGED": result = (_, m) => m.Flagged; break;
            case "UNFLAGGED": result = (_, m) => !m.Flagged; break;
            case "DELETED": result = (_, m) => (m.Flags & ImapMessage.Deleted) != 0; break;
            case "UNDELETED": result = (_, m) => (m.Flags & ImapMessage.Deleted) == 0; break;
            case "ANSWERED": result = (_, m) => (m.Flags & ImapMessage.Answered) != 0; break;
            case "UNANSWERED": result = (_, m) => (m.Flags & ImapMessage.Answered) == 0; break;
            case "DRAFT": result = (_, m) => (m.Flags & ImapMessage.Draft) != 0; break;
            case "UNDRAFT": result = (_, m) => (m.Flags & ImapMessage.Draft) == 0; break;
            case "KEYWORD": Value(); result = (_, _) => false; break;
            case "UNKEYWORD": Value(); result = (_, _) => true; break;
            case "SUBJECT" or "FROM" or "TO" or "CC" or "BCC":
                var header = key;
                var wanted = Value();
                result = (_, m) => Has(Mime(m) switch
                {
                    var x => header switch
                    {
                        "SUBJECT" => x.Subject ?? "", "FROM" => x.From.ToString(), "TO" => x.To.ToString(), "CC" => x.Cc.ToString(),
                        _ => x.Bcc.ToString()
                    }
                }, wanted);
                break;
            case "HEADER":
                var field = Value();
                var text = Value();
                result = (_, m) => Tree(m).Headers.Any(h => h.Name.Equals(field, StringComparison.OrdinalIgnoreCase) && Has(h.Value, text));
                break;
            case "BODY" or "TEXT":
                var words = Value();
                var whole = key == "TEXT";
                result = (_, m) =>
                {
                    var mime = Mime(m);
                    return Has(mime.TextBody ?? mime.HtmlBody ?? "", words) || whole && Has(mime.Headers.Aggregate("", (a, h) => a + h.Value + "\n"), words);
                };
                break;
            case "SINCE": var since = Day(); result = (_, m) => Received(m) >= since; break;
            case "MODSEQ":
                // The number may be preceded by the name of a flag and its kind, which make no difference here.
                var given = Value();
                if (given.StartsWith('/')) { Value(); given = Value(); }
                if (!long.TryParse(given, out var least)) throw new FormatException("Bad search.");
                _condstore = true;
                result = (_, m) => m.ModSeq >= least;
                break;
            case "BEFORE": var before = Day(); result = (_, m) => Received(m) < before; break;
            case "ON": var on = Day(); result = (_, m) => Received(m) == on; break;
            case "SENTSINCE": var sentSince = Day(); result = (_, m) => Sent(m) >= sentSince; break;
            case "SENTBEFORE": var sentBefore = Day(); result = (_, m) => Sent(m) < sentBefore; break;
            case "SENTON": var sentOn = Day(); result = (_, m) => Sent(m) == sentOn; break;
            case "LARGER": var larger = long.Parse(Value(), CultureInfo.InvariantCulture); result = (_, m) => m.Size > larger; break;
            case "SMALLER": var smaller = long.Parse(Value(), CultureInfo.InvariantCulture); result = (_, m) => m.Size < smaller; break;
            case "UID":
                var uids = ImapSyntax.Set(Value(), _messages.Count == 0 ? 0 : _messages[^1].Uid);
                result = (_, m) => uids(m.Uid);
                break;
            case "NOT":
                var negated = Criterion(args, ref next, depth + 1);
                result = (n, m) => !negated(n, m);
                break;
            case "OR":
                var left = Criterion(args, ref next, depth + 1);
                var right = Criterion(args, ref next, depth + 1);
                result = (n, m) => left(n, m) || right(n, m);
                break;
            default:
                var numbers = ImapSyntax.Set(token.Text, _messages.Count);
                result = (n, _) => numbers(n);
                break;
        }
        position = next;
        return result;
    }

    private async Task AppendAsync(string tag, List<Token> args, CancellationToken ct)
    {
        if (Find(args[0]) is not { CanWrite: true } folder)
        {
            await WriteAsync($"{tag} NO [TRYCREATE] No such folder", ct);
            return;
        }
        var raw = args[^1].Bytes;
        if (args.Count < 2 || raw.Length == 0 || raw.Length > options.MaxMessageBytes)
        {
            await WriteAsync($"{tag} NO The message is empty or too large", ct);
            return;
        }
        if (OverQuota(folder.OwnerId))
        {
            await WriteAsync($"{tag} NO [OVERQUOTA] The mailbox is full", ct);
            return;
        }
        var flags = ParseFlags(args.Skip(1).SkipLast(1).FirstOrDefault(a => a.List is not null)?.List ?? []);
        DateTime? received = null;
        if (args.Skip(1).SkipLast(1).FirstOrDefault(a => a.List is null) is { } date &&
            DateTimeOffset.TryParseExact(date.Text.Trim(), "d-MMM-yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            received = at.UtcDateTime;
        // A program moving mail here deletes its own copy on "OK", so that waits for the standby.
        var replica = sites.Main.Get<Replication.Replicator>();
        if (!replica.CanAccept)
        {
            await WriteAsync($"{tag} NO [UNAVAILABLE] Not taking mail at the moment, try again later", ct);
            return;
        }
        var id = store.AddMessage(folder.OwnerId, folder.Id, raw, flags.Read, received);
        store.SetImapFlags(folder.OwnerId, id, flags.Read, flags.Flagged, flags.Flags);
        var number = store.ImapMessages(folder.OwnerId, folder.Id).First(m => m.Id == id).Uid;
        if (_selected?.Id == folder.Id) await RefreshAsync(ct);
        if (!await replica.CommittedAsync())
        {
            await WriteAsync($"{tag} NO [UNAVAILABLE] The message could not be stored safely, try again later", ct);
            return;
        }
        await WriteAsync($"{tag} OK [APPENDUID {Validity(folder.Id)} {number}] APPEND completed", ct);
    }

    /// <summary>Tells the client what has changed in the selected folder.</summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        if (_selected is null || _user is null) return;
        var now = store.FindFolder(_user.Id, _selected.Id) is null ? [] : store.ImapMessages(_selected.OwnerId, _selected.Id);
        var present = now.ToDictionary(m => m.Uid);
        var gone = new List<long>();
        for (var i = _messages.Count - 1; i >= 0; i--)
            if (!present.ContainsKey(_messages[i].Uid))
            {
                if (_qresync) gone.Add(_messages[i].Uid);
                else await WriteAsync($"* {i + 1} EXPUNGE", ct);
                _messages.RemoveAt(i);
            }
        if (gone.Count > 0) await WriteAsync($"* VANISHED {string.Join(',', gone.Order())}", ct);
        for (var i = 0; i < _messages.Count; i++)
            if (present[_messages[i].Uid] is var latest && latest != _messages[i])
            {
                _messages[i] = latest;
                var change = _condstore ? $" MODSEQ ({latest.ModSeq})" : "";
                await WriteAsync($"* {i + 1} FETCH (UID {latest.Uid} FLAGS {Flags(latest)}{change})", ct);
            }
        var known = _messages.Count == 0 ? 0 : _messages[^1].Uid;
        var added = now.Where(m => m.Uid > known).ToList();
        if (added.Count > 0)
        {
            _messages.AddRange(added);
            await WriteAsync($"* {_messages.Count} EXISTS", ct);
        }
    }

    private async Task IdleAsync(string tag, CancellationToken ct)
    {
        await WriteAsync("+ idling", ct);
        await _stream.FlushAsync(ct);
        var done = ReadLineAsync(ct);
        while (!done.IsCompleted)
        {
            var changed = notifier.NextChange(_user!.Id);
            await RefreshAsync(ct);
            await _stream.FlushAsync(ct);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(done, changed, Task.Delay(TimeSpan.FromSeconds(10), cancel.Token));
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        }
        var line = await done;
        await WriteAsync(line?.Equals("DONE", StringComparison.OrdinalIgnoreCase) == true ? $"{tag} OK IDLE completed" : $"{tag} BAD Expected DONE", ct);
    }
}
