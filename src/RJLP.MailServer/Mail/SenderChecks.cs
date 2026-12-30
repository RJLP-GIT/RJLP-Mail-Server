using System.Net;
using System.Net.Sockets;
using MimeKit;
using MimeKit.Cryptography;

namespace RJLP.MailServer.Mail;

/// <summary>The outcome of one check, named as in an Authentication-Results header.</summary>
public enum CheckResult
{
    /// <summary>The domain publishes nothing to check.</summary>
    None,
    /// <summary>Authorized.</summary>
    Pass,
    /// <summary>Not authorized.</summary>
    Fail,
    /// <summary>Probably not authorized.</summary>
    SoftFail,
    /// <summary>The domain makes no claim.</summary>
    Neutral,
    /// <summary>DNS did not answer.</summary>
    TempError,
    /// <summary>The domain's record is broken.</summary>
    PermError
}

/// <summary>What to do with mail according to the DMARC policy of its From domain.</summary>
public enum DmarcAction
{
    /// <summary>Deliver normally.</summary>
    Deliver,
    /// <summary>Put it in Junk.</summary>
    Junk,
    /// <summary>Refuse it.</summary>
    Reject
}

/// <summary>Results of SPF, DKIM and DMARC for one message.</summary>
public sealed record SenderVerdict(CheckResult Spf, CheckResult Dkim, CheckResult Dmarc, DmarcAction Action, string FromDomain)
{
    /// <summary>The header recording the results.</summary>
    public string Header(string hostname) =>
        $"Authentication-Results: {hostname}; spf={Spf.ToString().ToLowerInvariant()}; dkim={Dkim.ToString().ToLowerInvariant()}; " +
        $"dmarc={Dmarc.ToString().ToLowerInvariant()} header.from={FromDomain}\r\n";
}

/// <summary>Checks that incoming mail really comes from the domain it names: SPF (RFC 7208), DKIM and DMARC.</summary>
public sealed class SenderChecks(DnsLookup dns)
{
    private sealed class Budget
    {
        public int Lookups = 10; // the limit SPF places on one evaluation
    }

    /// <summary>Is <paramref name="address"/> allowed to send for the domain?</summary>
    public async Task<CheckResult> SpfAsync(IPAddress address, string domain, string sender, CancellationToken ct)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        try { return await EvaluateAsync(address, domain, sender, new Budget(), ct); }
        catch (IOException) { return CheckResult.TempError; }
        catch (InvalidDataException) { return CheckResult.TempError; }
    }

    private async Task<CheckResult> EvaluateAsync(IPAddress address, string domain, string sender, Budget budget, CancellationToken ct)
    {
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns) return CheckResult.None;
        var records = (await dns.TxtAsync(domain, ct))
            .Where(t => t.Equals("v=spf1", StringComparison.OrdinalIgnoreCase) || t.StartsWith("v=spf1 ", StringComparison.OrdinalIgnoreCase)).ToList();
        if (records.Count == 0) return CheckResult.None;
        if (records.Count > 1) return CheckResult.PermError;

        string? redirect = null;
        foreach (var term in records[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            if (term.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase)) { redirect = term[9..]; continue; }
            if (term.Contains('=')) continue; // other modifiers
            var result = term[0] switch { '-' => CheckResult.Fail, '~' => CheckResult.SoftFail, '?' => CheckResult.Neutral, _ => CheckResult.Pass };
            var mechanism = term[0] is '+' or '-' or '~' or '?' ? term[1..] : term;
            var cut = mechanism.IndexOfAny([':', '/']);
            var name = (cut < 0 ? mechanism : mechanism[..cut]).ToLowerInvariant();
            var argument = cut >= 0 && mechanism[cut] == ':' ? mechanism[(cut + 1)..] : "";
            var lengths = cut >= 0 && mechanism[cut] == '/' ? mechanism[cut..] : "";
            if (name is "a" or "mx" && argument.IndexOf('/') is >= 0 and var slash) (argument, lengths) = (argument[..slash], argument[slash..]);
            // Macros are rare; a term using them is skipped rather than half understood.
            if (argument.Contains('%')) continue;
            var target = argument.Length > 0 ? argument : domain;

            bool matched;
            switch (name)
            {
                case "all": matched = true; break;
                case "ip4" or "ip6": matched = InNetwork(address, argument); break;
                case "a" or "mx" or "include" or "exists":
                    if (--budget.Lookups < 0) return CheckResult.PermError;
                    if (name == "include")
                    {
                        var inner = await EvaluateAsync(address, target, sender, budget, ct);
                        if (inner is CheckResult.TempError) return inner;
                        if (inner is CheckResult.PermError or CheckResult.None) return CheckResult.PermError;
                        matched = inner == CheckResult.Pass;
                    }
                    else if (name == "exists") matched = (await dns.AddressesAsync(target, AddressFamily.InterNetwork, ct)).Count > 0;
                    else
                    {
                        var hosts = name == "mx" ? (await dns.MxAsync(target, ct)).Where(h => h != ".").Take(10).ToList() : [target];
                        var parts = lengths.Split('/', StringSplitOptions.RemoveEmptyEntries);
                        var bits = address.AddressFamily == AddressFamily.InterNetwork
                            ? lengths.StartsWith("//") ? "32" : parts.ElementAtOrDefault(0) ?? "32"
                            : lengths.StartsWith("//") ? parts.ElementAtOrDefault(0) ?? "128" : parts.ElementAtOrDefault(1) ?? "128";
                        matched = false;
                        foreach (var host in hosts)
                            foreach (var found in await dns.AddressesAsync(host, address.AddressFamily, ct))
                                matched |= InNetwork(address, $"{found}/{bits}");
                    }
                    break;
                case "ptr": matched = false; break; // deprecated and unreliable
                default: return CheckResult.PermError;
            }
            if (matched) return result;
        }
        if (redirect is null) return CheckResult.Neutral;
        if (--budget.Lookups < 0 || redirect.Contains('%')) return CheckResult.PermError;
        var redirected = await EvaluateAsync(address, redirect, sender, budget, ct);
        return redirected == CheckResult.None ? CheckResult.PermError : redirected;
    }

    private static bool InNetwork(IPAddress address, string network)
    {
        var slash = network.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? network : network[..slash], out var prefix) || prefix.AddressFamily != address.AddressFamily)
            return false;
        var (a, p) = (address.GetAddressBytes(), prefix.GetAddressBytes());
        var bits = a.Length * 8;
        if (slash >= 0 && (!int.TryParse(network[(slash + 1)..], out bits) || bits < 0 || bits > a.Length * 8)) return false;
        for (var i = 0; bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : 0xFF << (8 - bits) & 0xFF;
            if ((a[i] & mask) != (p[i] & mask)) return false;
        }
        return true;
    }

    internal sealed class Resolver(DnsLookup dns) : IDnsResolver
    {
        public DnsTxtResponse QueryTxt(string name, CancellationToken cancellationToken) =>
            QueryTxtAsync(name, cancellationToken).GetAwaiter().GetResult();

        public async Task<DnsTxtResponse> QueryTxtAsync(string name, CancellationToken cancellationToken)
        {
            try { return new DnsTxtResponse(await dns.TxtAsync(name.TrimEnd('.'), cancellationToken)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                return new DnsTxtResponse(DnsQueryStatus.TemporaryFailure);
            }
        }
    }

    private static Dictionary<string, string> Tags(string value) => value.Split(';')
        .Select(t => t.Split('=', 2)).Where(t => t.Length == 2)
        .GroupBy(t => t[0].Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());

    /// <summary>The domains whose signatures on the message are valid, and the overall result.</summary>
    private async Task<(CheckResult Result, List<string> Domains)> DkimAsync(MimeMessage message, CancellationToken ct)
    {
        var verifier = new DkimVerifier(new Resolver(dns));
        var good = new List<string>();
        var headers = message.Headers.Where(h => h.Id == HeaderId.DkimSignature).Take(5).ToList();
        foreach (var header in headers)
        {
            try
            {
                var result = await verifier.VerifyAsync(message, header, ct);
                // A signature over only part of the body would let anyone append to the message.
                if (result.Status == DkimSignatureStatus.Pass && result.BodyCoverage == DkimBodyCoverage.Full &&
                    Tags(header.Value).GetValueOrDefault("d") is { } domain)
                    good.Add(domain.ToLowerInvariant());
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { } // a signature that cannot be checked is not valid
        }
        return (headers.Count == 0 ? CheckResult.None : good.Count > 0 ? CheckResult.Pass : CheckResult.Fail, good);
    }

    /// <summary>The DMARC record for a domain, or the closest parent's, and where it was found.</summary>
    private async Task<(Dictionary<string, string> Tags, string Domain)?> PolicyAsync(string domain, CancellationToken ct)
    {
        var labels = domain.Split('.');
        for (var skip = 0; skip <= labels.Length - 2 && skip < 6; skip++)
        {
            var name = string.Join('.', labels[skip..]);
            var record = (await dns.TxtAsync("_dmarc." + name, ct)).FirstOrDefault(t => t.StartsWith("v=DMARC1", StringComparison.Ordinal));
            if (record is not null) return (Tags(record), name);
        }
        return null;
    }

    private static bool Within(string domain, string parent) =>
        domain.Equals(parent, StringComparison.OrdinalIgnoreCase) || domain.EndsWith("." + parent, StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs all three checks on a message received from another server.</summary>
    public async Task<SenderVerdict> CheckAsync(IPAddress address, string helo, string sender, byte[] raw, CancellationToken ct)
    {
        var envelopeDomain = sender.Contains('@') ? Delivery.DomainOf(sender) : helo.ToLowerInvariant();
        var spf = await SpfAsync(address, envelopeDomain, sender, ct);

        using var message = Eas.EmailData.Parse(raw);
        var (dkim, signers) = await DkimAsync(message, ct);
        var authors = message.From.Mailboxes.ToList();
        // More than one author, or none, leaves DMARC nothing to protect.
        if (authors.Count != 1 || !authors[0].Address.Contains('@') || Uri.CheckHostName(Delivery.DomainOf(authors[0].Address)) != UriHostNameType.Dns)
            return new SenderVerdict(spf, dkim, CheckResult.None, DmarcAction.Deliver, "");
        var from = Delivery.DomainOf(authors[0].Address);

        try
        {
            if (await PolicyAsync(from, ct) is not { } policy) return new SenderVerdict(spf, dkim, CheckResult.None, DmarcAction.Deliver, from);
            bool Aligned(string domain, string strictness) => policy.Tags.GetValueOrDefault(strictness) == "s"
                ? domain.Equals(from, StringComparison.OrdinalIgnoreCase)
                : Within(domain, policy.Domain);
            if (spf == CheckResult.Pass && Aligned(envelopeDomain, "aspf") || signers.Any(d => Aligned(d, "adkim")))
                return new SenderVerdict(spf, dkim, CheckResult.Pass, DmarcAction.Deliver, from);
            if (spf == CheckResult.TempError) return new SenderVerdict(spf, dkim, CheckResult.TempError, DmarcAction.Deliver, from);
            var tag = from != policy.Domain && policy.Tags.ContainsKey("sp") ? "sp" : "p";
            var action = policy.Tags.GetValueOrDefault(tag)?.ToLowerInvariant() switch
            {
                "reject" => DmarcAction.Reject, "quarantine" => DmarcAction.Junk, _ => DmarcAction.Deliver
            };
            return new SenderVerdict(spf, dkim, CheckResult.Fail, action, from);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return new SenderVerdict(spf, dkim, CheckResult.TempError, DmarcAction.Deliver, from);
        }
    }
}
