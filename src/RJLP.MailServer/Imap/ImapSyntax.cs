using System.Text;

namespace RJLP.MailServer.Imap;

/// <summary>One argument of an IMAP command: a word or string, or a parenthesized list.</summary>
public sealed record Token(byte[] Bytes, List<Token>? List = null)
{
    /// <summary>The text of a word or string.</summary>
    public string Text => Encoding.UTF8.GetString(Bytes);
    /// <summary>The text in upper case, for keywords.</summary>
    public string Upper => Text.ToUpperInvariant();
}

/// <summary>Command parsing, sequence sets and mailbox name encoding.</summary>
public static class ImapSyntax
{
    /// <summary>
    /// Splits a command into tokens. <paramref name="literals"/> holds the data of each {n} marker, in order.
    /// </summary>
    public static List<Token> Tokenize(string line, Queue<byte[]> literals)
    {
        var stack = new Stack<List<Token>>();
        var current = new List<Token>();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (c == ' ') i++;
            else if (c == '(')
            {
                if (stack.Count > 16) throw new FormatException("Lists are nested too deeply.");
                stack.Push(current);
                current = [];
                i++;
            }
            else if (c == ')')
            {
                if (stack.Count == 0) throw new FormatException("Unbalanced parentheses.");
                var list = current;
                current = stack.Pop();
                current.Add(new Token([], list));
                i++;
            }
            else if (c == '"')
            {
                var text = new StringBuilder();
                for (i++; i < line.Length && line[i] != '"'; i++)
                    text.Append(line[i] == '\\' && i + 1 < line.Length ? line[++i] : line[i]);
                if (i >= line.Length) throw new FormatException("Unterminated string.");
                i++;
                current.Add(new Token(Encoding.UTF8.GetBytes(text.ToString())));
            }
            else if (c == '\0')
            {
                current.Add(new Token(literals.Dequeue()));
                i++;
            }
            else
            {
                var start = i;
                var bracket = false;
                for (; i < line.Length && (bracket || line[i] is not (' ' or '(' or ')')); i++)
                    if (line[i] == '[') bracket = true;
                    else if (line[i] == ']') bracket = false;
                current.Add(new Token(Encoding.UTF8.GetBytes(line[start..i])));
            }
        }
        return stack.Count == 0 ? current : throw new FormatException("Unbalanced parentheses.");
    }

    /// <summary>Whether a number is in a set such as "1,3:5,9:*", where * is <paramref name="largest"/>.</summary>
    public static Func<long, bool> Set(string set, long largest)
    {
        var ranges = set.Split(',').Select(part =>
        {
            var ends = part.Split(':');
            long Value(string s) => s == "*" ? largest : long.TryParse(s, out var n) && n > 0 ? n : throw new FormatException("Bad sequence set.");
            var a = Value(ends[0]);
            var b = ends.Length > 1 ? Value(ends[1]) : a;
            return (Low: Math.Min(a, b), High: Math.Max(a, b));
        }).ToList();
        return n => ranges.Any(r => n >= r.Low && n <= r.High);
    }

    /// <summary>Encodes a mailbox name in IMAP's modified UTF-7.</summary>
    public static string EncodeName(string name)
    {
        var result = new StringBuilder();
        for (var i = 0; i < name.Length;)
        {
            if (name[i] is >= ' ' and <= '~')
            {
                result.Append(name[i] == '&' ? "&-" : name[i].ToString());
                i++;
                continue;
            }
            var start = i;
            while (i < name.Length && name[i] is < ' ' or > '~') i++;
            var bytes = Encoding.BigEndianUnicode.GetBytes(name[start..i]);
            result.Append('&').Append(Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', ',')).Append('-');
        }
        return result.ToString();
    }

    /// <summary>Decodes modified UTF-7.</summary>
    public static string DecodeName(string name)
    {
        var result = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var end = name[i] == '&' ? name.IndexOf('-', i + 1) : -1;
            if (end < 0) { result.Append(name[i]); continue; }
            if (end == i + 1) result.Append('&');
            else
            {
                var base64 = name[(i + 1)..end].Replace(',', '/');
                result.Append(Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='))));
            }
            i = end;
        }
        return result.ToString();
    }
}
