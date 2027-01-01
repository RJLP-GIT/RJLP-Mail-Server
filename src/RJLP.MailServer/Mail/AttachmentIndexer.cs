using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>After an upgrade or a restore, indexes the mail already here for searching, a little at a time.</summary>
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

            var indexed = 0;
            while ((done = store.IndexForSearch(200)) > 0)
            {
                indexed += done;
                await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken); // let mail through between batches
            }
            if (indexed > 0) log.LogInformation("The search index now holds {Count} older messages", indexed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogError(ex, "Reading older attachments stopped"); }
    }
}
