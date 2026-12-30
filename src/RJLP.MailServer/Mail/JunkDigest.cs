using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Once a day tells each mailbox owner what went to Junk Email, with a link that moves a wanted message to the
/// Inbox. A link carries a code only this server can make, and works without signing in.
/// </summary>
public sealed class JunkDigest(MailStore store, ServerOptions options, Delivery delivery, ILogger<JunkDigest> log) : BackgroundService
{
    private const int Most = 50;

    private byte[] Key()
    {
        if (store.GetMeta("digest.key") is { } stored) return Convert.FromHexString(stored);
        var key = RandomNumberGenerator.GetBytes(32);
        store.SetMeta("digest.key", Convert.ToHexString(key));
        return key;
    }

    private string Code(long user, long message) => Convert.ToHexStringLower(
        HMACSHA256.HashData(Key(), Encoding.ASCII.GetBytes($"{user}/{message}")))[..32];

    private string Link(long user, long message) =>
        $"https://{options.Hostname}{(options.Http.HttpsPort is 443 or <= 0 ? "" : ":" + options.Http.HttpsPort)}/junk/release/{user}/{message}/{Code(user, message)}";

    /// <summary>The message a link names, while it is still in Junk Email.</summary>
    public MessageInfo? Find(long user, long message, string code) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(user, message)), Encoding.ASCII.GetBytes(code)) &&
        store.GetMessage(user, message) is { } found && found.FolderId == delivery.JunkFolder(user) ? found : null;

    /// <summary>Moves a message a link names to the Inbox.</summary>
    public bool Release(long user, long message, string code)
    {
        if (Find(user, message, code) is null) return false;
        store.MoveMessage(user, message, store.FolderOfType(user, FolderType.Inbox).Id);
        return true;
    }

    /// <summary>Sends today's summaries that are due.</summary>
    public void Run(DateTime now)
    {
        if (!options.Filtering.JunkDigest) return;
        foreach (var user in store.Users().Where(u => u.Enabled && u.Resource.Length == 0 && !store.IsSharedMailbox(u.Id)))
        {
            var metaKey = $"digest.{user.Id}";
            var since = long.TryParse(store.GetMeta(metaKey), CultureInfo.InvariantCulture, out var ticks)
                ? new DateTime(ticks, DateTimeKind.Utc) : now.AddDays(-1);
            if (now - since < TimeSpan.FromHours(23) && store.GetMeta(metaKey) is not null) continue;
            var junk = store.Messages(user.Id, delivery.JunkFolder(user.Id)).Where(m => m.Received > since)
                .OrderByDescending(m => m.Received).ToList();
            store.SetMeta(metaKey, now.Ticks.ToString(CultureInfo.InvariantCulture));
            if (junk.Count > 0 && !store.IsOverQuota(user)) Send(user, junk);
        }
    }

    private void Send(User user, List<MessageInfo> junk)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var rows = junk.Take(Most).ToList();
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Junk summary", $"postmaster@{Delivery.DomainOf(user.Email)}"));
        message.To.Add(new MailboxAddress(user.DisplayName, user.Email));
        message.Subject = junk.Count == 1 ? "1 message went to Junk Email" : $"{junk.Count} messages went to Junk Email";
        message.Headers.Add("Auto-Submitted", "auto-generated");
        var text = new StringBuilder("These were put in Junk Email. To move one to your Inbox, open its link.\r\n\r\n");
        var html = new StringBuilder("<p>These were put in Junk Email.</p><table>");
        foreach (var m in rows)
        {
            text.Append($"{m.From}\r\n  {m.Subject}\r\n  {Link(user.Id, m.Id)}\r\n\r\n");
            html.Append($"<tr><td>{E(m.From)}</td><td>{E(m.Subject)}</td><td><a href=\"{E(Link(user.Id, m.Id))}\">Move to Inbox</a></td></tr>");
        }
        if (junk.Count > rows.Count) text.Append($"and {junk.Count - rows.Count} more.\r\n");
        html.Append("</table>");
        if (junk.Count > rows.Count) html.Append($"<p>and {junk.Count - rows.Count} more.</p>");
        message.Body = new MultipartAlternative { new TextPart("plain") { Text = text.ToString() }, new TextPart("html") { Text = html.ToString() } };
        using var bytes = new MemoryStream();
        message.WriteCrlf(bytes);
        store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, bytes.ToArray());
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                // In the morning, by the server's clock.
                if (DateTime.Now.Hour is >= 7 and < 12)
                    try { Run(DateTime.UtcNow); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The junk summaries failed"); }
        }
        catch (OperationCanceledException) { }
    }
}
