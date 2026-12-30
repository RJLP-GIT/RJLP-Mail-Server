namespace RJLP.MailServer.Wbxml;

/// <summary>Translates between element names and WBXML code page tokens.</summary>
public static partial class CodePages
{
    private static readonly Dictionary<string, (byte Page, byte Token)> ByName;

    // A static constructor runs after the field initializers of every part of this class, including Table.
    static CodePages() => ByName = BuildByName();

    private static Dictionary<string, (byte, byte)> BuildByName()
    {
        var map = new Dictionary<string, (byte, byte)>(StringComparer.Ordinal);
        for (var page = 0; page < Table.Length; page++)
            foreach (var (token, tag) in Table[page].Tags)
                map[$"{Table[page].Name}:{tag}"] = ((byte)page, (byte)token);
        return map;
    }

    /// <summary>The code page and token of a "Page:Tag" name.</summary>
    public static (byte Page, byte Token) Lookup(string name) =>
        ByName.TryGetValue(name, out var v) ? v : throw new WbxmlException($"Unknown element {name}");

    /// <summary>The name of a token.</summary>
    public static string NameOf(int page, int token)
    {
        if (page >= 0 && page < Table.Length)
            foreach (var (t, tag) in Table[page].Tags)
                if (t == token) return $"{Table[page].Name}:{tag}";
        throw new WbxmlException($"Unknown token 0x{token:X2} on code page {page}");
    }
}
