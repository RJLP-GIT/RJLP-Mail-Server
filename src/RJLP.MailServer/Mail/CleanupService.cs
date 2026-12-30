using RJLP.MailServer.Storage;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>Once an hour: removes mail past its retention period, empties old Deleted Items and Junk where that is wanted, and removes expired file links.</summary>
public sealed class CleanupService(MailStore store, ServerOptions options, ILogger<CleanupService> log) : BackgroundService
{
    /// <summary>Where files sent as links are kept.</summary>
    public static string LinkFolder(ServerOptions options) => Path.Combine(options.DataDirectory, "links");

    /// <summary>Does one round, as if it were <paramref name="now"/>.</summary>
    public void Run(DateTime now)
    {
        foreach (var user in store.Users().Where(u => !store.IsHeld(u.Id)))
        {
            Empty(user, now);
            Retain(user, now);
        }
        var keep = store.PruneLinks();
        var folder = new DirectoryInfo(LinkFolder(options));
        if (!folder.Exists) return;
        // A file without a link belongs to an expired or removed one. New files are left alone: an upload writes
        // the file before it records the link.
        foreach (var file in folder.GetFiles().Where(f => !keep.Contains(f.Name) && f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-12)))
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Could not remove {File}: {Error}", file.Name, ex.Message);
            }
    }

    private void Empty(User user, DateTime now)
    {
        var (own, ownJunk) = store.CleanupDays(user.Id);
        var deletedDays = own >= 0 ? own : options.Filtering.EmptyDeletedDays;
        var junkDays = ownJunk >= 0 ? ownJunk : options.Filtering.EmptyJunkDays;
        if (deletedDays <= 0 && junkDays <= 0) return;
        var folders = store.Folders(user.Id);
        var removed = 0;
        if (deletedDays > 0 && folders.FirstOrDefault(f => f.Type == FolderType.Deleted) is { } trash)
            foreach (var folder in folders.Where(f => f.Id == trash.Id || store.IsDescendant(user.Id, f.Id, trash.Id)))
                removed += store.EmptyOlder(user.Id, folder.Id, now.AddDays(-deletedDays));
        if (junkDays > 0 && folders.FirstOrDefault(f => f.ParentId == 0 && f.Type == FolderType.UserMail && f.Name == "Junk Email") is { } junk)
            removed += store.EmptyOlder(user.Id, junk.Id, now.AddDays(-junkDays));
        if (removed > 0) log.LogInformation("Removed {Count} old item(s) from Deleted Items and Junk of {User}", removed, user.Email);
    }

    // Mail older than the retention period goes, wherever it is filed; what is still being written stays.
    private void Retain(User user, DateTime now)
    {
        var own = store.RetentionDays(user.Id);
        var days = own >= 0 ? own : options.Filtering.DeleteMailAfterDays;
        if (days <= 0) return;
        var removed = store.Folders(user.Id)
            .Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail && f.Type is not (FolderType.Drafts or FolderType.Outbox))
            .Sum(f => store.DeleteReceivedBefore(user.Id, f.Id, now.AddDays(-days)));
        if (removed > 0) log.LogInformation("Removed {Count} message(s) past the retention period from {User}", removed, user.Email);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                try { Run(DateTime.UtcNow); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Cleaning up failed"); }
        }
        catch (OperationCanceledException) { }
    }
}
