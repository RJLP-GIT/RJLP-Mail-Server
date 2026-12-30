namespace RJLP.MailServer.Wbxml;

/// <summary>Element of an ActiveSync document. Names are "CodePage:Tag", e.g. "AirSync:SyncKey".</summary>
public sealed class WbxmlNode
{
    /// <summary>"Page:Tag" name.</summary>
    public string Name { get; }
    /// <summary>Inline text content.</summary>
    public string? Text { get; set; }
    /// <summary>Binary content.</summary>
    public byte[]? Opaque { get; set; }
    /// <summary>Child elements in order.</summary>
    public List<WbxmlNode> Children { get; } = [];

    /// <summary>Creates an element; content may be nodes, sequences, text, numbers, booleans or bytes.</summary>
    public WbxmlNode(string name, params object?[] content)
    {
        Name = name;
        Add(content);
    }

    /// <summary>Appends content and returns this element.</summary>
    public WbxmlNode Add(params object?[] content)
    {
        foreach (var item in content)
        {
            switch (item)
            {
                case null: break;
                case WbxmlNode n: Children.Add(n); break;
                case IEnumerable<WbxmlNode> many: Children.AddRange(many); break;
                case object?[] nested: Add(nested); break;
                case byte[] b: Opaque = b; break;
                case string s: Text = s; break;
                case bool flag: Text = flag ? "1" : "0"; break;
                case IFormattable f: Text = f.ToString(null, System.Globalization.CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException($"Unsupported content {item.GetType()}");
            }
        }
        return this;
    }

    /// <summary>Text value, also accepting opaque data as UTF-8.</summary>
    public string Value => Text ?? (Opaque is null ? "" : System.Text.Encoding.UTF8.GetString(Opaque));

    /// <summary>The first child with this name.</summary>
    public WbxmlNode? Child(string name) => Children.FirstOrDefault(c => c.Name == name);
    /// <summary>All children with this name.</summary>
    public IEnumerable<WbxmlNode> All(string name) => Children.Where(c => c.Name == name);
    /// <summary>Text of a named child.</summary>
    public string? Str(string name) => Child(name)?.Value;
    /// <summary>Integer value of a named child.</summary>
    public int Int(string name, int fallback = 0) => int.TryParse(Str(name), out var v) ? v : fallback;
    /// <summary>True if a child with this name exists.</summary>
    public bool Has(string name) => Child(name) is not null;
}
