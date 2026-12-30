using System.Text;

namespace RJLP.MailServer.Mapi;

/// <summary>Reads the text out of the compressed rich text Outlook writes (MS-OXRTFCP).</summary>
internal static class RichText
{
    // What the decompressor's window holds before the first byte is read.
    private const string Prebuffered =
        "{\\rtf1\\ansi\\mac\\deff0\\deftab720{\\fonttbl;}{\\f0\\fnil \\froman \\fswiss \\fmodern \\fscript \\fdecor MS Sans SerifSymbolArialTimes New RomanCourier{\\colortbl\\red0\\green0\\blue0\r\n\\par \\pard\\plain\\f0\\fs20\\b\\i\\u\\tab\\tx";
    private const int Compressed = 0x75465A4C, Plain = 0x414C454D, Limit = 256 * 1024;

    /// <summary>The rich text, or an empty string if the data is not what it should be.</summary>
    public static string Decompress(byte[] data)
    {
        if (data.Length < 16) return "";
        var kind = BitConverter.ToInt32(data, 8);
        var size = (int)Math.Min(BitConverter.ToUInt32(data, 4), Limit);
        if (kind == Plain) return Encoding.Latin1.GetString(data, 16, Math.Min(size, data.Length - 16));
        if (kind != Compressed) return "";

        var window = new byte[4096];
        var write = Encoding.Latin1.GetBytes(Prebuffered, window);
        var output = new List<byte>(size);
        var at = 16;
        while (at < data.Length && output.Count < size)
        {
            int control = data[at++];
            for (var bit = 0; bit < 8 && at < data.Length && output.Count < size; bit++)
            {
                if ((control & 1 << bit) == 0)
                {
                    output.Add(data[at]);
                    window[write] = data[at++];
                    write = (write + 1) % 4096;
                    continue;
                }
                if (at + 1 >= data.Length) return Encoding.Latin1.GetString([.. output]);
                var reference = data[at] << 8 | data[at + 1];
                at += 2;
                var from = reference >> 4;
                if (from == write) return Encoding.Latin1.GetString([.. output]); // the end
                for (var i = 0; i < (reference & 0xF) + 2; i++)
                {
                    var value = window[(from + i) % 4096];
                    output.Add(value);
                    window[write] = value;
                    write = (write + 1) % 4096;
                }
            }
        }
        return Encoding.Latin1.GetString([.. output]);
    }

    /// <summary>The words of a rich text document, without its formatting, font list or colours.</summary>
    public static string ToPlain(string rtf)
    {
        var text = new StringBuilder();
        var skipping = new Stack<bool>();
        var skip = false;
        for (var i = 0; i < rtf.Length; i++)
        {
            var c = rtf[i];
            if (c == '{') skipping.Push(skip);
            else if (c == '}') skip = skipping.Count > 0 && skipping.Pop();
            else if (c != '\\')
            {
                if (!skip && c is not ('\r' or '\n')) text.Append(c);
            }
            else if (i + 1 < rtf.Length && !char.IsAsciiLetter(rtf[i + 1]))
            {
                var symbol = rtf[++i];
                if (symbol == '*') skip = true; // a group readers may ignore
                else if (symbol == '\'' && i + 2 < rtf.Length)
                {
                    if (!skip && byte.TryParse(rtf.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                        text.Append((char)b);
                    i += 2;
                }
                else if (!skip && symbol is '\\' or '{' or '}') text.Append(symbol);
            }
            else
            {
                var start = ++i;
                while (i < rtf.Length && char.IsAsciiLetter(rtf[i])) i++;
                var word = rtf[start..i];
                var digits = i;
                if (i < rtf.Length && rtf[i] == '-') i++;
                while (i < rtf.Length && char.IsAsciiDigit(rtf[i])) i++;
                var number = rtf[digits..i];
                if (i >= rtf.Length || rtf[i] != ' ') i--; // one space belongs to the word
                if (word is "fonttbl" or "colortbl" or "stylesheet" or "info" or "pict") skip = true;
                else if (skip) continue;
                else if (word is "par" or "line" or "tab") text.Append(' ');
                else if (word == "u" && short.TryParse(number, out var code))
                {
                    text.Append((char)(ushort)code);
                    if (i + 1 < rtf.Length && rtf[i + 1] == '?') i++; // the stand-in for readers without Unicode
                }
            }
        }
        return text.ToString();
    }
}
