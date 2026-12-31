using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Imap;

/// <summary>
/// IMAP4rev1 access to mail, for programs that cannot use ActiveSync. Contacts and calendars are not part of
/// IMAP. Port 143 requires STARTTLS before signing in; port 993 is TLS from the start.
/// </summary>
public sealed class ImapServer(ServerOptions options, MailStore store, Authenticator auth, CertificateProvider certificates,
    ChangeNotifier notifier, Sites.SiteHost sites, ILogger<ImapServer> log) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private SemaphoreSlim _slots = new(1);

    /// <summary>The STARTTLS port actually listening, or 0.</summary>
    public int Port { get; private set; }
    /// <summary>The TLS port actually listening, or 0.</summary>
    public int TlsPort { get; private set; }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _slots = new SemaphoreSlim(options.Imap.MaxConnections);
        if (options.IsSite) return Task.CompletedTask;
        Port = Listen(options.Imap.Port, implicitTls: false);
        TlsPort = Listen(options.Imap.TlsPort, implicitTls: true);
        return Task.CompletedTask;
    }

    private int Listen(int port, bool implicitTls)
    {
        if (port == 0) return 0;
        var listener = new TcpListener(IPAddress.Parse(options.Imap.Address), Math.Max(port, 0));
        listener.Start();
        _listeners.Add(listener);
        log.LogInformation("IMAP{Kind} listening on {Endpoint}", implicitTls ? " over TLS" : "", listener.LocalEndpoint);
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
                log.LogDebug("IMAP connection from {Address}{Kind}", remote, implicitTls ? " (TLS)" : "");
                try
                {
                    using (client)
                        await new ImapSession(options, store, auth, certificates, notifier, client, log, sites).RunAsync(implicitTls, _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or FormatException
                                               or System.Security.Authentication.AuthenticationException)
                {
                    log.LogDebug("IMAP connection from {Address} ended: {Error}", remote, ex.Message);
                }
                catch (Exception ex) { log.LogError(ex, "IMAP session failed"); }
                finally
                {
                    log.LogDebug("IMAP connection from {Address} closed", remote);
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
}
