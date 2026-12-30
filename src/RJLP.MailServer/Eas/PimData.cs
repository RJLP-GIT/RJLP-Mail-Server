using System.Text;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>
/// Contacts and events are stored exactly as ActiveSync describes them, so that fields this server does
/// not understand (recurrence exceptions, attendees, pictures...) survive the round trip between devices.
/// </summary>
public static class PimData
{
    private const string Root = "AirSync:ApplicationData";
    private const string BodyName = "AirSyncBase:Body";

    /// <summary>Encodes fields for storage.</summary>
    public static byte[] Serialize(IEnumerable<WbxmlNode> fields) => WbxmlCodec.Encode(new WbxmlNode(Root, fields.ToList()));
    /// <summary>Decodes stored fields.</summary>
    public static List<WbxmlNode> Parse(byte[] data) => WbxmlCodec.Decode(data).Children;

    /// <summary>
    /// Applies a device's update to a stored item. A device sends the whole item, except for "ghosted"
    /// elements it does not handle, which must be kept. Which those are depends on the Supported list it
    /// sent with its first sync (MS-ASCMD 2.2.3.179):
    /// no list - nothing is ghosted, omitted means deleted;
    /// empty list - everything omitted is kept;
    /// otherwise - listed elements are deleted when omitted, others are kept.
    /// The notes body is always kept when omitted, because losing it cannot be undone.
    /// </summary>
    public static List<WbxmlNode> Merge(IReadOnlyList<WbxmlNode> stored, IReadOnlyList<WbxmlNode> update, List<string>? supported)
    {
        var sent = update.Select(n => n.Name).ToHashSet();
        bool Keep(string name) => name == BodyName ||
                                  supported is not null && (supported.Count == 0 || !supported.Contains(name));
        return update.Where(HasValue).Concat(stored.Where(n => !sent.Contains(n.Name) && Keep(n.Name))).ToList();
    }

    /// <summary>An empty element from a device means the field was cleared.</summary>
    public static bool HasValue(WbxmlNode n) => n.Children.Count > 0 || !string.IsNullOrEmpty(n.Text) || n.Opaque is { Length: > 0 };

    /// <summary>The notes text of an item, or an empty string.</summary>
    public static string Notes(IEnumerable<WbxmlNode> fields) =>
        fields.FirstOrDefault(f => f.Name == BodyName)?.Str("AirSyncBase:Data") ?? "";

    /// <summary>A plain-text notes body.</summary>
    public static WbxmlNode Body(string text) => new(BodyName,
        new WbxmlNode("AirSyncBase:Type", 1), new WbxmlNode("AirSyncBase:Data", text));

    /// <summary>Builds the ApplicationData to send to a device, truncating the notes if it asked for that.</summary>
    public static WbxmlNode ApplicationData(string element, byte[] data, BodyOptions options)
    {
        var result = new WbxmlNode(element);
        foreach (var field in Parse(data))
        {
            if (field.Name != BodyName)
            {
                result.Add(field);
                continue;
            }
            var bytes = Encoding.UTF8.GetBytes(field.Str("AirSyncBase:Data") ?? "");
            var limit = options.Preferences.FirstOrDefault(p => p.Type == 1)?.TruncationSize;
            var length = limit is { } max && bytes.Length > max ? max : bytes.Length;
            while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80) length--; // whole characters only
            var body = new WbxmlNode(BodyName, new WbxmlNode("AirSyncBase:Type", 1),
                new WbxmlNode("AirSyncBase:EstimatedDataSize", bytes.Length));
            if (length < bytes.Length) body.Add(new WbxmlNode("AirSyncBase:Truncated", true));
            result.Add(body.Add(new WbxmlNode("AirSyncBase:Data", Encoding.UTF8.GetString(bytes, 0, length))));
        }
        return result;
    }
}
