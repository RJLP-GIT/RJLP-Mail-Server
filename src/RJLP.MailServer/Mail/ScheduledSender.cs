using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Sends the messages the web interface holds back: those still inside the time allowed for undoing, and those
/// scheduled for later. They wait in the writer's Outbox, so they survive a closed browser or a restart, and
/// moving or deleting one from there cancels it.
/// </summary>
public sealed class ScheduledSender(MailStore store, Delivery delivery, Replication.Replicator replica, ILogger<ScheduledSender> log) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Held a little longer while mail cannot be taken; otherwise it would go back to Drafts.
                if (replica.CanAccept)
                    foreach (var item in store.DueScheduled(20)) Send(item);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Sending held mail failed");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    /// <summary>Sends one held message now, unless it was cancelled meanwhile.</summary>
    public void Send(ScheduledSend item)
    {
        // Claimed first: a failure part way must never send the same message again and again.
        if (!store.Unschedule(item.Id)) return;
        var outbox = store.FolderOfType(item.ActorId, FolderType.Outbox).Id;
        if (store.GetMessage(item.ActorId, item.MessageId) is not { } info || info.FolderId != outbox ||
            store.GetRaw(item.ActorId, item.MessageId) is not { } raw) return;
        try
        {
            var actor = store.GetUser(item.ActorId);
            var from = store.GetUser(item.FromId);
            // Permission to send as someone may have been withdrawn while the message waited.
            if (actor is not { Enabled: true } || from is null || !store.MaySendFor(item.ActorId, item.FromId))
            {
                Return(item, "the sender may no longer send as this address");
                return;
            }

            using var message = EmailData.Parse(raw);
            message.Date = DateTimeOffset.Now;
            var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
                .Select(a => a.Address).Where(a => a.Contains('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var (kept, bytes) = Serialize(message);
            delivery.Route(from.Email, recipients, bytes, from);
            store.AddMessage(from.Id, store.FolderOfType(from.Id, FolderType.Sent).Id, kept, read: true);
            store.DiscardMessage(item.ActorId, item.MessageId);
            log.LogInformation("Sent held mail from {User} to {Count} recipient(s)", from.Email, recipients.Count);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "A held message could not be sent");
            Return(item, ex.Message);
        }
    }

    // Puts the message back where it can be seen and sent again.
    private void Return(ScheduledSend item, string why)
    {
        store.MoveMessage(item.ActorId, item.MessageId, store.FolderOfType(item.ActorId, FolderType.Drafts).Id);
        log.LogWarning("A held message of user {User} was returned to Drafts: {Reason}", item.ActorId, why);
        // Without this the writer would think it had gone.
        if (store.GetUser(item.ActorId) is not { } user) return;
        using var notice = new MimeMessage();
        notice.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{Delivery.DomainOf(user.Email)}"));
        notice.To.Add(new MailboxAddress(user.DisplayName, user.Email));
        notice.Subject = "A message was not sent";
        notice.Body = new TextPart("plain") { Text = $"It is back in your Drafts folder.\r\n\r\nReason: {why}\r\n" };
        using var ms = new MemoryStream();
        notice.WriteCrlf(ms);
        store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, ms.ToArray());
    }

    /// <summary>
    /// The bytes of a message twice: the sender's own copy, and the one delivered, which must not show who was
    /// copied blind.
    /// </summary>
    public static (byte[] Kept, byte[] Delivered) Serialize(MimeMessage message)
    {
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        using var ms = new MemoryStream();
        message.WriteTo(format, ms);
        var kept = ms.ToArray();
        if (message.Bcc.Count == 0) return (kept, kept);
        format.HiddenHeaders.Add(HeaderId.Bcc);
        using var hidden = new MemoryStream();
        message.WriteTo(format, hidden);
        return (kept, hidden.ToArray());
    }
}
