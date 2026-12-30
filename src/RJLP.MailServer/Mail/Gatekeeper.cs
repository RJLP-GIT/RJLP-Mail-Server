using System.Net;
using System.Net.Sockets;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mail;

/// <summary>Turns away unwanted mail from other servers before it is sent: blocklists and greylisting.</summary>
public sealed class Gatekeeper(MailStore store, DnsLookup dns, ServerOptions options, ILogger<Gatekeeper> log)
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(5);

    /// <summary>The SMTP reply that refuses this recipient, or null to accept.</summary>
    public async Task<string?> CheckAsync(IPAddress address, string sender, string recipient, CancellationToken ct)
    {
        var filtering = options.Filtering;
        if (filtering.Blocklists.Count == 0 && !filtering.Greylisting) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (Local(address) || store.IpRule(address) == true || store.SenderRule(0, sender) == true) return null;

        foreach (var zone in filtering.Blocklists)
            if (await ListedAsync(address, zone, ct))
            {
                log.LogInformation("Refused mail from {Address}: listed by {Zone}", address, zone);
                return $"550 5.7.1 Your address is listed by {zone}";
            }

        if (!filtering.Greylisting) return null;
        // By network, as large senders retry from a neighbouring machine.
        var bytes = address.GetAddressBytes();
        var network = Convert.ToHexString(bytes, 0, bytes.Length == 4 ? 3 : 8);
        var now = DateTime.UtcNow;
        var first = store.Greylisted($"{network}|{sender}|{recipient}".ToLowerInvariant(), now);
        return now - first >= Wait ? null : "451 4.7.1 Greylisted, please try again in a few minutes";
    }

    private async Task<bool> ListedAsync(IPAddress address, string zone, CancellationToken ct)
    {
        var bytes = address.GetAddressBytes();
        var reversed = bytes.Length == 4
            ? string.Join('.', bytes.Reverse())
            : string.Join('.', Convert.ToHexStringLower(bytes).Reverse());
        try
        {
            // Answers in 127.255.255.0/24 mean the list will not answer this resolver, not that the address is listed.
            return (await dns.AddressesAsync($"{reversed}.{zone}", AddressFamily.InterNetwork, ct))
                .Any(a => a.GetAddressBytes() is [127, var b, var c, _] && !(b == 255 && c == 255));
        }
        // A list that cannot be asked must not stop the mail.
        catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or OperationCanceledException or TimeoutException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogDebug("Blocklist {Zone} did not answer: {Error}", zone, ex.Message);
            return false;
        }
    }

    private static bool Local(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
               b.Length == 4 && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 169 && b[1] == 254);
    }
}
