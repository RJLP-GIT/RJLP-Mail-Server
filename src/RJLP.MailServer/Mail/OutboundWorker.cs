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
    TlsReporting reports, ILogger<OutboundWorker> log) : BackgroundService
{
    private DateTime _reported;
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(3);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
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
            await SendAsync(message, item.Sender, item.Recipient, ct);
            store.Dequeue(item.Id);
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
                delivery.Bounce(item.Sender, item.Recipient, ex.Message, item.Raw);
            }
            else
            {
                var delay = TimeSpan.FromMinutes(Math.Min(240, 5 * Math.Pow(2, item.Attempts)));
                store.Reschedule(item.Id, delay, ex.Message);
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

    private async Task SendAsync(MimeMessage message, string sender, string recipient, CancellationToken ct)
    {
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
            await client.SendAsync(message, from, to, ct);
            await client.DisconnectAsync(true, ct);
            return;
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
                await client.SendAsync(message, from, to, ct);
                await client.DisconnectAsync(true, ct);
                return;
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

    private sealed class PermanentDeliveryException(string message) : Exception(message);
}
