using System.Text;
using MimeKit;
using MimeKit.Cryptography;

namespace RJLP.MailServer.Mail;

/// <summary>
/// ARC (RFC 8617). Forwarding breaks the checks the next server makes on a message, so what this server found
/// when the message arrived is recorded and signed, for that server to take into account.
/// </summary>
public sealed class ArcSealing(ServerOptions options, DnsLookup dns, ILogger<ArcSealing> log)
{
    private static readonly HeaderId[] Signed =
        [HeaderId.From, HeaderId.To, HeaderId.Cc, HeaderId.Subject, HeaderId.Date, HeaderId.MessageId, HeaderId.ContentType];

    /// <summary>Adds a seal to a message that is being passed on for a domain of ours.</summary>
    public async Task SealAsync(MimeMessage message, string domain, CancellationToken ct)
    {
        var o = options.Outbound;
        if (o.DkimSelector.Length == 0 || o.DkimKeyFile.Length == 0) return;
        // Only what this server checked on arrival has anything worth recording.
        if (Ours(message) is not { } results) return;
        try
        {
            if (message.Headers.Any(h => h.Id == HeaderId.ArcSeal))
            {
                var chain = await new ArcVerifier(new SenderChecks.Resolver(dns)).VerifyAsync(message, ct);
                results.Results.Add(new AuthenticationMethodResult("arc",
                    chain.Chain == ArcSignatureValidationResult.Pass ? "pass" : "fail"));
            }
            new Signer(o.DkimKeyFile, domain, o.DkimSelector, results).Sign(message, Signed, ct);
        }
        // Without the seal the message is still sent, as it was before.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Could not add an ARC seal for {Domain}: {Error}", domain, ex.Message);
        }
    }

    // The header this server wrote. Any claiming its name were removed from the message when it came in.
    private AuthenticationResults? Ours(MimeMessage message)
    {
        foreach (var header in message.Headers.Where(h => h.Id == HeaderId.AuthenticationResults))
            if (AuthenticationResults.TryParse(Encoding.UTF8.GetBytes(header.Value), out var parsed) &&
                parsed.AuthenticationServiceIdentifier.Equals(options.Hostname, StringComparison.OrdinalIgnoreCase))
                return parsed;
        return null;
    }

    private sealed class Signer(string keyFile, string domain, string selector, AuthenticationResults results)
        : ArcSigner(keyFile, domain, selector, DkimSignatureAlgorithm.RsaSha256)
    {
        protected override AuthenticationResults GenerateArcAuthenticationResults(FormatOptions format, MimeMessage message,
            CancellationToken cancellationToken) => results;

        protected override Task<AuthenticationResults> GenerateArcAuthenticationResultsAsync(FormatOptions format, MimeMessage message,
            CancellationToken cancellationToken) => Task.FromResult(results);
    }
}
