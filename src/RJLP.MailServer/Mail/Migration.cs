using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>Another server to copy mail from. Security is "ssl" or "starttls".</summary>
public sealed record MigrationSource(string Host, int Port, string Security, bool AcceptAnyCertificate);

/// <summary>One mailbox being copied. State is waiting, copying, done, failed or cancelled.</summary>
public sealed class MigrationJob(long id, long userId, string email, string host)
{
    /// <summary>Its number.</summary>
    public long Id => id;
    /// <summary>The mailbox here.</summary>
    public long UserId => userId;
    /// <summary>Its address.</summary>
    public string Email => email;
    /// <summary>The server copied from.</summary>
    public string Host => host;
    /// <summary>How far it has got.</summary>
    public string State { get; set; } = "waiting";
    /// <summary>Messages copied.</summary>
    public int Copied { get; set; }
    /// <summary>Messages that were here already.</summary>
    public int Skipped { get; set; }
    /// <summary>Messages that could not be copied.</summary>
    public int Failed { get; set; }
    /// <summary>What it is doing, or what went wrong.</summary>
    public string Detail { get; set; } = "";
    internal CancellationTokenSource Cancel { get; } = new();
}

/// <summary>
/// Copies mail from another server over IMAP into mailboxes here, one mailbox at a time. Nothing is changed on
/// the other server, and running it again copies only what is new. Passwords are held in memory only.
/// </summary>
public sealed class Migration(MailStore store, ILogger<Migration> log) : IHostedService
{
    private readonly List<MigrationJob> _jobs = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _turn = new(1);
    private long _last;

    /// <summary>The jobs since the server started, newest first.</summary>
    public List<MigrationJob> Jobs()
    {
        lock (_jobs) return Enumerable.Reverse(_jobs).ToList();
    }

    /// <summary>Stops one.</summary>
    public bool Stop(long id)
    {
        lock (_jobs)
        {
            if (_jobs.FirstOrDefault(j => j.Id == id) is not { State: "waiting" or "copying" } job) return false;
            job.Cancel.Cancel();
            return true;
        }
    }

    /// <summary>Queues a mailbox to be copied.</summary>
    public MigrationJob Start(User user, MigrationSource source, string login, string password)
    {
        MigrationJob job;
        lock (_jobs)
        {
            if (_jobs.Any(j => j.UserId == user.Id && j.State is "waiting" or "copying"))
                throw new ArgumentException($"{user.Email} is already being copied.");
            if (_jobs.Count >= 500) _jobs.RemoveAll(j => j.State is not ("waiting" or "copying"));
            _jobs.Add(job = new MigrationJob(++_last, user.Id, user.Email, source.Host));
        }
        _ = Task.Run(() => RunAsync(job, user, source, login, password));
        return job;
    }

    private async Task RunAsync(MigrationJob job, User user, MigrationSource source, string login, string password)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cancel.Token);
        var ct = cancel.Token;
        try
        {
            await _turn.WaitAsync(ct);
            try
            {
                job.State = "copying";
                await CopyAsync(job, user, source, login, password, ct);
                if (job.State == "copying") job.State = "done";
                log.LogInformation("Migration of {User} from {Host}: {Copied} copied, {Skipped} there already, {Failed} failed",
                    user.Email, source.Host, job.Copied, job.Skipped, job.Failed);
            }
            finally { _turn.Release(); }
        }
        catch (OperationCanceledException) { job.State = "cancelled"; }
        catch (Exception ex)
        {
            job.State = "failed";
            job.Detail = ex.Message;
            log.LogWarning("Migration of {User} from {Host} failed: {Error}", user.Email, source.Host, ex.Message);
        }
    }

    private async Task CopyAsync(MigrationJob job, User user, MigrationSource source, string login, string password, CancellationToken ct)
    {
        using var client = new ImapClient { Timeout = 120_000 };
        if (source.AcceptAnyCertificate) client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        // Never without encryption, as the password would cross the network in the open.
        await client.ConnectAsync(source.Host, source.Port,
            source.Security == "starttls" ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(login, password, ct);

        var import = new MailImport(store, user);
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], StatusItems.None, false, ct);
        if (!folders.Any(f => f.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase))) folders.Add(client.Inbox);
        foreach (var folder in folders)
        {
            // "All mail" and the like repeat what the other folders hold.
            if ((folder.Attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect | FolderAttributes.All |
                                      FolderAttributes.Flagged)) != 0) continue;
            job.Detail = folder.FullName;
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            if (folder.Count == 0) continue;
            var target = 0L;
            var items = await folder.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags |
                                                       MessageSummaryItems.InternalDate, ct);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var key = $"{source.Host}|{login}|{folder.FullName}|{folder.UidValidity}|{item.UniqueId.Id}".ToLowerInvariant();
                if (item.Flags?.HasFlag(MessageFlags.Deleted) == true) continue;
                if (store.WasMigrated(user.Id, key)) { job.Skipped++; continue; }
                try
                {
                    using var raw = new MemoryStream();
                    using (var stream = await folder.GetStreamAsync(item.UniqueId, "", ct)) await stream.CopyToAsync(raw, ct);
                    if (raw.Length > MailImport.MaxMessageBytes) { job.Failed++; continue; }
                    if (target == 0) target = import.FolderFor(PathOf(folder));
                    var added = import.Keep(target, raw.ToArray(), item.Flags?.HasFlag(MessageFlags.Seen) != false,
                        item.Flags?.HasFlag(MessageFlags.Flagged) == true, item.InternalDate?.UtcDateTime);
                    if (added is null)
                    {
                        job.State = "failed";
                        job.Detail = "The mailbox reached its storage limit.";
                        return;
                    }
                    store.MarkMigrated(user.Id, key);
                    if (added.Value) job.Copied++;
                    else job.Skipped++;
                }
                catch (Exception ex) when (ex is MessageNotFoundException or FormatException or InvalidDataException) { job.Failed++; }
            }
        }
        job.Detail = "";
        await client.DisconnectAsync(true, ct);
    }

    // Where the folder is over there, under the names used here.
    private static List<string> PathOf(IMailFolder folder)
    {
        if ((folder.Attributes & FolderAttributes.Sent) != 0) return ["Sent Items"];
        if ((folder.Attributes & FolderAttributes.Trash) != 0) return ["Deleted Items"];
        if ((folder.Attributes & FolderAttributes.Junk) != 0) return ["Junk Email"];
        if ((folder.Attributes & FolderAttributes.Drafts) != 0) return ["Drafts"];
        var path = folder.DirectorySeparator == '\0' ? [folder.FullName] : folder.FullName.Split(folder.DirectorySeparator).ToList();
        // Some servers put everything beneath INBOX.
        if (path.Count > 1 && path[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase) && folder.ParentFolder?.FullName is not null)
            path = path[1..];
        if (path.Count == 1 && path[0].ToLowerInvariant() is "spam" or "junk" or "junk e-mail") return ["Junk Email"];
        return path;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        return Task.CompletedTask;
    }
}
