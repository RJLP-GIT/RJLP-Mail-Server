using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>
/// The words inside a message's attachments, so that search can find them: text files, Word, Excel, PowerPoint
/// and OpenDocument files, and PDFs that hold real text. Scanned and encrypted documents give nothing. Every
/// size is capped, as anyone can send anything.
/// </summary>
public static partial class AttachmentText
{
    private const int MostText = 200_000, MostFile = 10 * 1024 * 1024, MostUnpacked = 20 * 1024 * 1024;

    /// <summary>The text of all the attachments it can read. Never throws.</summary>
    public static string Of(MimeMessage message)
    {
        var text = new StringBuilder();
        var seen = 0;
        foreach (var part in message.BodyParts.OfType<MimePart>().Where(p => p.IsAttachment || p.FileName is { Length: > 0 }))
        {
            if (++seen > 20 || text.Length >= MostText) break;
            var name = part.FileName ?? "";
            text.Append(name).Append('\n');
            try
            {
                if (part.Content is null) continue;
                using var content = new Capped(MostFile);
                part.Content.DecodeTo(content);
                text.Append(Read(Path.GetExtension(name).ToLowerInvariant(), content.ToArray())).Append('\n');
            }
            // A damaged or oversized file is simply not searchable.
            catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException or ArgumentException or
                                       NotSupportedException or OverflowException or RegexMatchTimeoutException) { }
        }
        return text.Length > MostText ? text.ToString(0, MostText) : text.ToString();
    }

    private static string Read(string extension, byte[] file) => extension switch
    {
        ".txt" or ".csv" or ".log" or ".md" or ".json" or ".xml" or ".ics" or ".vcf" => Encoding.UTF8.GetString(file),
        ".htm" or ".html" => Plain(Encoding.UTF8.GetString(file)),
        ".docx" => Zipped(file, n => n.StartsWith("word/", StringComparison.Ordinal) && n.EndsWith(".xml", StringComparison.Ordinal) &&
                                     (n.Contains("document") || n.Contains("header") || n.Contains("footer") || n.Contains("notes"))),
        ".xlsx" => Zipped(file, n => n == "xl/sharedStrings.xml" || n.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)),
        ".pptx" => Zipped(file, n => n.StartsWith("ppt/slides/slide", StringComparison.Ordinal) || n.StartsWith("ppt/notesSlides/", StringComparison.Ordinal)),
        ".odt" or ".ods" or ".odp" => Zipped(file, n => n == "content.xml"),
        ".pdf" => Pdf(file),
        _ => ""
    };

    [GeneratedRegex("</(w:p|a:p|text:p|text:h|row|si|p|div|tr|li)>|<br[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Breaks();

    [GeneratedRegex("<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    // Tags go without a space, so that a word split between two runs of formatting stays one word.
    private static string Plain(string markup) => WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(markup, " "), ""));

    private static string Zipped(byte[] file, Func<string, bool> wanted)
    {
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        var text = new StringBuilder();
        var room = MostUnpacked;
        foreach (var entry in zip.Entries.Where(e => wanted(e.FullName)).Take(200))
        {
            if (room <= 0 || text.Length >= MostText) break;
            using var stream = entry.Open();
            var bytes = Take(stream, room);
            room -= bytes.Length;
            text.Append(Plain(Encoding.UTF8.GetString(bytes))).Append('\n');
        }
        return text.ToString();
    }

    private static byte[] Take(Stream stream, int most)
    {
        var result = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while (result.Length < most && (read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, most - result.Length))) > 0)
            result.Write(buffer, 0, read);
        return result.ToArray();
    }

    private sealed class Capped(int most) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > most) throw new InvalidDataException("Too large to index.");
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > most) throw new InvalidDataException("Too large to index.");
            base.Write(buffer);
        }
    }

    // ---- PDF ----

    [GeneratedRegex(@"(\d+)\s+\d+\s+obj\b(.*?)endobj", RegexOptions.Singleline, 2000)]
    private static partial Regex Objects();

    [GeneratedRegex(@"/([A-Za-z][A-Za-z0-9_+\-.]*)\s+(\d+)\s+\d+\s+R", RegexOptions.None, 2000)]
    private static partial Regex References();

    [GeneratedRegex(@"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>(?:\s*<([0-9A-Fa-f]+)>)?", RegexOptions.None, 2000)]
    private static partial Regex Mapping();

    [GeneratedRegex(@"/([^\s/\[\]()<>]+)\s+[\d.]+\s+Tf|\((?:\\.|[^\\()])*\)|<[0-9A-Fa-f\s]*>|\bT[dDm*]\b|\bET\b|\]|\[|-?[\d.]+", RegexOptions.Singleline, 2000)]
    private static partial Regex Tokens();

    // Enough of PDF to find its words: unpacks the streams, learns each font's character map, and reads what
    // the pages draw. Text kept in object streams' fonts, or drawn as pictures, is not found.
    private static string Pdf(byte[] file)
    {
        // One byte to one character, so positions in the text are positions in the file.
        var all = Encoding.Latin1.GetString(file);
        var objects = new Dictionary<int, (string Head, string? Stream)>();
        var room = MostUnpacked;
        foreach (Match match in Objects().Matches(all))
        {
            var body = match.Groups[2].Value;
            var at = body.IndexOf("stream", StringComparison.Ordinal);
            var head = at < 0 ? body : body[..at];
            string? stream = null;
            var end = body.LastIndexOf("endstream", StringComparison.Ordinal);
            if (at >= 0 && end > at && room > 0 && !head.Contains("/Image"))
            {
                var start = at + 6;
                if (start < end && body[start] == '\r') start++;
                if (start < end && body[start] == '\n') start++;
                var raw = Encoding.Latin1.GetBytes(body[start..end]);
                if (head.Contains("/FlateDecode"))
                {
                    try
                    {
                        using var inflate = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
                        stream = Encoding.Latin1.GetString(Take(inflate, room));
                    }
                    catch (InvalidDataException) { }
                }
                else if (!head.Contains("/Filter")) stream = Encoding.Latin1.GetString(raw);
                room -= stream?.Length ?? 0;
            }
            if (int.TryParse(match.Groups[1].Value, out var number)) objects[number] = (head, stream);
        }

        // Font name, as pages use it, to the character map of that font.
        var maps = new Dictionary<int, (Dictionary<int, string> Map, int Width)>();
        var fonts = new Dictionary<string, (Dictionary<int, string> Map, int Width)>();
        var headings = objects.Values.Select(o => o.Head).Concat(objects.Values.Where(o => o.Head.Contains("/ObjStm")).Select(o => o.Stream ?? ""));
        foreach (var head in headings)
            foreach (Match reference in References().Matches(head))
            {
                if (fonts.ContainsKey(reference.Groups[1].Value) || !objects.TryGetValue(int.Parse(reference.Groups[2].Value), out var font)) continue;
                var at = font.Head.IndexOf("/ToUnicode", StringComparison.Ordinal);
                if (at < 0) continue;
                var target = font.Head[(at + 10)..].TrimStart().Split(' ')[0];
                if (!int.TryParse(target, out var number)) continue;
                if (!maps.TryGetValue(number, out var map))
                    maps[number] = map = CharacterMap(objects.GetValueOrDefault(number).Stream ?? "");
                fonts[reference.Groups[1].Value] = map;
            }

        var text = new StringBuilder();
        foreach (var (_, stream) in objects.Values)
        {
            if (text.Length >= MostText) break;
            if (stream is null || !stream.Contains("BT") || stream.Contains("beginbfchar") || stream.Contains("beginbfrange")) continue;
            (Dictionary<int, string> Map, int Width) font = default;
            var inArray = false;
            foreach (Match token in Tokens().Matches(stream))
            {
                var value = token.Value;
                if (value[0] == '/') font = fonts.GetValueOrDefault(token.Groups[1].Value);
                else if (value[0] == '(') Show(text, Literal(value), font);
                else if (value[0] == '<') Show(text, Hex(value), font);
                else if (value == "[") inArray = true;
                else if (value == "]") inArray = false;
                else if (value[0] is 'T' or 'E') text.Append(' ');
                // A wide gap inside a line of text is a space.
                else if (inArray && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var shift) && shift < -180)
                    text.Append(' ');
                if (text.Length >= MostText) break;
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    private static void Show(StringBuilder text, byte[] codes, (Dictionary<int, string> Map, int Width) font)
    {
        if (font.Map is null)
        {
            foreach (var code in codes) if (code >= ' ') text.Append((char)code);
            return;
        }
        for (var i = 0; i + font.Width <= codes.Length; i += font.Width)
        {
            var code = font.Width == 2 ? codes[i] << 8 | codes[i + 1] : codes[i];
            if (font.Map.TryGetValue(code, out var letters)) text.Append(letters);
        }
    }

    private static (Dictionary<int, string>, int) CharacterMap(string cmap)
    {
        var map = new Dictionary<int, string>();
        var width = 1;
        static string Letters(string hex) => Encoding.BigEndianUnicode.GetString(Convert.FromHexString(hex.Length % 4 == 0 ? hex : hex.PadLeft(4, '0')));
        foreach (var (begin, end, range) in new[] { ("beginbfchar", "endbfchar", false), ("beginbfrange", "endbfrange", true) })
            for (var at = cmap.IndexOf(begin, StringComparison.Ordinal); at >= 0; at = cmap.IndexOf(begin, at + begin.Length, StringComparison.Ordinal))
            {
                var stop = cmap.IndexOf(end, at, StringComparison.Ordinal);
                if (stop < 0) break;
                foreach (var line in cmap[(at + begin.Length)..stop].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Mapping().Match(line) is not { Success: true } m || m.Groups[1].Length > 4 || m.Groups[2].Length > 512) continue;
                    if (m.Groups[1].Length > 2) width = 2;
                    var first = Convert.ToInt32(m.Groups[1].Value, 16);
                    if (!range) { map[first] = Letters(m.Groups[2].Value); continue; }
                    if (!m.Groups[3].Success || m.Groups[2].Length > 4 || m.Groups[3].Length > 4) continue;
                    var last = Convert.ToInt32(m.Groups[2].Value, 16);
                    var letter = Convert.ToInt32(m.Groups[3].Value, 16);
                    for (var code = first; code <= last && map.Count < 70_000; code++, letter++)
                        map[code] = ((char)letter).ToString();
                }
            }
        return (map, width);
    }

    private static byte[] Literal(string token)
    {
        var bytes = new List<byte>(token.Length);
        for (var i = 1; i < token.Length - 1; i++)
        {
            var c = token[i];
            if (c != '\\') { bytes.Add((byte)c); continue; }
            c = token[++i];
            if (c is >= '0' and <= '7')
            {
                var value = c - '0';
                for (var k = 0; k < 2 && token[i + 1] is >= '0' and <= '7'; k++) value = value * 8 + token[++i] - '0';
                bytes.Add((byte)value);
            }
            else if (c is not ('\r' or '\n')) bytes.Add((byte)(c switch { 'n' or 'r' or 't' => ' ', _ => c }));
        }
        return [.. bytes];
    }

    private static byte[] Hex(string token)
    {
        var digits = string.Concat(token.Where(char.IsAsciiHexDigit));
        return Convert.FromHexString(digits.Length % 2 == 0 ? digits : digits + "0");
    }
}
