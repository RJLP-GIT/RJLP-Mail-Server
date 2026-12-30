using System.Globalization;
using System.Text;

namespace RJLP.MailServer.Dav;

/// <summary>One line of an iCalendar or vCard object. The value is as written, still escaped.</summary>
public sealed record VProperty(string Name, string Value, Dictionary<string, string> Parameters)
{
    /// <summary>A parameter's value, or an empty string.</summary>
    public string Param(string name) => Parameters.GetValueOrDefault(name) ?? "";
    /// <summary>The value as text.</summary>
    public string Text => VObject.Unescape(Value);
}

/// <summary>A BEGIN...END block of an iCalendar (RFC 5545) or vCard (RFC 6350) object.</summary>
public sealed class VObject(string name)
{
    /// <summary>VCALENDAR, VEVENT, VCARD and so on.</summary>
    public string Name { get; } = name;
    /// <summary>The block's own lines.</summary>
    public List<VProperty> Properties { get; } = [];
    /// <summary>Blocks inside it.</summary>
    public List<VObject> Children { get; } = [];

    /// <summary>The first property of a name.</summary>
    public VProperty? Get(string name) => Properties.FirstOrDefault(p => p.Name == name);
    /// <summary>Its text, or an empty string.</summary>
    public string Text(string name) => Get(name)?.Text ?? "";

    /// <summary>Adds a property whose value is already in its written form.</summary>
    public VObject Add(string name, string value, params (string Key, string Value)[] parameters)
    {
        Properties.Add(new VProperty(name, value, parameters.ToDictionary(p => p.Key, p => p.Value)));
        return this;
    }

    /// <summary>Adds a text property, unless the text is empty.</summary>
    public VObject AddText(string name, string? value, params (string Key, string Value)[] parameters) =>
        string.IsNullOrEmpty(value) ? this : Add(name, Escape(value), parameters);

    /// <summary>Escapes a text value.</summary>
    public static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n")
        .Replace("\r", "\\n").Replace(";", "\\;").Replace(",", "\\,");

    /// <summary>Reverses <see cref="Escape"/>.</summary>
    public static string Unescape(string value) => string.Join("\0", Split(value, '\0'));

    /// <summary>Splits at a separator that is not escaped, and unescapes each part.</summary>
    public static List<string> Split(string value, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length) current.Append(value[++i] is 'n' or 'N' ? '\n' : value[i]);
            else if (value[i] == separator && separator != '\0')
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else current.Append(value[i]);
        }
        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>The outermost block of some text, or null if it is not a complete object.</summary>
    public static VObject? Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "").Split('\n');
        var open = new Stack<VObject>();
        foreach (var line in lines)
        {
            if (Line(line.TrimEnd('\r')) is not { } property) continue;
            if (property.Name == "BEGIN")
            {
                if (open.Count > 5) return null;
                var block = new VObject(property.Value.Trim().ToUpperInvariant());
                if (open.Count > 0) open.Peek().Children.Add(block);
                open.Push(block);
            }
            else if (property.Name == "END")
            {
                if (open.Count == 0) return null;
                var done = open.Pop();
                if (open.Count == 0) return done;
            }
            else if (open.Count > 0) open.Peek().Properties.Add(property);
        }
        return null;
    }

    private static VProperty? Line(string line)
    {
        var quoted = false;
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (!quoted && line[i] is ';' or ':')
            {
                parts.Add(line[start..i]);
                start = i + 1;
                if (line[i] != ':') continue;
                var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in parts.Skip(1))
                {
                    var equals = part.IndexOf('=');
                    // vCard 2.1 writes types without a name; repeated parameters are joined.
                    var (key, value) = equals > 0 ? (part[..equals], part[(equals + 1)..].Replace("\"", "")) : ("TYPE", part);
                    parameters[key] = parameters.TryGetValue(key, out var earlier) ? earlier + "," + value : value;
                }
                // A group prefix ("item1.TEL") does not change what the property is.
                var name = parts[0][(parts[0].LastIndexOf('.') + 1)..].ToUpperInvariant();
                return new VProperty(name, line[start..], parameters);
            }
        }
        return null;
    }

    /// <summary>The object as text, with long lines folded.</summary>
    public override string ToString()
    {
        var result = new StringBuilder();
        Write(result);
        return result.ToString();
    }

    private void Write(StringBuilder result)
    {
        Fold(result, "BEGIN:" + Name);
        foreach (var p in Properties)
        {
            var line = new StringBuilder(p.Name);
            foreach (var (key, value) in p.Parameters)
            {
                var clean = value.Replace("\"", "'").ReplaceLineEndings(" ");
                line.Append(';').Append(key).Append('=')
                    .Append(clean.IndexOfAny([';', ':']) >= 0 || key == "CN" ? $"\"{clean}\"" : clean);
            }
            line.Append(':').Append(new string(p.Value.Where(c => !char.IsControl(c)).ToArray()));
            Fold(result, line.ToString());
        }
        foreach (var child in Children) child.Write(result);
        Fold(result, "END:" + Name);
    }

    // Lines longer than 75 octets are folded, without splitting a character.
    private static void Fold(StringBuilder result, string line)
    {
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > 73)
            {
                result.Append("\r\n ");
                octets = 1;
            }
            result.Append(rune.ToString());
            octets += rune.Utf8SequenceLength;
        }
        result.Append("\r\n");
    }

    /// <summary>A date or date-time property as UTC; null if it cannot be read.</summary>
    public static DateTime? Time(VProperty? property, string? value = null)
    {
        if (property is null) return null;
        var text = (value ?? property.Value).Trim();
        if (DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return DateTime.SpecifyKind(day, DateTimeKind.Utc);
        if (!DateTime.TryParseExact(text.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        var zone = !text.EndsWith('Z') && TimeZoneInfo.TryFindSystemTimeZoneById(property.Param("TZID"), out var found)
            ? found : TimeZoneInfo.Utc;
        time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(time)) time = time.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(time, zone);
    }
}
