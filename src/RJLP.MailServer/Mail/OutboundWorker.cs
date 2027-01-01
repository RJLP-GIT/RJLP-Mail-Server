using System.Security.Cryptography.X509Certificates;
using RJLP.MailServer.Storage;
using MailKit;
using MailStore = RJLP.MailServer.Storage.MailStore;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MimeKit.Cryptography;

namespace RJLP.MailServer.Mail;

/// <summary>Delivers queued mail, through a smart host or directly to the recipient's MX, with retry.</summary>
public sealed class OutboundWorker(MailStore store, Delivery delivery, ServerOptions options, ArcSealing arc, DnsLookup dns,
    TlsReporting reports, Replication.Replicator replica, ILogger<OutboundWorker> log) : BackgroundService
{
    private DateTime _reported;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(3);
    private static readonly TimeSpan WarnAfter = TimeSpan.FromHours(4);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Nothing goes out while a standby might be taking over, or has: it would go out twice.
                if (replica.CanAccept)
                    foreach (var item in store.DueQueue(20)) await ProcessAsync(item, stoppingToken);
                if (DateTime.UtcNow - _reported > TimeSpan.FromHours(1))
                {
                    _reported = DateTime.UtcNow;
                    await reports.SendDueAsync(_reported, stoppingToken);
                }
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Outbound queue processing failed");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    private async Task ProcessAsync(QueueItem item, CancellationToken ct)
    {
        TraceOrigin.Address = item.Origin;
        try
        {
            using var message = await MimeMessage.LoadAsync(new MemoryStream(item.Raw), ct);
            // Our own people's mail only: not what is forwarded or passed on by a list.
            if (item.Sender.Length > 0 && delivery.IsLocalDomain(Delivery.DomainOf(item.Sender)) && !message.Headers.Contains("List-Id") &&
                !message.Headers.Contains("X-Loop") && message.From.Mailboxes.Any(m => delivery.IsLocalDomain(Delivery.DomainOf(m.Address))))
                ServerSignature.AddDisclaimer(message, options.Outbound.Disclaimer);
            message.Prepare(EncodingConstraint.SevenBit);
            Sign(message, item.Sender);
            // Passed on by a rule or a list: the next server's own checks may now fail.
            if (item.Sender.Length > 0 && delivery.IsLocalDomain(Delivery.DomainOf(item.Sender)) &&
                (message.Headers.Contains("List-Id") || message.Headers.Contains("X-Loop")))
                await arc.SealAsync(message, Delivery.DomainOf(item.Sender), ct);
            var confirms = await SendAsync(message, item, ct);
            store.Dequeue(item.Id);
            // Asked to be told of arrival, and the next server will not do it: say how far it got.
            if (item.Asked.HasFlag(Notify.Success) && !confirms)
                delivery.Report(item.Sender, item.Recipient, ReportAction.Relayed, "2.0.0", "", item.Raw, outside: true);
            log.LogInformation("Sent mail from <{Sender}> to <{Recipient}>", item.Sender, item.Recipient);
            store.Trace(item.Sender, item.Recipient, Delivery.Describe(item.Raw), "sent", "accepted by the receiving server", "outgoing");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var permanent = ex is SmtpCommandException { StatusCode: >= (SmtpStatusCode)500 } or PermanentDeliveryException;
            var expired = DateTime.UtcNow - new DateTime(item.CreatedTicks, DateTimeKind.Utc) > GiveUpAfter;
            if (permanent || expired)
            {
                store.Dequeue(item.Id);
                delivery.Bounce(item.Sender, item.Recipient, ex.Message, item.Raw,
                    permanent ? (ex as SmtpCommandException)?.StatusCode is SmtpStatusCode.MailboxUnavailable ? "5.1.1" : "5.0.0" : "4.4.7",
                    item.Asked);
            }
            else
            {
                var delay = TimeSpan.FromMinutes(Math.Min(240, 5 * Math.Pow(2, item.Attempts)));
                store.Reschedule(item.Id, delay, ex.Message);
                // After some hours of trying, the sender hears once that it has not gone yet.
                if (!item.Warned && DateTime.UtcNow - new DateTime(item.CreatedTicks, DateTimeKind.Utc) > WarnAfter &&
                    DeliveryRequest.Delays(item.Asked))
                {
                    delivery.Report(item.Sender, item.Recipient, ReportAction.Delayed, "4.4.7", ex.Message, item.Raw, outside: false);
                    store.MarkQueueWarned(item.Id);
                }
                log.LogWarning("Delivery to <{Recipient}> deferred: {Error}", item.Recipient, ex.Message);
                store.Trace(item.Sender, item.Recipient, Delivery.Describe(item.Raw), "deferred", ex.Message, "outgoing");
            }
        }
    }

    private void Sign(MimeMessage message, string sender)
    {
        var o = options.Outbound;
        if (o.DkimSelector.Length == 0 || o.DkimKeyFile.Length == 0 || sender.Length == 0) return;
        var signer = new DkimSigner(o.DkimKeyFile, Delivery.DomainOf(sender), o.DkimSelector)
        {
            SignatureAlgorithm = DkimSignatureAlgorithm.RsaSha256,
            HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
            BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed
        };
        signer.Sign(message, [HeaderId.From, HeaderId.To, HeaderId.Subject, HeaderId.Date, HeaderId.MessageId]);
    }

    // True if the server that took the message will itself confirm delivery when asked to.
    private async Task<bool> SendAsync(MimeMessage message, QueueItem item, CancellationToken ct)
    {
        var (sender, recipient) = (item.Sender, item.Recipient);
        var from = sender.Length == 0 ? new MailboxAddress("", "") : MailboxAddress.Parse(sender);
        var to = new[] { MailboxAddress.Parse(recipient) };
        var o = options.Outbound;

        if (o.SmartHost.Length > 0)
        {
            using var client = new SmtpClient { LocalDomain = options.Hostname, Timeout = 60_000 };
            var security = o.SmartHostPort == 465 ? SecureSocketOptions.SslOnConnect
                : o.SmartHostUser.Length > 0 ? SecureSocketOptions.StartTls : SecureSocketOptions.StartTlsWhenAvailable;
            await client.ConnectAsync(o.SmartHost, o.SmartHostPort, security, ct);
            if (o.SmartHostUser.Length > 0) await client.AuthenticateAsync(o.SmartHostUser, o.SmartHostPassword, ct);
            var confirming = client.Capabilities.Contains(SmtpCapability.Dsn);
            await client.SendAsync(Request(message, from, to, item.Asked), ct);
            await client.DisconnectAsync(true, ct);
            return confirming;
        }

        var domain = Delivery.DomainOf(recipient);
        var signed = false;
        List<string> hosts;
        if (o.Dane) (signed, hosts) = await dns.SignedMxAsync(domain, ct);
        else hosts = await dns.MxAsync(domain, ct);
        var counted = !message.Headers.Contains(TlsReporting.Marker);
        if (hosts is ["."]) throw new PermanentDeliveryException($"Domain {domain} does not accept mail.");
        if (hosts.Count == 0) hosts.Add(domain); // RFC 5321: fall back to the address record

        Exception? last = null;
        foreach (var host in hosts.Take(5))
        {
            IReadOnlyList<byte[]>? tlsa = null;
            var refused = false;
            try
            {
                // Only answers DNSSEC vouches for count: anyone could have made up the others. A lookup that
                // fails leaves the message waiting, rather than sending it unprotected.
                if (signed)
                {
                    var found = await dns.TlsaAsync(host, ct);
                    if (found.Signed && found.Records.Count > 0) tlsa = found.Records;
                }
                using var client = new SmtpClient { LocalDomain = options.Hostname, Timeout = 60_000 };
                // Opportunistic TLS between mail servers: certificates are frequently not verifiable.
                client.ServerCertificateValidationCallback = (_, _, _, _) => true;
                if (tlsa is not null)
                {
                    client.CheckCertificateRevocation = false;
                    if (tlsa.Any(Dane.Usable))
                        client.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
                        {
                            if (certificate is not X509Certificate2 leaf) return false;
                            var sent = chain?.ChainElements.Select(e => e.Certificate).ToList() ?? [leaf];
                            var allowed = Dane.Allows(tlsa, leaf, sent, errors);
                            refused = !allowed;
                            return allowed;
                        };
                }
                await client.ConnectAsync(host, 25, tlsa is null ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.StartTls, ct);
                if (counted) reports.Record(domain, host, tlsa, client.IsSecure ? "" : "starttls-not-supported");
                var confirms = client.Capabilities.Contains(SmtpCapability.Dsn);
                await client.SendAsync(Request(message, from, to, item.Asked), ct);
                await client.DisconnectAsync(true, ct);
                return confirms;
            }
            catch (Exception ex) when (ex is not OperationCanceledException &&
                                       ex is not SmtpCommandException { StatusCode: >= (SmtpStatusCode)500 })
            {
                last = ex;
                if (counted && (refused || ex is SslHandshakeException || tlsa is not null && ex is NotSupportedException))
                    reports.Record(domain, host, tlsa, refused ? "validation-failure"
                        : ex is NotSupportedException ? "starttls-not-supported" : "validation-failure");
            }
        }
        throw last!;
    }

    // Passes on what the sender asked to be told, which only servers that understand it receive.
    private static SmtpSendRequest Request(MimeMessage message, MailboxAddress from, MailboxAddress[] to, Notify asked)
    {
        var request = new SmtpSendRequest(message, from, to);
        if (asked == Notify.Default) return request;
        DeliveryStatusNotification wanted = default;
        if (asked.HasFlag(Notify.Success)) wanted |= DeliveryStatusNotification.Success;
        if (asked.HasFlag(Notify.Failure)) wanted |= DeliveryStatusNotification.Failure;
        if (asked.HasFlag(Notify.Delay)) wanted |= DeliveryStatusNotification.Delay;
        request.DeliveryStatusNotifications = asked.HasFlag(Notify.Never) ? DeliveryStatusNotification.Never : wanted;
        return request;
    }

    private sealed class PermanentDeliveryException(string message) : Exception(message);
}
