using System.Text;
using MimeKit;
using MimeKit.Utils;

namespace RJLP.MailServer.Imap;

/// <summary>
/// The structure of a message as byte ranges of its original content. IMAP clients fetch parts by position and
/// expect exactly the bytes that were received, so nothing is re-serialized.
/// </summary>
public sealed class MimeTree
{
    private const int MaxDepth = 16, MaxParts = 500;

    /// <summary>The whole message.</summary>
    public byte[] Raw { get; private init; } = [];
    /// <summary>Where this part's headers begin.</summary>
    public int Start { get; private init; }
    /// <summary>Where its content begins (after the blank line).</summary>
    public int BodyStart { get; private set; }
    /// <summary>Just past its last byte.</summary>
    public int End { get; private init; }
    /// <summary>Unfolded header fields in order.</summary>
    public List<(string Name, string Value)> Headers { get; } = [];
    /// <summary>The content type.</summary>
    public ContentType Type { get; private set; } = new("text", "plain");
    /// <summary>Parts of a multipart.</summary>
    public List<MimeTree> Parts { get; } = [];
    /// <summary>The message inside a message/rfc822 part.</summary>
    public MimeTree? Message { get; private set; }

    /// <summary>A header's value, or empty.</summary>
    public string Header(string name) => Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";

    /// <summary>Reads the structure of a message.</summary>
    public static MimeTree Parse(byte[] raw)
    {
        var count = 0;
        return Parse(raw, 0, raw.Length, 0, ref count, "text/plain");
    }

    private static MimeTree Parse(byte[] raw, int start, int end, int depth, ref int count, string defaultType)
    {
        var part = new MimeTree { Raw = raw, Start = start, End = end };
        var position = start;
        var field = "";
        part.BodyStart = end;
        while (position < end)
        {
            var next = Array.IndexOf(raw, (byte)'\n', position, end - position);
            var lineEnd = next < 0 ? end : next;
            var length = lineEnd - position - (lineEnd > position && raw[lineEnd - 1] == '\r' ? 1 : 0);
            var line = Encoding.UTF8.GetString(raw, position, length);
            position = next < 0 ? end : next + 1;
            if (line.Length == 0 || line[0] is not (' ' or '\t'))
            {
                part.Add(field);
                field = line;
            }
            else field += line;
            if (line.Length == 0) { part.BodyStart = position; break; }
        }
        part.Add(field);

        part.Type = ContentType.TryParse(part.Header("Content-Type") is { Length: > 0 } text ? text : defaultType, out var type)
            ? type : new ContentType("application", "octet-stream");
        if (depth >= MaxDepth || ++count > MaxParts) return part;
        if (part.Type.MediaType.Equals("multipart", StringComparison.OrdinalIgnoreCase) && part.Type.Boundary is { Length: > 0 } boundary)
        {
            var inner = part.Type.MediaSubtype.Equals("digest", StringComparison.OrdinalIgnoreCase) ? "message/rfc822" : "text/plain";
            var marker = Encoding.UTF8.GetBytes("--" + boundary);
            int? open = null;
            for (var at = part.BodyStart; at < end;)
            {
                var next = Array.IndexOf(raw, (byte)'\n', at, end - at);
                var after = next < 0 ? end : next + 1;
                if (end - at >= marker.Length && raw.AsSpan(at, marker.Length).SequenceEqual(marker))
                {
                    if (open is { } from)
                    {
                        // The line break before a boundary belongs to the boundary.
                        var to = at;
                        if (to > from && raw[to - 1] == '\n') to--;
                        if (to > from && raw[to - 1] == '\r') to--;
                        part.Parts.Add(Parse(raw, from, to, depth + 1, ref count, inner));
                    }
                    var closing = end - at >= marker.Length + 2 && raw[at + marker.Length] == '-' && raw[at + marker.Length + 1] == '-';
                    open = closing ? null : after;
                    if (closing || count > MaxParts) break;
                }
                at = after;
            }
            if (open is { } last && last < end) part.Parts.Add(Parse(raw, last, end, depth + 1, ref count, inner));
        }
        else if (part.Type.IsMimeType("message", "rfc822"))
            part.Message = Parse(raw, part.BodyStart, end, depth + 1, ref count, "text/plain");
        return part;
    }

    private void Add(string line)
    {
        var colon = line.IndexOf(':');
        if (colon > 0) Headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
    }

    /// <summary>The bytes of a section such as "", "HEADER", "TEXT", "2" or "1.2.MIME"; empty if it does not exist.</summary>
    public ReadOnlyMemory<byte> Section(string section)
    {
        ReadOnlyMemory<byte> Range(int from, int to) => Raw.AsMemory(from, Math.Max(0, to - from));
        var tokens = section.Split(' ', 2);
        var path = tokens[0].ToUpperInvariant().Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        var node = this;
        var numbered = false;
        while (path.Count > 0 && int.TryParse(path[0], out var index))
        {
            var container = numbered && node.Message is { } embedded ? embedded : node;
            if (container.Parts.Count > 0)
            {
                if (index < 1 || index > container.Parts.Count) return default;
                node = container.Parts[index - 1];
            }
            else if (index == 1) node = container; // a message that is not multipart has one part: itself
            else return default;
            numbered = true;
            path.RemoveAt(0);
        }
        var what = string.Join('.', path);
        if (what == "") return numbered ? Range(node.BodyStart, node.End) : Range(Start, End);
        if (what == "MIME") return numbered ? Range(node.Start, node.BodyStart) : default;
        var target = numbered ? node.Message : node;
        if (target is null) return default;
        switch (what)
        {
            case "HEADER": return Range(target.Start, target.BodyStart);
            case "TEXT": return Range(target.BodyStart, target.End);
            case "HEADER.FIELDS" or "HEADER.FIELDS.NOT":
                var names = (tokens.Length > 1 ? tokens[1] : "").Trim('(', ')', ' ')
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => n.Trim('"')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var not = what.EndsWith("NOT");
                var text = new StringBuilder();
                foreach (var (name, value) in target.Headers)
                    if (names.Contains(name) != not) text.Append(name).Append(": ").Append(value).Append("\r\n");
                return Encoding.UTF8.GetBytes(text.Append("\r\n").ToString());
            default: return default;
        }
    }

    /// <summary>An IMAP string: quoted when simple, otherwise a literal.</summary>
    public static string Quote(string? value)
    {
        if (value is null) return "NIL";
        if (value.All(c => c is >= ' ' and < (char)127 && c is not ('"' or '\\'))) return "\"" + value + "\"";
        var clean = value.Replace("\r", "").Replace("\n", " ").Replace("\0", "");
        return $"{{{Encoding.UTF8.GetByteCount(clean)}}}\r\n{clean}";
    }

    private static string Optional(string value) => value.Length == 0 ? "NIL" : Quote(value);

    private static string Addresses(string header)
    {
        if (header.Length == 0 || !InternetAddressList.TryParse(header, out var list)) return "NIL";
        var result = new StringBuilder();
        foreach (var box in list.Mailboxes)
        {
            var at = box.Address.LastIndexOf('@');
            var name = string.IsNullOrEmpty(box.Name) ? null
                : Encoding.ASCII.GetString(Rfc2047.EncodeText(Encoding.UTF8, box.Name)).Trim();
            result.Append('(').Append(Quote(name)).Append(" NIL ").Append(Quote(at < 0 ? box.Address : box.Address[..at]))
                .Append(' ').Append(Quote(at < 0 ? "" : box.Address[(at + 1)..])).Append(')');
        }
        return result.Length == 0 ? "NIL" : $"({result})";
    }

    /// <summary>The ENVELOPE of this message.</summary>
    public string Envelope()
    {
        var from = Addresses(Header("From"));
        string Or(string name) => Addresses(Header(name)) is var a && a != "NIL" ? a : from;
        return $"({Optional(Header("Date"))} {Optional(Header("Subject"))} {from} {Or("Sender")} {Or("Reply-To")} " +
               $"{Addresses(Header("To"))} {Addresses(Header("Cc"))} {Addresses(Header("Bcc"))} " +
               $"{Optional(Header("In-Reply-To"))} {Optional(Header("Message-ID"))})";
    }

    private static string Parameters(ParameterList parameters) => parameters.Count == 0 ? "NIL"
        : "(" + string.Join(' ', parameters.Select(p => Quote(p.Name.ToUpperInvariant()) + " " +
              Quote(p.Value.All(char.IsAscii) ? p.Value : Encoding.ASCII.GetString(Rfc2047.EncodeText(Encoding.UTF8, p.Value)).Trim()))) + ")";

    /// <summary>BODY, or with <paramref name="extended"/> BODYSTRUCTURE.</summary>
    public string Structure(bool extended)
    {
        var disposition = ContentDisposition.TryParse(Header("Content-Disposition"), out var d)
            ? $"({Quote(d.Disposition.ToUpperInvariant())} {Parameters(d.Parameters)})" : "NIL";
        if (Parts.Count > 0)
            return "(" + string.Concat(Parts.Select(p => p.Structure(extended))) + " " + Quote(Type.MediaSubtype.ToUpperInvariant()) +
                   (extended ? $" {Parameters(Type.Parameters)} {disposition} NIL NIL" : "") + ")";

        var lines = Raw.AsSpan(BodyStart, End - BodyStart).Count((byte)'\n');
        var encoding = Header("Content-Transfer-Encoding");
        var result = new StringBuilder("(")
            .Append(Quote(Type.MediaType.ToUpperInvariant())).Append(' ').Append(Quote(Type.MediaSubtype.ToUpperInvariant())).Append(' ')
            .Append(Parameters(Type.Parameters)).Append(' ').Append(Optional(Header("Content-ID"))).Append(' ')
            .Append(Optional(Header("Content-Description"))).Append(' ')
            .Append(Quote(encoding.Length == 0 ? "7BIT" : encoding.ToUpperInvariant())).Append(' ').Append(End - BodyStart);
        if (Message is not null)
            result.Append(' ').Append(Message.Envelope()).Append(' ').Append(Message.Structure(extended)).Append(' ').Append(lines);
        else if (Type.MediaType.Equals("text", StringComparison.OrdinalIgnoreCase)) result.Append(' ').Append(lines);
        if (extended) result.Append(" NIL ").Append(disposition).Append(" NIL NIL");
        return result.Append(')').ToString();
    }
}
