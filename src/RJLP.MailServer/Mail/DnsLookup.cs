using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RJLP.MailServer.Mail;

/// <summary>The DNS questions the sender checks ask. Tests replace the answers.</summary>
public class DnsLookup(ServerOptions options)
{
    /// <summary>TXT records, each with its strings joined.</summary>
    public virtual async Task<List<string>> TxtAsync(string name, CancellationToken ct) =>
        (await Dns.QueryAsync(name, 16, options.Outbound.DnsServer, ct)).Select(record =>
        {
            var text = new StringBuilder();
            for (var i = 0; i < record.Length; i += record[i] + 1)
                text.Append(Encoding.UTF8.GetString(record, i + 1, Math.Min(record[i], record.Length - i - 1)));
            return text.ToString();
        }).ToList();

    /// <summary>Addresses of one family.</summary>
    public virtual async Task<List<IPAddress>> AddressesAsync(string name, AddressFamily family, CancellationToken ct) =>
        (await Dns.QueryAsync(name, family == AddressFamily.InterNetwork ? 1 : 28, options.Outbound.DnsServer, ct))
            .Where(r => r.Length is 4 or 16).Select(r => new IPAddress(r)).ToList();

    /// <summary>What a name is an alias of.</summary>
    public virtual async Task<List<string>> CnameAsync(string name, CancellationToken ct) =>
        (await Dns.QueryNamesAsync(name, 5, 0, options.Outbound.DnsServer, ct)).Select(r => r.Name).ToList();

    /// <summary>Where a service is found.</summary>
    public virtual async Task<List<(string Target, int Port)>> SrvAsync(string name, CancellationToken ct) =>
        (await Dns.QueryNamesAsync(name, 33, 6, options.Outbound.DnsServer, ct))
            .Select(r => (r.Name, r.Head[4] << 8 | r.Head[5])).ToList();

    /// <summary>Mail hosts, and whether DNSSEC vouches for the answer.</summary>
    public virtual Task<(bool Signed, List<string> Hosts)> SignedMxAsync(string name, CancellationToken ct) =>
        Dns.MxSignedAsync(name, options.Outbound.DnsServer, ct);

    /// <summary>The TLSA records of a mail server, and whether DNSSEC vouches for them.</summary>
    public virtual Task<(bool Signed, List<byte[]> Records)> TlsaAsync(string host, CancellationToken ct) =>
        Dns.QuerySignedAsync("_25._tcp." + host.TrimEnd('.'), 52, options.Outbound.DnsServer, ct);

    /// <summary>Mail hosts in preference order.</summary>
    public virtual Task<List<string>> MxAsync(string name, CancellationToken ct) => Dns.ResolveMxAsync(name, options.Outbound.DnsServer, ct);
}
