using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>An authenticated ActiveSync request.</summary>
public sealed class EasContext
{
    /// <summary>The signed-in mailbox.</summary>
    public required User User { get; init; }
    /// <summary>The connecting device.</summary>
    public required Device Device { get; init; }
    /// <summary>Negotiated protocol version, such as "14.1".</summary>
    public required string Version { get; init; }
    /// <summary>The ActiveSync command name.</summary>
    public required string Command { get; init; }
    /// <summary>The underlying HTTP exchange.</summary>
    public required HttpContext Http { get; init; }
    /// <summary>Query parameters, decoded from plain or base64 form.</summary>
    public required Dictionary<string, string> Query { get; init; }
    /// <summary>The raw request body.</summary>
    public required byte[] Body { get; init; }
    /// <summary>The decoded WBXML body, or null if there was none.</summary>
    public WbxmlNode? Request { get; init; }

    /// <summary>True for protocol 12.x, which differs in a few response shapes.</summary>
    public bool IsLegacy => Version.StartsWith("12.", StringComparison.Ordinal);
    /// <summary>True for protocol 16.x.</summary>
    public bool IsV16 => Version.StartsWith("16.", StringComparison.Ordinal);
    /// <summary>Cancelled when the device disconnects.</summary>
    public CancellationToken Aborted => Http.RequestAborted;

    /// <summary>The request document, which must have this root element.</summary>
    public WbxmlNode Require(string name) =>
        Request is { } r && r.Name == name ? r : throw new WbxmlException($"Expected {name}");
}

/// <summary>ServerId of a message: "folderId:messageId".</summary>
public static class ItemId
{
    /// <summary>Builds a ServerId.</summary>
    public static string Format(long folderId, long messageId) => $"{folderId}:{messageId}";

    /// <summary>Splits a ServerId into folder and item ids.</summary>
    public static bool TryParse(string? value, out long folderId, out long messageId)
    {
        folderId = messageId = 0;
        var parts = value?.Split(':');
        return parts is { Length: 2 } && long.TryParse(parts[0], out folderId) && long.TryParse(parts[1], out messageId);
    }
}
