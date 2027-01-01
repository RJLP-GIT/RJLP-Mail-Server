using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Connections;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Behind a load balancer every connection seems to come from the balancer. With the PROXY protocol (versions 1
/// and 2) it says at the start of each connection who is really there. It is believed only from the addresses listed
/// as trusted proxies, and those must always send it.
/// </summary>
public static class ProxyProtocol
{
    private static readonly byte[] Version2 = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];
    private const int LongestVersion1 = 107, LongestVersion2 = 16 + 4096;

    /// <summary>True if a connection from this address has to start with a PROXY header.</summary>
    public static bool Expected(IReadOnlyList<string> proxies, IPAddress from)
    {
        if (proxies.Count == 0) return false;
        if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
        return proxies.Any(p => p.Contains('/') ? IPNetwork.TryParse(p, out var network) && network.Contains(from)
            : IPAddress.TryParse(p, out var one) && one.Equals(from));
    }

    /// <summary>
    /// Reads a header from the start of the bytes. Returns its length, or 0 if there is not all of it yet.
    /// The source is null when the proxy speaks for itself, as in its health checks.
    /// </summary>
    /// <exception cref="IOException">The bytes are not a PROXY header.</exception>
    public static int Parse(ReadOnlySpan<byte> data, out IPEndPoint? source)
    {
        source = null;
        var shared = Math.Min(data.Length, Version2.Length);
        if (data[..shared].SequenceEqual(Version2.AsSpan(0, shared)))
        {
            if (data.Length < 16) return 0;
            var length = 16 + (data[14] << 8 | data[15]);
            if (data[12] >> 4 != 2 || length > LongestVersion2) throw Bad();
            if (data.Length < length) return 0;
            if ((data[12] & 0x0F) == 1) // on behalf of someone; 0 is the proxy itself
            {
                var size = (data[13] >> 4) switch { 1 => 4, 2 => 16, _ => 0 };
                if (size > 0)
                {
                    if (length < 16 + 2 * size + 4) throw Bad();
                    var port = 16 + 2 * size;
                    source = new IPEndPoint(new IPAddress(data.Slice(16, size)), data[port] << 8 | data[port + 1]);
                }
            }
            return length;
        }

        shared = Math.Min(data.Length, 6);
        if (!data[..shared].SequenceEqual("PROXY "u8[..shared])) throw Bad();
        var end = data.IndexOf("\r\n"u8);
        if (end < 0) return data.Length < LongestVersion1 ? 0 : throw Bad();
        if (end + 2 > LongestVersion1) throw Bad();
        var words = Encoding.ASCII.GetString(data[..end]).Split(' ');
        if (words.Length >= 2 && words[1] == "UNKNOWN") return end + 2;
        if (words.Length != 6 || words[1] is not ("TCP4" or "TCP6") || !IPAddress.TryParse(words[2], out var address) ||
            address.AddressFamily != (words[1] == "TCP4" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6) ||
            !ushort.TryParse(words[4], out var from)) throw Bad();
        source = new IPEndPoint(address, from);
        return end + 2;
    }

    private static IOException Bad() => new("A trusted proxy did not begin the connection with a PROXY header.");

    /// <summary>Reads the header from a connection, taking not one byte more. Null means the proxy's own address stands.</summary>
    public static async Task<IPAddress?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var data = new byte[LongestVersion2];
        for (var have = 0; have < data.Length;)
        {
            await stream.ReadExactlyAsync(data.AsMemory(have++, 1), limit.Token);
            if (Parse(data.AsSpan(0, have), out var source) > 0) return source?.Address;
        }
        throw Bad();
    }

    /// <summary>The same for a web connection, before TLS: replaces its remote address with the visitor's.</summary>
    public static async Task ApplyAsync(ConnectionContext connection, IReadOnlyList<string> proxies)
    {
        if (connection.RemoteEndPoint is not IPEndPoint peer || !Expected(proxies, peer.Address)) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var input = connection.Transport.Input;
        while (true)
        {
            var read = await input.ReadAsync(limit.Token);
            var buffered = read.Buffer.Slice(0, Math.Min(read.Buffer.Length, LongestVersion2)).ToArray();
            var length = buffered.Length > 0 ? Parse(buffered, out var source) : Parse([], out source);
            if (length > 0)
            {
                input.AdvanceTo(read.Buffer.GetPosition(length));
                if (source is not null) connection.RemoteEndPoint = source;
                return;
            }
            if (read.IsCompleted) throw Bad();
            input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
        }
    }
}
