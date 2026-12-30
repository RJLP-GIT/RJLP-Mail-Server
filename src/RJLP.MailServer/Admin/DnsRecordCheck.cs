using System.Net;
using System.Net.Sockets;
using RJLP.MailServer.Mail;

namespace RJLP.MailServer.Admin;

/// <summary>A record the administrator is asked to publish.</summary>
public sealed record DnsRecord(string Name, string Type, string Value);

/// <summary>
/// What the DNS server says about one record: "ok" it is there, "missing" there is nothing, "different" there
/// is something else, "unknown" the question could not be asked.
/// </summary>
public sealed record DnsStatus(string Name, string Type, string Status, string Detail);

/// <summary>Looks up whether the records on the DNS page have been published.</summary>
public static class DnsRecordCheck
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>One answer for each record, in the same order.</summary>
    public static async Task<List<DnsStatus>> RunAsync(IReadOnlyList<DnsRecord> records, string host, DnsLookup dns,
        CancellationToken ct) => [.. await Task.WhenAll(records.Select(record => OneAsync(record, host, dns, ct)))];

    private static async Task<DnsStatus> OneAsync(DnsRecord record, string host, DnsLookup dns, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            var (status, detail) = record.Type switch
            {
                "A" => await AddressAsync(record, dns, limit.Token),
                "MX" => await MxAsync(record, host, dns, limit.Token),
                "CNAME" => await AliasAsync(record, host, dns, limit.Token),
                "SRV" => await ServiceAsync(record, dns, limit.Token),
                _ => await TextAsync(record, dns, limit.Token)
            };
            return new DnsStatus(record.Name, record.Type, status, detail);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException
                                       or ArgumentException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return new DnsStatus(record.Name, record.Type, "unknown", "The DNS server did not answer.");
        }
    }

    private static bool SameName(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private static async Task<List<IPAddress>> Addresses(string name, DnsLookup dns, CancellationToken ct) =>
        [.. await dns.AddressesAsync(name, AddressFamily.InterNetwork, ct),
         .. await dns.AddressesAsync(name, AddressFamily.InterNetworkV6, ct)];

    private static async Task<(string, string)> AddressAsync(DnsRecord record, DnsLookup dns, CancellationToken ct)
    {
        var found = await Addresses(record.Name, dns, ct);
        return found.Count == 0 ? ("missing", "No address record.") : ("ok", $"Points to {string.Join(", ", found)}.");
    }

    private static async Task<(string, string)> MxAsync(DnsRecord record, string host, DnsLookup dns, CancellationToken ct)
    {
        // "." stands for a domain that does not exist, or that says it takes no mail.
        var hosts = (await dns.MxAsync(record.Name, ct)).Where(h => h != ".").ToList();
        if (hosts.Any(h => SameName(h, host))) return ("ok", $"Mail is delivered to {host}.");
        return hosts.Count == 0 ? ("missing", "No MX record.") : ("different", $"Mail goes to {string.Join(", ", hosts)}.");
    }

    // An address record that leads to the same place does the job of the alias.
    private static async Task<(string, string)> AliasAsync(DnsRecord record, string host, DnsLookup dns, CancellationToken ct)
    {
        var aliases = await dns.CnameAsync(record.Name, ct);
        if (aliases.Any(a => SameName(a, host))) return ("ok", $"An alias of {host}.");
        var found = await Addresses(record.Name, dns, ct);
        if (found.Count > 0 && found.Intersect(await Addresses(host, dns, ct)).Any()) return ("ok", $"Points to the same address as {host}.");
        if (aliases.Count > 0) return ("different", $"An alias of {string.Join(", ", aliases)}.");
        return found.Count == 0 ? ("missing", "No record.") : ("different", $"Points to {string.Join(", ", found)}.");
    }

    // The value reads "priority weight port target."
    private static async Task<(string, string)> ServiceAsync(DnsRecord record, DnsLookup dns, CancellationToken ct)
    {
        var wanted = record.Value.Split(' ');
        var found = await dns.SrvAsync(record.Name, ct);
        if (found.Count == 0) return ("missing", "No SRV record.");
        return found.Any(s => s.Port == int.Parse(wanted[2], System.Globalization.CultureInfo.InvariantCulture) && SameName(s.Target, wanted[3]))
            ? ("ok", "Published.")
            : ("different", $"Published as {string.Join(", ", found.Select(s => $"{s.Target} port {s.Port}"))}.");
    }

    // SPF and DMARC may rightly differ from the suggestion; a DKIM record must carry the key in use.
    private static async Task<(string, string)> TextAsync(DnsRecord record, DnsLookup dns, CancellationToken ct)
    {
        var tag = record.Value.Split([';', ' '])[0];
        var found = (await dns.TxtAsync(record.Name, ct)).Where(t => t.StartsWith(tag, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0) return ("missing", $"No {tag} record.");
        // Senders only fetch the policy again when the id changes.
        if (tag.Equals("v=STSv1", StringComparison.OrdinalIgnoreCase) && !found.Any(t => t.Replace(" ", "").Contains(record.Value.Replace(" ", "")[tag.Length..].Trim(';'), StringComparison.Ordinal)))
            return ("different", "The id is not that of the current policy.");
        // Reports only arrive if the record asks for them.
        var reports = record.Value.IndexOf("rua=", StringComparison.Ordinal);
        if (reports >= 0 && !found.Any(t => t.Replace(" ", "").Contains(record.Value[reports..], StringComparison.OrdinalIgnoreCase)))
            return ("different", $"Published, but reports are not sent to the address shown: {found[0]}");
        if (tag.Equals("v=DKIM1", StringComparison.OrdinalIgnoreCase))
        {
            var key = record.Value[record.Value.IndexOf("p=", StringComparison.Ordinal)..];
            return found.Any(t => t.Replace(" ", "").Contains(key, StringComparison.Ordinal))
                ? ("ok", "Published, and matches the key in use.")
                : ("different", "The published key is not the one in use.");
        }
        return found.Count > 1 ? ("different", "Published more than once, which counts as not at all.") : ("ok", $"Published: {found[0]}");
    }
}
