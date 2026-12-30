using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer.Mail;

/// <summary>Just enough DNS to resolve MX records (the framework has no MX API).</summary>
public static class Dns
{
    /// <summary>Returns mail hosts in preference order. Empty means the domain has no MX record.</summary>
    public static async Task<List<string>> ResolveMxAsync(string domain, string server, CancellationToken ct)
    {
        var servers = server.Length > 0 ? [IPAddress.Parse(server)] : SystemServers();
        Exception? last = null;
        foreach (var address in servers)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue);
                var query = BuildQuery(id, domain);
                using var udp = new UdpClient(address.AddressFamily);
                udp.Connect(address, 53);
                await udp.SendAsync(query, timeout.Token);
                var response = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                if (response.Length >= 3 && (response[2] & 0x02) != 0) // truncated: retry over TCP
                    response = await QueryTcpAsync(address, query, timeout.Token);
                return ParseResponse(id, response);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                last = ex;
            }
        }
        throw new IOException($"MX lookup for {domain} failed: {last?.Message ?? "no DNS server configured"}");
    }

    /// <summary>The data of the records of one type for a name. A name that does not exist gives none.</summary>
    public static Task<List<byte[]>> QueryAsync(string name, int type, string server, CancellationToken ct) =>
        AskAsync(name, type, server, (id, response) => ParseRecords(id, type, response), ct);

    /// <summary>
    /// Records that end in a name, such as CNAME and SRV: the first <paramref name="skip"/> bytes of each, and
    /// the name that follows. The name may point elsewhere in the answer, so it is read from the whole of it.
    /// </summary>
    public static Task<List<(byte[] Head, string Name)>> QueryNamesAsync(string name, int type, int skip, string server,
        CancellationToken ct) => AskAsync(name, type, server, (id, response) => ParseNames(id, type, skip, response), ct);

    /// <summary>As <see cref="QueryAsync"/>, and whether the resolver checked the answer's DNSSEC signatures.</summary>
    public static Task<(bool Signed, List<byte[]> Records)> QuerySignedAsync(string name, int type, string server, CancellationToken ct) =>
        AskAsync(name, type, server, (id, response) => (Signed(response), ParseRecords(id, type, response)), ct, signed: true);

    /// <summary>Mail hosts in preference order, and whether that answer was checked.</summary>
    public static Task<(bool Signed, List<string> Hosts)> MxSignedAsync(string name, string server, CancellationToken ct) =>
        AskAsync(name, 15, server, (id, response) => (Signed(response), ParseResponse(id, response)), ct, signed: true);

    private static bool Signed(byte[] response) => response.Length > 3 && (response[3] & 0x20) != 0;

    private static async Task<T> AskAsync<T>(string name, int type, string server, Func<ushort, byte[], T> parse, CancellationToken ct,
        bool signed = false)
    {
        Exception? last = null;
        foreach (var address in server.Length > 0 ? [IPAddress.Parse(server)] : SystemServers())
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue);
                var query = BuildQuery(id, name, type);
                if (signed) query[3] |= 0x20; // say whether it was checked
                using var udp = new UdpClient(address.AddressFamily);
                udp.Connect(address, 53);
                await udp.SendAsync(query, timeout.Token);
                var response = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                if (response.Length >= 3 && (response[2] & 0x02) != 0) response = await QueryTcpAsync(address, query, timeout.Token);
                return parse(id, response);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                last = ex;
            }
        }
        throw new IOException($"DNS lookup for {name} failed: {last?.Message ?? "no DNS server configured"}");
    }

    internal static List<byte[]> ParseRecords(ushort id, int wanted, byte[] data) =>
        Find(id, wanted, data).Select(r => data.AsSpan(r.At, r.Length).ToArray()).ToList();

    internal static List<(byte[] Head, string Name)> ParseNames(ushort id, int wanted, int skip, byte[] data)
    {
        try
        {
            return Find(id, wanted, data).Select(r =>
            {
                var at = r.At + skip;
                return (data.AsSpan(r.At, skip).ToArray(), ReadName(data, ref at));
            }).ToList();
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed DNS response");
        }
    }

    // Where the data of each answer of the wanted type lies.
    private static List<(int At, int Length)> Find(ushort id, int wanted, byte[] data)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(data) != id) throw new InvalidDataException("Mismatched DNS id");
            var rcode = data[3] & 0x0F;
            if (rcode == 3) return [];
            if (rcode != 0) throw new InvalidDataException($"DNS error {rcode}");
            int questions = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
            int answers = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
            var pos = 12;
            for (var i = 0; i < questions; i++)
            {
                ReadName(data, ref pos);
                pos += 4;
            }
            var records = new List<(int At, int Length)>();
            for (var i = 0; i < answers; i++)
            {
                ReadName(data, ref pos);
                int type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
                int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 8));
                pos += 10;
                if (pos + length > data.Length) throw new InvalidDataException("Malformed DNS response");
                if (type == wanted) records.Add((pos, length));
                pos += length;
            }
            return records;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed DNS response");
        }
    }

    private static IPAddress[] SystemServers() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().DnsAddresses)
        .Where(a => !a.IsIPv6SiteLocal)
        .Concat(ResolvConf())
        .Distinct().ToArray();

    private static IEnumerable<IPAddress> ResolvConf()
    {
        if (!File.Exists("/etc/resolv.conf")) yield break;
        foreach (var line in File.ReadLines("/etc/resolv.conf"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1 && parts[0] == "nameserver" && IPAddress.TryParse(parts[1], out var ip)) yield return ip;
        }
    }

    private static async Task<byte[]> QueryTcpAsync(IPAddress server, byte[] query, CancellationToken ct)
    {
        using var tcp = new TcpClient(server.AddressFamily);
        await tcp.ConnectAsync(server, 53, ct);
        var stream = tcp.GetStream();
        var framed = new byte[query.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
        query.CopyTo(framed, 2);
        await stream.WriteAsync(framed, ct);
        var length = new byte[2];
        await stream.ReadExactlyAsync(length, ct);
        var response = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
        await stream.ReadExactlyAsync(response, ct);
        return response;
    }

    internal static byte[] BuildQuery(ushort id, string domain, int type = 15)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[2] = 0x01; // recursion desired
        header[5] = 1;    // one question
        ms.Write(header);
        var ascii = new System.Globalization.IdnMapping().GetAscii(domain.TrimEnd('.'));
        foreach (var label in ascii.Split('.'))
        {
            if (label.Length is 0 or > 63) throw new InvalidDataException("Invalid domain name");
            ms.WriteByte((byte)label.Length);
            ms.Write(Encoding.ASCII.GetBytes(label));
        }
        ms.Write([0, 0, (byte)type, 0, 1]); // root, type, class IN
        return ms.ToArray();
    }

    internal static List<string> ParseResponse(ushort id, byte[] data)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(data) != id) throw new InvalidDataException("Mismatched DNS id");
            var rcode = data[3] & 0x0F;
            if (rcode == 3) return ["."]; // NXDOMAIN: reported like a null MX
            if (rcode != 0) throw new InvalidDataException($"DNS error {rcode}");
            int questions = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
            int answers = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
            var pos = 12;
            for (var i = 0; i < questions; i++)
            {
                ReadName(data, ref pos);
                pos += 4;
            }
            var records = new List<(int Preference, string Host)>();
            for (var i = 0; i < answers; i++)
            {
                ReadName(data, ref pos);
                int type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
                int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 8));
                pos += 10;
                if (type == 15)
                {
                    int preference = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
                    var p = pos + 2;
                    var host = ReadName(data, ref p);
                    records.Add((preference, host.Length == 0 ? "." : host));
                }
                pos += length;
            }
            return records.OrderBy(r => r.Preference).Select(r => r.Host).ToList();
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed DNS response");
        }
    }

    private static string ReadName(byte[] data, ref int pos)
    {
        var labels = new List<string>();
        var p = pos;
        var jumped = false;
        for (var hops = 0; hops < 64; hops++)
        {
            int length = data[p];
            if (length == 0)
            {
                if (!jumped) pos = p + 1;
                return string.Join('.', labels);
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (!jumped) pos = p + 2;
                p = ((length & 0x3F) << 8) | data[p + 1];
                jumped = true;
                continue;
            }
            labels.Add(Encoding.ASCII.GetString(data, p + 1, length));
            p += length + 1;
        }
        throw new InvalidDataException("DNS name loop");
    }
}
