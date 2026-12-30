using System.Collections.Concurrent;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Eas;

/// <summary>Wakes hanging Ping and Sync requests when a user's mailbox changes.</summary>
public sealed class ChangeNotifier
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource> _signals = new();

    /// <summary>Subscribes to the store's change events.</summary>
    public ChangeNotifier(MailStore store) => store.Changed += userId =>
    {
        // Also wake the people this mailbox is shared with.
        foreach (var id in store.SharedWith(userId).Append(userId))
            if (_signals.TryRemove(id, out var signal)) signal.TrySetResult();
    };

    /// <summary>Capture before inspecting the mailbox so that no change can slip in between.</summary>
    public Task NextChange(long userId) =>
        _signals.GetOrAdd(userId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>
    /// Waits for a signal, returning after at most 10 seconds so that changes made by another process
    /// (the admin command line) are still noticed.
    /// </summary>
    public static async Task WaitAsync(Task change, DateTime deadline, CancellationToken ct)
    {
        var slice = deadline - DateTime.UtcNow;
        if (slice <= TimeSpan.Zero) return;
        if (slice > TimeSpan.FromSeconds(10)) slice = TimeSpan.FromSeconds(10);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(change, Task.Delay(slice, cancel.Token));
        cancel.Cancel();
        ct.ThrowIfCancellationRequested();
    }
}
