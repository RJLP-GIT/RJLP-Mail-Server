using System.Text.Json;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>Automatic reply settings. State: 0 off, 1 on, 2 on between Start and End (UTC).</summary>
public sealed record OofSettings(int State = 0, DateTime? Start = null, DateTime? End = null, string InternalMessage = "",
    bool External = false, string ExternalMessage = "", bool KnownOnly = false)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A mailbox's settings.</summary>
    public static OofSettings Load(MailStore store, long userId) =>
        store.OofSettings(userId) is { Length: > 0 } json ? JsonSerializer.Deserialize<OofSettings>(json, Json)! : new OofSettings();

    /// <summary>Checks and stores settings.</summary>
    public void Save(MailStore store, long userId)
    {
        if (State is < 0 or > 2) throw new ArgumentException("Unknown out-of-office state.");
        if (State == 2 && !(Start < End)) throw new ArgumentException("Choose a start and a later end.");
        if ((InternalMessage?.Length ?? 0) > 20_000 || (ExternalMessage?.Length ?? 0) > 20_000)
            throw new ArgumentException("The message is too long.");
        store.SetOofSettings(userId, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>True if replies are being sent at this moment.</summary>
    public bool Active(DateTime utc) => State == 1 || State == 2 && Start <= utc && utc <= End;
}

/// <summary>Sends automatic replies, following the cautions of RFC 3834 so that mail cannot loop.</summary>
public static class OutOfOffice
{
    /// <summary>The reply to send for a delivered message, or null if none should be sent.</summary>
    public static byte[]? Reply(MailStore store, User user, string sender, byte[] raw, bool fromLocalUser)
    {
        var settings = OofSettings.Load(store, user.Id);
        if (!settings.Active(DateTime.UtcNow) || !sender.Contains('@') || store.FindRecipient(sender)?.Id == user.Id) return null;
        var local = sender[..sender.IndexOf('@')].ToLowerInvariant();
        if (local is "mailer-daemon" or "postmaster" or "noreply" or "no-reply" or "donotreply" ||
            local.StartsWith("owner-") || local.EndsWith("-bounces") || local.EndsWith("-request")) return null;

        var message = fromLocalUser ? settings.InternalMessage : settings.External ? settings.ExternalMessage : null;
        if (string.IsNullOrWhiteSpace(message) || !fromLocalUser && settings.KnownOnly && !IsContact(store, user.Id, sender)) return null;

        using var original = EmailData.Parse(raw);
        var headers = original.Headers;
        if (headers["Auto-Submitted"] is { } auto && !auto.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            headers["Precedence"]?.Trim().ToLowerInvariant() is "bulk" or "list" or "junk" ||
            headers["List-Id"] is not null || headers["X-Auto-Response-Suppress"] is not null || headers["X-Loop"] is not null)
            return null;
        // Only mail actually addressed to this person, not copies received through lists or Bcc.
        if (!original.To.Mailboxes.Concat(original.Cc.Mailboxes).Any(a => store.FindRecipient(a.Address)?.Id == user.Id)) return null;
        if (!store.MarkAnswered(user.Id, sender, TimeSpan.FromDays(1))) return null;

        using var reply = new MimeMessage();
        reply.From.Add(new MailboxAddress(user.DisplayName, user.Email));
        reply.To.Add(new MailboxAddress("", sender));
        reply.Subject = "Automatic reply: " + original.Subject;
        reply.Headers.Add("Auto-Submitted", "auto-replied");
        reply.Headers.Add("X-Auto-Response-Suppress", "All");
        if (!string.IsNullOrEmpty(original.MessageId)) reply.InReplyTo = original.MessageId;
        reply.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(user.Email));
        reply.Body = new TextPart("plain") { Text = message };
        using var ms = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        reply.WriteTo(format, ms);
        return ms.ToArray();
    }

    private static bool IsContact(MailStore store, long userId, string address) =>
        store.Folders(userId).Where(f => FolderType.KindOf(f.Type) == FolderKind.Contacts)
            .SelectMany(f => store.Items(userId, f.Id))
            .Any(i => PimData.Parse(i.Data).Any(n => n.Name is "Contacts:Email1Address" or "Contacts:Email2Address" or "Contacts:Email3Address" &&
                                                     n.Value.Contains(address, StringComparison.OrdinalIgnoreCase)));
}
