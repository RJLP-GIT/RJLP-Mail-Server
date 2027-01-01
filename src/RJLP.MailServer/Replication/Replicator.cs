using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RJLP.MailServer.Sites;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Replication;

/// <summary>The standby could not be given a copy, so the message was not taken.</summary>
public sealed class StandbyUnavailableException()
    : Mail.MailRefusedException("The standby server cannot be reached, so mail is not being taken at the moment. Try again shortly.");

/// <summary>Where the pair stands, as seen from the main server.</summary>
public enum ReplicationLink
{
    /// <summary>There is no second server.</summary>
    None,
    /// <summary>The standby cannot be reached.</summary>
    Disconnected,
    /// <summary>The standby is being brought up to date.</summary>
    Copying,
    /// <summary>The standby has everything.</summary>
    InSync,
    /// <summary>The standby has taken over from this server.</summary>
    Replaced
}

/// <summary>
/// The main server's half of a warm standby. It keeps a connection to the standby and sends it every change as
/// it happens. Whatever takes mail asks <see cref="CanAccept"/> first, and waits on <see cref="CommittedAsync"/>
/// before saying that it has it, so that nothing is acknowledged which exists on one computer only.
/// </summary>
public sealed class Replicator(ServerOptions options, SiteHost sites, ILogger<Replicator> log) : BackgroundService
{
    private readonly Lock _gate = new();
    private ReplicationState _state = ReplicationState.Load(options);
    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource _reconnect = new();
    private readonly List<(long Ticket, TaskCompletionSource<bool> Done)> _waiting = [];
    private long _asked;
    private volatile ReplicationLink _link;

    /// <summary>Raises an administrator's warning.</summary>
    public Action<Mail.Alert>? Warn { get; set; }

    private bool Configured => _state.Role == "primary" && _state.Address.Length > 0;
    /// <summary>Where the pair stands.</summary>
    public ReplicationLink Link => _state.Replaced ? ReplicationLink.Replaced : Configured ? _link : ReplicationLink.None;
    /// <summary>Why the standby is not connected, or empty.</summary>
    public string Problem { get; private set; } = "";
    /// <summary>When the standby last confirmed it had everything.</summary>
    public DateTime? LastSync { get; private set; }
    /// <summary>Files kept somewhere the standby cannot be given them.</summary>
    public IReadOnlyList<string> NotCopied { get; private set; } = [];
    /// <summary>A copy of the settings of the pair.</summary>
    public ReplicationState State => _state;

    // Mail waits for the standby once it has had a full copy, unless the administrator says otherwise.
    private bool Strict => Configured && _state.EverInSync && !_state.Alone;

    /// <summary>Whether mail may be taken and sent now.</summary>
    public bool CanAccept => !_state.Replaced && (!Strict || _link == ReplicationLink.InSync);

    /// <summary>
    /// Completes once everything committed before the call is on the standby. False means it could not be made so,
    /// and whoever handed over the mail must be told to try again.
    /// </summary>
    public async Task<bool> CommittedAsync()
    {
        if (_state.Replaced) return false;
        if (!Strict) return true;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_link != ReplicationLink.InSync) return false;
            _waiting.Add((++_asked, done));
        }
        _wake.Release();
        return await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(60))) == done.Task && await done.Task;
    }

    private void Release(long upTo, bool copied)
    {
        lock (_gate)
        {
            foreach (var waiter in _waiting.Where(w => w.Ticket <= upTo).ToList())
            {
                waiter.Done.TrySetResult(copied);
                _waiting.Remove(waiter);
            }
        }
    }

    // ---- what the administrator does ----

    private void Change(Action<ReplicationState> change)
    {
        lock (_gate)
        {
            change(_state);
            _state.Save(options);
        }
    }

    private void Restart()
    {
        _reconnect.Cancel();
        _wake.Release();
    }

    /// <summary>Joins this server to a standby that is waiting with the given code.</summary>
    public void Connect(string address, string code)
    {
        var (port, token, fingerprint) = ReplicationState.ReadCode(code);
        address = address.Trim();
        if (Uri.CheckHostName(address) == UriHostNameType.Unknown) throw new ArgumentException("Enter the standby server's name or address.");
        Change(s =>
        {
            (s.Role, s.Address, s.Port, s.Token, s.Fingerprint) = ("primary", address, port, token, fingerprint);
            (s.EverInSync, s.Alone, s.Replaced) = (false, false, false);
        });
        Restart();
    }

    /// <summary>Takes mail without the standby until it is back and up to date.</summary>
    public void CarryOnAlone()
    {
        if (!Configured || _state.Replaced) throw new ArgumentException("There is no standby to carry on without.");
        Change(s => s.Alone = _link != ReplicationLink.InSync);
        log.LogWarning("The administrator chose to carry on without the standby");
    }

    /// <summary>Ends the pairing.</summary>
    public void Remove()
    {
        Change(s =>
        {
            (s.Role, s.Address, s.Token, s.Fingerprint) = (s.TookOver ? "primary" : "", "", s.TookOver ? s.Token : "", "");
            (s.EverInSync, s.Alone, s.Replaced) = (false, false, false);
        });
        Restart();
    }

    // ---- the connection ----

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var reported = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_reconnect.IsCancellationRequested) _reconnect = new CancellationTokenSource();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _reconnect.Token);
            try
            {
                if (!Configured || _state.Replaced)
                {
                    await _wake.WaitAsync(stop.Token);
                    continue;
                }
                await FollowAsync(stop.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (_reconnect.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or SocketException or SqliteException or UnauthorizedAccessException
                                           or OperationCanceledException or System.Security.Authentication.AuthenticationException
                                           or CryptographicException or InvalidOperationException or System.Text.Json.JsonException)
            {
                var problem = ex is OperationCanceledException ? "The standby did not answer in time." : ex.InnerException?.Message ?? ex.Message;
                if (problem != Problem || !reported) log.LogWarning("The standby cannot be reached: {Error}", problem);
                Problem = problem;
                reported = true;
                if (Strict)
                    Warn?.Invoke(new Mail.Alert("standby.lost", "The standby server cannot be reached",
                        $"Mail is not being taken until the standby is back, or until you choose to carry on without it.\n\n{problem}"));
            }
            finally
            {
                lock (_gate) _link = ReplicationLink.Disconnected;
                Release(long.MaxValue, copied: false);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1), stop.Token); }
            catch (OperationCanceledException) { }
        }
    }

    private static CancellationTokenSource Limit(CancellationToken stop, int seconds = 30)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        return limit;
    }

    private IEnumerable<(string Name, string File, MailStore Store)> Databases()
    {
        yield return (ReplicatedFiles.MainDatabase, ServerHost.DatabaseFile(options), sites.Main.Get<MailStore>());
        foreach (var site in sites.Others)
            yield return ($"data/{Path.GetRelativePath(options.DataDirectory, ServerHost.DatabaseFile(site.Options)).Replace('\\', '/')}",
                ServerHost.DatabaseFile(site.Options), site.Get<MailStore>());
    }

    private async Task FollowAsync(CancellationToken stop)
    {
        using var client = new TcpClient();
        using (var limit = Limit(stop, 15)) await client.ConnectAsync(_state.Address, _state.Port, limit.Token);
        client.NoDelay = true;
        using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            certificate is not null && Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())) == _state.Fingerprint);
        using (var limit = Limit(stop))
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "standby" }, limit.Token);
        // Written through a buffer, as a database is sent a page at a time; read directly.
        var output = new BufferedStream(tls, 1 << 16);

        async Task<byte[]> AskAsync<T>(Kind kind, T body, Kind answer, int seconds = 60) where T : class
        {
            using var limit = Limit(stop, seconds);
            await Wire.SendAsync(output, kind, body, limit.Token);
            await output.FlushAsync(limit.Token);
            var (got, reply) = await Wire.ReceiveAsync(tls, limit.Token, 256 * 1024 * 1024);
            return got == answer ? reply : throw new IOException("The standby answered out of turn.");
        }
        async Task SendAsync(Kind kind, byte[] body)
        {
            using var limit = Limit(stop);
            await Wire.SendAsync(output, kind, (ReadOnlyMemory<byte>)body, limit.Token);
        }

        var welcome = Wire.Read<Welcome>(await AskAsync(Kind.Hello, new Hello(_state.Token, _state.Epoch), Kind.Welcome));
        if (welcome.TookOver || welcome.Epoch > _state.Epoch)
        {
            Change(s => s.Replaced = true);
            log.LogCritical("The standby has taken over from this server. Mail is no longer taken or sent here");
            Warn?.Invoke(new Mail.Alert("standby.replaced", "This server has been replaced",
                "The standby took over. This server no longer takes or sends mail."));
            return;
        }

        lock (_gate) _link = ReplicationLink.Copying;
        Problem = "";
        var feeds = new Dictionary<string, DatabaseFeed>();
        var sent = new Dictionary<string, (long Length, long Changed, string Hash)>();
        try
        {
            var held = Wire.Read<Dictionary<string, string>>(await AskAsync(Kind.Files, new object(), Kind.FileList, 600));
            foreach (var (name, hash) in held) sent[name] = (-1, -1, hash);

            async Task SendFileAsync(string name, string path)
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var piece = new byte[Wire.Piece];
                while (true)
                {
                    var read = await stream.ReadAtLeastAsync(piece, piece.Length, throwOnEndOfStream: false, stop);
                    var last = read < piece.Length || stream.Position >= stream.Length;
                    await SendAsync(last ? Kind.File : Kind.FilePart, Wire.Named(name, piece.AsSpan(0, read)));
                    if (last) return;
                }
            }

            async Task<bool> FilesAsync()
            {
                var any = false;
                var elsewhere = new List<string>();
                var files = ReplicatedFiles.List(options, sites.Others.Select(s => s.Options), elsewhere);
                NotCopied = elsewhere.Distinct().ToList();
                foreach (var (name, path) in files)
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    var (length, changed) = (info.Length, info.LastWriteTimeUtc.Ticks);
                    if (sent.TryGetValue(name, out var before) && before.Length == length && before.Changed == changed) continue;
                    string hash;
                    if (ReplicatedFiles.AsStored(name))
                    {
                        try
                        {
                            hash = ReplicatedFiles.HashFile(path);
                            if (before.Hash != hash)
                            {
                                await SendFileAsync(name, path);
                                any = true;
                            }
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    }
                    else
                    {
                        if (ReplicatedFiles.Read(options, name, path) is not { } content) continue;
                        hash = ReplicatedFiles.Hash(content);
                        if (before.Hash != hash)
                        {
                            await SendAsync(Kind.File, Wire.Named(name, content));
                            any = true;
                        }
                    }
                    sent[name] = (length, changed, hash);
                }
                foreach (var gone in sent.Keys.Where(name => !files.ContainsKey(name)).ToList())
                {
                    await SendAsync(Kind.Delete, Wire.Named(gone, []));
                    sent.Remove(gone);
                    any = true;
                }
                return any;
            }

            async Task CopyAsync(DatabaseFeed feed)
            {
                var pages = await Task.Run(feed.Freeze, stop);
                var size = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(size, feed.PageSize);
                byte[] theirs;
                using (var limit = Limit(stop, 1800))
                {
                    await Wire.SendAsync(output, Kind.Hashes, (ReadOnlyMemory<byte>)Wire.Named(feed.Name, size), limit.Token);
                    await output.FlushAsync(limit.Token);
                    var (kind, reply) = await Wire.ReceiveAsync(tls, limit.Token, 512 * 1024 * 1024);
                    theirs = kind == Kind.HashList ? reply : throw new IOException("The standby answered out of turn.");
                }
                var page = new byte[feed.PageSize];
                var number = new byte[4];
                var changed = 0;
                for (uint n = 1; n <= pages; n++)
                {
                    feed.ReadPage(n, page);
                    var at = (long)(n - 1) * Wire.PageHash;
                    if (at + Wire.PageHash <= theirs.Length && SHA256.HashData(page).AsSpan(0, Wire.PageHash)
                            .SequenceEqual(theirs.AsSpan((int)at, Wire.PageHash))) continue;
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(number, n);
                    await SendAsync(Kind.Pages, Wire.Named(feed.Name, number, page));
                    changed++;
                }
                await ApplyAsync(feed, pages);
                log.LogInformation("Standby: {Database} compared, {Changed} of {Pages} pages sent", feed.Name, changed, pages);
            }

            Task ApplyAsync(DatabaseFeed feed, uint pages)
            {
                var body = new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body, feed.PageSize);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), pages);
                return SendAsync(Kind.Apply, Wire.Named(feed.Name, body));
            }

            async Task<bool> DatabasesAsync()
            {
                var any = false;
                var now = Databases().ToList();
                foreach (var gone in feeds.Keys.Except(now.Select(d => d.Name)).ToList())
                {
                    feeds[gone].Dispose();
                    feeds.Remove(gone);
                }
                foreach (var (name, file, store) in now)
                {
                    // A site that was reopened has a new connection.
                    if (!feeds.TryGetValue(name, out var feed) || feed.Database != store.Database)
                    {
                        feed?.Dispose();
                        feeds[name] = feed = new DatabaseFeed(name, file, store.Database);
                        await CopyAsync(feed);
                        any = true;
                    }
                    if (feed.Changes() is not { } changes)
                    {
                        await CopyAsync(feed);
                        any = true;
                        continue;
                    }
                    if (changes.Pages.Count == 0) continue;
                    var number = new byte[4];
                    foreach (var (n, page) in changes.Pages)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(number, n);
                        await SendAsync(Kind.Pages, Wire.Named(name, number, page));
                    }
                    await ApplyAsync(feed, changes.Length);
                    any = true;
                }
                return any;
            }

            var confirmed = DateTime.MinValue;
            while (!stop.IsCancellationRequested)
            {
                var copying = _link == ReplicationLink.Copying;
                long ticket;
                lock (_gate) ticket = _asked;
                // Files first: a message that refers to one must not arrive before it.
                var any = await FilesAsync();
                any |= await DatabasesAsync();
                if (any || copying || DateTime.UtcNow - confirmed > TimeSpan.FromSeconds(5))
                {
                    await AskAsync(Kind.Sync, new object(), Kind.Done, 600);
                    confirmed = DateTime.UtcNow;
                    LastSync = confirmed;
                }
                if (copying)
                {
                    // What arrived during the copying goes in the next turn, before anyone is told all is well.
                    if (!_state.EverInSync || _state.Alone) log.LogInformation("The standby is up to date; mail now waits for it");
                    await DatabasesAsync();
                    await FilesAsync();
                    await AskAsync(Kind.Sync, new object(), Kind.Done, 600);
                    lock (_gate) _link = ReplicationLink.InSync;
                    Change(s => (s.EverInSync, s.Alone) = (true, false));
                }
                Release(ticket, copied: true);
                await _wake.WaitAsync(TimeSpan.FromMilliseconds(200), stop);
                while (_wake.CurrentCount > 0) await _wake.WaitAsync(stop);
            }
        }
        finally
        {
            foreach (var feed in feeds.Values) feed.Dispose();
        }
    }
}
