using System.Globalization;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>Brings snoozed messages back, and reminds people of mail they asked to be reminded of.</summary>
public sealed class FollowUps(MailStore store, ServerOptions options, ILogger<FollowUps> log) : BackgroundService
{
    /// <summary>The folder snoozed messages wait in.</summary>
    public const string SnoozedFolder = "Snoozed";

    /// <summary>Puts a message away until a time.</summary>
    public void Snooze(long userId, long messageId, DateTime until)
    {
        var message = store.GetMessage(userId, messageId) ?? throw new ArgumentException("No such message.");
        var away = store.Folders(userId).FirstOrDefault(f => f.ParentId == 0 && f.Type == FolderType.UserMail &&
                                                             f.Name.Equals(SnoozedFolder, StringComparison.OrdinalIgnoreCase))?.Id
                   ?? store.CreateFolder(userId, 0, SnoozedFolder);
        // Snoozing again keeps the folder it first came from.
        var from = message.FolderId != away ? message.FolderId
            : store.LaterFor(userId).FirstOrDefault(l => l.MessageId == messageId && l.Kind == "snooze")?.Folder ?? 0;
        store.SetLater(userId, messageId, "snooze", until, from);
        if (message.FolderId != away) store.MoveMessage(userId, messageId, away);
    }

    /// <summary>Does whatever has come due.</summary>
    public void Run(DateTime now)
    {
        foreach (var due in store.DueLater(now))
        {
            // Claimed first, so that a failure does not repeat for ever.
            if (!store.DeleteLater(due.UserId, due.Id) || store.GetMessage(due.UserId, due.MessageId) is not { } message) continue;
            if (due.Kind == "snooze") Wake(due, message);
            else Remind(due, message);
        }
    }

    private void Wake(Later due, MessageInfo message)
    {
        // Someone who has moved it elsewhere has already dealt with it.
        if (store.GetFolder(due.UserId, message.FolderId) is not { Name: SnoozedFolder }) return;
        var back = store.GetFolder(due.UserId, due.Folder)?.Id ?? store.FolderOfType(due.UserId, FolderType.Inbox).Id;
        store.MoveMessage(due.UserId, message.Id, back);
        store.SetRead(due.UserId, message.Id, false);
    }

    private static string Topic(string subject)
    {
        var text = subject.Trim();
        while (text.IndexOf(':') is > 0 and <= 4 and var colon && text[..colon].ToLowerInvariant() is "re" or "fw" or "fwd" or "aw")
            text = text[(colon + 1)..].Trim();
        return text;
    }

    private void Remind(Later due, MessageInfo message)
    {
        if (store.GetUser(due.UserId) is not { } user) return;
        var mine = MailboxAddress.TryParse(message.From, out var from) && store.FindRecipient(from.Address)?.Id == user.Id;
        if (!mine)
        {
            store.SetFlagged(user.Id, message.Id, true);
            store.SetRead(user.Id, message.Id, false);
            return;
        }
        // Something sent: only worth saying if nobody has answered.
        var asked = InternetAddressList.TryParse(message.To, out var list)
            ? list.Mailboxes.Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var answered = store.Folders(user.Id)
            .Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail && f.Type is not (FolderType.Sent or FolderType.Drafts or FolderType.Outbox))
            .SelectMany(f => store.Messages(user.Id, f.Id, message.Received))
            .Any(m => Topic(m.Subject).Equals(Topic(message.Subject), StringComparison.OrdinalIgnoreCase) &&
                      MailboxAddress.TryParse(m.From, out var sender) && asked.Contains(sender.Address));
        if (answered) return;

        var domain = options.Domains.Count > 0 ? options.Domains[0] : options.Hostname;
        using var note = new MimeMessage();
        note.From.Add(new MailboxAddress("Reminder", $"postmaster@{domain}"));
        note.To.Add(new MailboxAddress(user.DisplayName, user.Email));
        note.Subject = $"No reply yet: {message.Subject}";
        note.Body = new TextPart("plain")
        {
            Text = $"You asked to be reminded if nobody answered \"{message.Subject}\", sent to {message.To} on " +
                   $"{message.Received.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. No answer has arrived.\r\n"
        };
        var bytes = new MemoryStream();
        note.WriteCrlf(bytes);
        var id = store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, bytes.ToArray());
        store.SetFlagged(user.Id, id, true);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                try { Run(DateTime.UtcNow); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Reminders failed"); }
        }
        catch (OperationCanceledException) { }
    }
}
