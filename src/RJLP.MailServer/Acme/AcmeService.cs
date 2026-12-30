using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RJLP.MailServer.Acme;

/// <summary>Obtains certificates from an ACME authority, answers its challenges and renews in good time.</summary>
public sealed class AcmeService(ServerOptions options, CertificateProvider certificates, ILogger<AcmeService> log) : BackgroundService
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    private readonly ConcurrentDictionary<string, string> _challenges = new();
    private readonly SemaphoreSlim _busy = new(1);

    /// <summary>Why the most recent request failed, or null if it succeeded.</summary>
    public string? LastError { get; private set; }
    /// <summary>When a certificate was last requested.</summary>
    public DateTime? LastAttempt { get; private set; }

    /// <summary>The response for a pending challenge token, or null.</summary>
    public string? Answer(string token) => _challenges.GetValueOrDefault(token);

    /// <summary>The DNS names to request.</summary>
    public List<string> Names() => options.Acme.Names.Count > 0 ? options.Acme.Names : certificates.Names();

    /// <summary>True when there is no suitable certificate from the authority yet, or it expires soon.</summary>
    public bool NeedsCertificate()
    {
        var leaf = certificates.Leaf;
        return leaf.Subject == leaf.Issuer || leaf.NotAfter.ToUniversalTime() - DateTime.UtcNow < RenewBefore ||
               !Names().All(n => leaf.MatchesHostname(n, allowWildcards: true, allowCommonName: false));
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Checked twice a day. A failure waits for the next round: authorities limit how often one may retry.
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            do
            {
                if (!options.Acme.Enabled || !NeedsCertificate()) continue;
                try { await RequestAsync(stoppingToken); }
                catch (AcmeException ex) { log.LogError("Automatic certificate request failed: {Error}", ex.Message); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>Requests a certificate now and starts using it.</summary>
    public async Task RequestAsync(CancellationToken ct)
    {
        var acme = options.Acme;
        if (!acme.AgreeToTerms) throw new AcmeException("Accept the authority's terms of service first.");
        var names = Names();
        if (names.Any(n => !n.Contains('.') || Uri.CheckHostName(n) != UriHostNameType.Dns))
            throw new AcmeException($"Public certificates need full public DNS names, not: {string.Join(", ", names)}");
        if (!await _busy.WaitAsync(0, ct)) throw new AcmeException("A request is already running.");

        LastAttempt = DateTime.UtcNow;
        TcpListener? listener = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            try
            {
                listener = new TcpListener(IPAddress.Parse(options.Http.Address), acme.HttpPort);
                listener.Start();
                _ = ServeAsync(listener, stop.Token);
            }
            catch (SocketException ex) when (options.Http.HttpPort == acme.HttpPort)
            {
                // The server's own HTTP listener already has the port and answers challenges itself.
                log.LogDebug("Challenge port in use by this server: {Error}", ex.Message);
                listener = null;
            }

            using var key = LoadAccountKey();
            using var handler = new HttpClientHandler();
            if (acme.TrustedRootFile.Length > 0)
            {
                var root = X509Certificate2.CreateFromPem(File.ReadAllText(acme.TrustedRootFile));
                handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(root);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return (errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) == 0 && chain.Build(certificate!);
                };
            }
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RJLP-Mail-Server/1.0");

            using var certificateKey = RSA.Create(2048);
            var pem = await new AcmeClient(http, key).OrderAsync(acme.DirectoryUrl, acme.Email, names, certificateKey,
                (token, answer) => _challenges[token] = answer, stop.Token);
            certificates.Install(CertificateProvider.FromPem(pem, certificateKey.ExportPkcs8PrivateKeyPem()));
            LastError = null;
            log.LogInformation("Installed a certificate for {Names}", string.Join(", ", names));
        }
        catch (Exception ex) when (ex is not AcmeException && !ct.IsCancellationRequested)
        {
            LastError = ex is OperationCanceledException ? "Timed out." :
                ex is SocketException ? $"Cannot listen on port {acme.HttpPort}: {ex.Message}" : ex.Message;
            throw new AcmeException(LastError);
        }
        catch (AcmeException ex)
        {
            LastError = ex.Message;
            throw;
        }
        finally
        {
            stop.Cancel();
            listener?.Stop();
            _challenges.Clear();
            _busy.Release();
        }
    }

    /// <summary>The account key identifies this server to the authority and is kept between renewals.</summary>
    private ECDsa LoadAccountKey()
    {
        // One key per authority, so that switching between staging and production does not confuse either.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Acme.DirectoryUrl)))[..12];
        var file = Path.Combine(options.DataDirectory, $"acme-account-{id}.pem");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(file)) key.ImportFromPem(File.ReadAllText(file));
        else PrivateFile.Write(file, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
        return key;
    }

    /// <summary>A tiny HTTP server that only answers challenges, running while a request is in progress.</summary>
    private async Task ServeAsync(TcpListener listener, CancellationToken ct)
    {
        const string prefix = "GET /.well-known/acme-challenge/";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var length = 0;
                int read;
                while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token)) > 0)
                {
                    length += read;
                    if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n")) break;
                }
                var line = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n")[0];
                var answer = line.StartsWith(prefix, StringComparison.Ordinal) ? Answer(line[prefix.Length..].Split(' ')[0]) : null;
                var response = answer is null
                    ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), limit.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // A dropped or slow connection must not stop the listener; cancellation ends the loop.
            }
        }
    }
}
