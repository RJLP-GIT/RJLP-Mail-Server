using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RJLP.MailServer.Replication;

/// <summary>
/// The port a standby receives its copy on. After it has taken over, the same port stays open to tell the server it
/// replaced that it has been replaced. Only a server with the pair's secret gets any further than saying hello.
/// </summary>
public sealed class ReplicationListener(ServerOptions options, ILogger<ReplicationListener> log) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _one = new(1);
    private CancellationTokenSource? _current;
    private TcpListener? _listener;
    private Task _accepting = Task.CompletedTask;

    /// <summary>The port actually listening, or 0.</summary>
    public int Port { get; private set; }
    /// <summary>When the main server last said anything.</summary>
    public DateTime? Heard { get; private set; }

    private static string IdentityFile(ServerOptions o) => Path.Combine(o.DataDirectory, "replication", "identity.pfx");

    /// <summary>The certificate a standby proves itself with, made on first use; apart from the server's own, which is the main server's.</summary>
    public static X509Certificate2 Identity(ServerOptions options)
    {
        if (!File.Exists(IdentityFile(options)))
        {
            using var key = RSA.Create(3072);
            var request = new CertificateRequest("CN=standby", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(20));
            PrivateFile.Write(IdentityFile(options), made.Export(X509ContentType.Pfx));
        }
        return X509CertificateLoader.LoadPkcs12FromFile(IdentityFile(options), null);
    }

    /// <summary>What the main server checks that certificate against.</summary>
    public static string Fingerprint(ServerOptions options)
    {
        using var certificate = Identity(options);
        return Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var state = ReplicationState.Load(options);
        if (state.Token.Length == 0 || state.Role != "standby" && !state.TookOver) return Task.CompletedTask;
        // A port of -1 picks a free one (used by tests).
        _listener = new TcpListener(IPAddress.Parse(options.Smtp.Address), Math.Max(state.Port, 0));
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        log.LogInformation("Standby link listening on {Endpoint}", _listener.LocalEndpoint);
        _accepting = AcceptAsync(_listener);
        return Task.CompletedTask;
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        var certificate = Identity(options);
        var guests = new SemaphoreSlim(8);
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (!guests.Wait(0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                var remote = client.Client.RemoteEndPoint;
                try
                {
                    using (client) await ServeAsync(client, certificate);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException
                                               or CryptographicException or System.Security.Authentication.AuthenticationException
                                               or System.Text.Json.JsonException or ArgumentException)
                {
                    log.LogDebug("Standby link from {Address} ended: {Error}", remote, ex.Message);
                }
                catch (Exception ex) { log.LogError(ex, "Standby link failed"); }
                finally { guests.Release(); }
            });
        }
    }

    private async Task ServeAsync(TcpClient client, X509Certificate2 certificate)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        opening.CancelAfter(TimeSpan.FromSeconds(30));
        using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, opening.Token);
        var input = new BufferedStream(tls, 1 << 16);

        var (first, body) = await Wire.ReceiveAsync(input, opening.Token, 4096);
        var state = ReplicationState.Load(options);
        var hello = first == Kind.Hello ? Wire.Read<Hello>(body) : null;
        if (hello?.Token is null || state.Token.Length == 0 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hello.Token), Encoding.UTF8.GetBytes(state.Token)))
        {
            log.LogWarning("Standby link from {Address} refused: wrong secret", client.Client.RemoteEndPoint);
            return;
        }
        var replaced = state.Role != "standby" || state.Epoch > hello.Epoch;
        await Wire.SendAsync(tls, Kind.Welcome, new Welcome(state.Epoch, replaced), opening.Token);
        if (replaced) return;

        // The main server has one connection; a new one means it has given up on the old.
        var mine = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Interlocked.Exchange(ref _current, mine)?.Cancel();
        await _one.WaitAsync(mine.Token);
        try
        {
            if (state.Epoch != hello.Epoch)
            {
                state.Epoch = hello.Epoch;
                state.Save(options);
            }
            await ReceiveAsync(input, tls, state, mine);
        }
        finally { _one.Release(); }
    }

    private async Task ReceiveAsync(Stream input, Stream output, ReplicationState state, CancellationTokenSource stop)
    {
        var stores = new Dictionary<string, PageStore>();
        var heldFile = Path.Combine(options.DataDirectory, "replication", "files.json");
        var held = File.Exists(heldFile)
            ? System.Text.Json.JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(heldFile))! : [];
        var listChanged = false;
        string? arriving = null;

        PageStore Store(string name) => stores.TryGetValue(name, out var s) ? s
            : stores[name] = name.EndsWith("/mail.db", StringComparison.Ordinal)
                ? new PageStore(ReplicatedFiles.Place(options, name)) : throw new IOException("That is not a database.");
        try
        {
            while (true)
            {
                stop.CancelAfter(TimeSpan.FromMinutes(40));
                var (kind, body) = await Wire.ReceiveAsync(input, stop.Token);
                Heard = DateTime.UtcNow;
                switch (kind)
                {
                    case Kind.Files:
                        await Wire.SendAsync(output, Kind.FileList,
                            held.ToDictionary(name => name, name => ReplicatedFiles.HeldHash(options, name)), stop.Token);
                        break;
                    case Kind.FilePart:
                    {
                        var (name, data) = Wire.Unname(body);
                        ReplicatedFiles.Append(options, name, data.Span, first: arriving != name);
                        arriving = name;
                        break;
                    }
                    case Kind.File:
                    {
                        var (name, data) = Wire.Unname(body);
                        ReplicatedFiles.Store(options, name, data.Span, began: arriving == name);
                        arriving = null;
                        listChanged |= held.Add(name);
                        break;
                    }
                    case Kind.Delete:
                    {
                        var (name, _) = Wire.Unname(body);
                        File.Delete(ReplicatedFiles.Place(options, name));
                        listChanged |= held.Remove(name);
                        break;
                    }
                    case Kind.Hashes:
                    {
                        var (name, data) = Wire.Unname(body);
                        var hashes = Store(name).Hashes(BinaryPrimitives.ReadInt32BigEndian(data.Span));
                        await Wire.SendAsync(output, Kind.HashList, (ReadOnlyMemory<byte>)hashes, stop.Token);
                        break;
                    }
                    case Kind.Pages:
                    {
                        var (name, data) = Wire.Unname(body);
                        Store(name).Add(BinaryPrimitives.ReadUInt32BigEndian(data.Span), data.Span[4..]);
                        break;
                    }
                    case Kind.Apply:
                    {
                        var (name, data) = Wire.Unname(body);
                        Store(name).Apply(BinaryPrimitives.ReadInt32BigEndian(data.Span), BinaryPrimitives.ReadUInt32BigEndian(data.Span[4..]));
                        if (!state.Complete.Contains(name))
                        {
                            state.Complete.Add(name);
                            state.Save(options);
                        }
                        break;
                    }
                    case Kind.Sync:
                        if (listChanged)
                        {
                            PrivateFile.Write(heldFile, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(held));
                            listChanged = false;
                        }
                        state.LastSync = DateTime.UtcNow;
                        state.Save(options);
                        await Wire.SendAsync(output, Kind.Done, new object(), stop.Token);
                        break;
                    default:
                        throw new IOException("The main server sent something unexpected.");
                }
            }
        }
        finally
        {
            foreach (var store in stores.Values) store.Dispose();
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        _listener?.Stop();
        await _accepting;
        // Whatever is being written in is finished before anything else touches the files.
        if (await _one.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)) _one.Release();
    }

    /// <inheritdoc/>
    public void Dispose() => _stop.Cancel();

    // ---- changing what this computer is ----

    private static IEnumerable<string> Databases(ServerOptions options)
    {
        yield return ServerHost.DatabaseFile(options);
        var sites = Path.Combine(options.DataDirectory, "sites");
        if (Directory.Exists(sites))
            foreach (var folder in Directory.GetDirectories(sites)) yield return Path.Combine(folder, "mail.db");
    }

    /// <summary>Makes this computer a standby. Returns the code to type into the main server.</summary>
    public static string MakeStandby(ServerOptions options, string password, int port)
    {
        if (password.Length < 12) throw new ArgumentException("Use at least 12 characters for the takeover password.");
        if (port is 0 or > 65535) throw new ArgumentException("Choose a port from 1 to 65535.");
        var state = new ReplicationState
        {
            Role = "standby", Port = port, Token = ReplicationState.NewToken(), Password = Passwords.Hash(password)
        };
        var code = state.PairingCode(Fingerprint(options));
        state.Save(options);
        return code;
    }

    /// <summary>
    /// Puts aside what the computer held before it became a standby, so that the copy does not go over it. Called
    /// as the standby starts, when nothing has the files open.
    /// </summary>
    public static void SetAside(ServerOptions options)
    {
        var state = ReplicationState.Load(options);
        if (state.Complete.Count > 0) return;
        var stamp = $".before-standby-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        var database = ServerHost.DatabaseFile(options);
        if (File.Exists(database))
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(database + suffix)) File.Move(database + suffix, database + stamp + suffix);
        foreach (var name in new[] { "sites", "links" })
        {
            var folder = Path.Combine(options.DataDirectory, name);
            if (Directory.Exists(folder)) Directory.Move(folder, folder + stamp);
        }
        var keys = Sites.SiteKeys.Folder(options);
        if (Directory.Exists(keys) && Directory.GetFiles(keys, "*.key") is { Length: > 0 } old)
        {
            Directory.CreateDirectory(keys + stamp);
            foreach (var key in old) File.Copy(key, Path.Combine(keys + stamp, Path.GetFileName(key)));
        }
    }

    /// <summary>
    /// Makes the standby the main server. The caller has stopped the listener and starts the server afterwards.
    /// </summary>
    public static void TakeOver(ServerOptions options, ILogger? log = null)
    {
        var state = ReplicationState.Load(options);
        if (state.Role != "standby") throw new InvalidOperationException("This server is not a standby.");
        if (!state.Complete.Contains(ReplicatedFiles.MainDatabase))
            throw new InvalidOperationException("This standby has never had a complete copy, so there is nothing to take over with.");
        foreach (var database in Databases(options))
        {
            using var store = new PageStore(database);
            store.Recover();
        }
        ReplicatedFiles.AdoptSettings(options);
        (state.Role, state.TookOver, state.Password, state.Complete) = ("primary", true, "", []);
        (state.Epoch, state.EverInSync, state.Alone) = (state.Epoch + 1, false, false);
        state.Save(options);
        RunHook(options, log);
    }

    // The administrator's own script, to move an address or change a DNS record.
    private static void RunHook(ServerOptions options, ILogger? log)
    {
        var script = Path.Combine(options.DataDirectory, "replication", OperatingSystem.IsWindows() ? "takeover.ps1" : "takeover.sh");
        if (!File.Exists(script)) return;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { script } };
        // Waited for: a service manager ends whatever the service started when the service restarts.
        try
        {
            using var running = Process.Start(start);
            running?.WaitForExit(TimeSpan.FromSeconds(60));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            log?.LogError("The takeover script could not be run: {Error}", ex.Message);
        }
    }
}
