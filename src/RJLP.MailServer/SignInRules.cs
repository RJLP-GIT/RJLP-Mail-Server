using System.Net;
using System.Net.Sockets;

namespace RJLP.MailServer;

/// <summary>
/// Limits where the web pages may be signed in to from, by network and by country. This computer itself is
/// always allowed, so that a mistake can be put right there. The country of an address comes from a list the
/// administrator supplies: lines of "first address,last address,country code", as in DB-IP's free database.
/// </summary>
public sealed class SignInRules
{
    private readonly List<IPNetwork> _networks = [];
    private readonly HashSet<string> _countries = new(StringComparer.OrdinalIgnoreCase);
    private readonly CountryList? _list;

    /// <summary>Why the settings cannot be used, or null.</summary>
    public string? Problem { get; }

    /// <summary>True if anything is limited at all.</summary>
    public bool Limits => _networks.Count > 0 || _countries.Count > 0;

    /// <summary>Reads one area's limits.</summary>
    public SignInRules(IEnumerable<string> networks, IEnumerable<string> countries, string countryFile)
    {
        foreach (var text in networks.Where(t => t.Trim().Length > 0))
        {
            if (Parse(text.Trim()) is { } network) _networks.Add(network);
            else Problem = $"Not a network or address: {text}";
        }
        foreach (var code in countries.Select(c => c.Trim()).Where(c => c.Length > 0))
        {
            if (code.Length == 2 && code.All(char.IsAsciiLetter)) _countries.Add(code.ToUpperInvariant());
            else Problem = $"Countries are two-letter codes such as US or GB, not {code}.";
        }
        if (_countries.Count == 0) return;
        try { _list = CountryList.Load(countryFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Problem = $"The list of countries by address could not be read: {ex.Message}";
        }
    }

    private static IPNetwork? Parse(string text)
    {
        var slash = text.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? text : text[..slash], out var address)) return null;
        var bytes = address.GetAddressBytes();
        var length = bytes.Length * 8;
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], out length) || length < 0 || length > bytes.Length * 8)) return null;
        for (var bit = length; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        return new IPNetwork(new IPAddress(bytes), length);
    }

    private static bool Private(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
               b.Length == 4 && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 169 && b[1] == 254);
    }

    /// <summary>May this address sign in? An address in a listed network may, whatever its country.</summary>
    public bool Allows(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!Limits || IPAddress.IsLoopback(address)) return true;
        if (_networks.Any(n => n.Contains(address))) return true;
        if (_countries.Count == 0) return false;
        // A private address has no country; it is someone on the local network.
        return Private(address) && _networks.Count == 0 || _list?.Country(address) is { } code && _countries.Contains(code);
    }

    private sealed class CountryList
    {
        private static readonly Lock Gate = new();
        private static (string File, DateTime Changed, CountryList List)? _last;
        private (UInt128 From, UInt128 To, string Code)[] _ranges = [];

        public static CountryList Load(string file)
        {
            if (file.Length == 0) throw new ArgumentException("No file is named.");
            var changed = File.GetLastWriteTimeUtc(file);
            lock (Gate)
            {
                if (_last is { } cached && cached.File == file && cached.Changed == changed) return cached.List;
                var ranges = new List<(UInt128, UInt128, string)>();
                foreach (var line in File.ReadLines(file))
                {
                    var parts = line.Split(',');
                    if (parts.Length >= 3 && IPAddress.TryParse(parts[0].Trim('"'), out var from) && IPAddress.TryParse(parts[1].Trim('"'), out var to))
                        ranges.Add((Number(from), Number(to), parts[2].Trim('"', ' ').ToUpperInvariant()));
                }
                if (ranges.Count == 0) throw new InvalidDataException("It holds no lines of the form first,last,country.");
                var list = new CountryList { _ranges = [.. ranges.OrderBy(r => r.Item1)] };
                _last = (file, changed, list);
                return list;
            }
        }

        // IPv4 addresses in their IPv6 form, so that one list holds both.
        private static UInt128 Number(IPAddress address)
        {
            var bytes = (address.AddressFamily == AddressFamily.InterNetwork ? address.MapToIPv6() : address).GetAddressBytes();
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes);
        }

        public string? Country(IPAddress address)
        {
            var value = Number(address);
            var (low, high) = (0, _ranges.Length - 1);
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (value < _ranges[middle].From) high = middle - 1;
                else if (value > _ranges[middle].To) low = middle + 1;
                else return _ranges[middle].Code;
            }
            return null;
        }
    }
}
