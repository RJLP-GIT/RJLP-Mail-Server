using System.Buffers.Binary;

namespace RJLP.MailServer.Eas;

/// <summary>Parses the plain or base64-encoded query string of MS-ASHTTP.</summary>
public static class EasQuery
{
    private static readonly string[] Commands =
    [
        "Sync", "SendMail", "SmartForward", "SmartReply", "GetAttachment", "", "", "", "", "FolderSync", "FolderCreate",
        "FolderDelete", "FolderUpdate", "MoveItems", "GetItemEstimate", "MeetingResponse", "Search", "Settings", "Ping",
        "ItemOperations", "Provision", "ResolveRecipients", "ValidateCert"
    ];

    /// <summary>Returns the request parameters whichever way they were encoded.</summary>
    public static Dictionary<string, string> Parse(HttpRequest request)
    {
        var raw = request.QueryString.Value?.TrimStart('?') ?? "";
        // Base64 only ever contains '=' as trailing padding; a plain query always has one before the end.
        if (raw.Length > 0 && !raw.Replace("%3D", "=", StringComparison.OrdinalIgnoreCase).TrimEnd('=').Contains('='))
            return Decode(Convert.FromBase64String(Uri.UnescapeDataString(raw)));
        return request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }

    internal static Dictionary<string, string> Decode(byte[] data)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pos = 0;
        ReadOnlySpan<byte> Take(int count)
        {
            if (count > data.Length - pos) throw new FormatException("Truncated query");
            pos += count;
            return data.AsSpan(pos - count, count);
        }
        var version = Take(1)[0];
        result["ProtocolVersion"] = $"{version / 10}.{version % 10}";
        var command = Take(1)[0];
        result["Cmd"] = command < Commands.Length ? Commands[command] : "";
        Take(2); // locale
        result["DeviceId"] = Convert.ToHexString(Take(Take(1)[0]));
        var key = Take(Take(1)[0]);
        if (key.Length == 4) result["PolicyKey"] = BinaryPrimitives.ReadUInt32LittleEndian(key).ToString();
        result["DeviceType"] = System.Text.Encoding.ASCII.GetString(Take(Take(1)[0]));
        while (pos < data.Length)
        {
            var tag = Take(1)[0];
            var value = Take(Take(1)[0]);
            var name = tag switch { 0 => "AttachmentName", 1 => "CollectionId", 3 => "ItemId", 4 => "LongId", 6 => "Occurrence", 7 => "Options", 8 => "User", _ => "" };
            if (name == "Options") result["SaveInSent"] = value.Length > 0 && (value[0] & 1) != 0 ? "T" : "F";
            else if (name.Length > 0) result[name] = System.Text.Encoding.UTF8.GetString(value);
        }
        return result;
    }
}
