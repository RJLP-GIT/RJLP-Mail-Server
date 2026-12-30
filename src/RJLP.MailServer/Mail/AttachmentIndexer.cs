using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>After an upgrade, reads the attachments of mail already here, a little at a time.</summary>
public sealed class AttachmentIndexer(MailStore store, ILogger<AttachmentIndexer> log) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var total = 0;
            int done;
            do
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                total += done = store.IndexAttachments(25);
            } while (done > 0);
            if (total > 0) log.LogInformation("Attachments of {Count} older messages can now be searched", total);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogError(ex, "Reading older attachments stopped"); }
    }
}
