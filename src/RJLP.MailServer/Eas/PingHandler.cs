using System.Collections.Concurrent;
using System.Text.Json;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>Ping: holds the request open until one of the watched folders changes (push mail).</summary>
public sealed class PingHandler(MailStore store, ChangeNotifier notifier, SyncHandler sync, FolderHandler folders)
{
    private const int MinHeartbeat = 60, MaxHeartbeat = 3540;
    private readonly ConcurrentDictionary<(long, string), (int Heartbeat, List<string> Folders)> _parameters = new();

    private static WbxmlNode Status(int status) => new("Ping:Ping", new WbxmlNode("Ping:Status", status));

    /// <summary>Waits until a watched folder or the folder list changes, or the heartbeat expires.</summary>
    public async Task<WbxmlNode> HandleAsync(EasContext c)
    {
        var key = (c.User.Id, c.Device.DeviceId);
        // An empty Ping repeats the previous one.
        var (heartbeat, watched) = _parameters.TryGetValue(key, out var cached) ? cached : (0, []);
        if (c.Request is not null)
        {
            var request = c.Require("Ping:Ping");
            heartbeat = request.Int("Ping:HeartbeatInterval", heartbeat);
            if (request.Child("Ping:Folders") is { } list)
                watched = list.All("Ping:Folder").Select(f => f.Str("Ping:Id") ?? "").ToList();
        }
        if (heartbeat == 0 || watched.Count == 0) return Status(3);
        if (heartbeat is < MinHeartbeat or > MaxHeartbeat)
            return Status(5).Add(new WbxmlNode("Ping:HeartbeatInterval", Math.Clamp(heartbeat, MinHeartbeat, MaxHeartbeat)));
        _parameters[key] = (heartbeat, watched);

        var deadline = DateTime.UtcNow.AddSeconds(heartbeat);
        while (true)
        {
            var signal = notifier.NextChange(c.User.Id);
            if (HierarchyChanged(c)) return Status(7);
            var changed = watched.Where(id => HasChanges(c, id)).ToList();
            if (changed.Count > 0)
                return Status(2).Add(new WbxmlNode("Ping:Folders", changed.Select(id => new WbxmlNode("Ping:Folder", id))));
            if (DateTime.UtcNow >= deadline) return Status(1);
            await ChangeNotifier.WaitAsync(signal, deadline, c.Aborted);
        }
    }

    private bool HierarchyChanged(EasContext c)
    {
        if (store.LatestState(c.User.Id, c.Device.DeviceId, FolderHandler.Collection) is not { } latest) return true;
        var known = JsonSerializer.Deserialize<Dictionary<long, string>>(latest.State)!;
        var current = folders.Snapshot(c.User.Id, c.IsLegacy);
        return known.Count != current.Count || current.Any(f => known.GetValueOrDefault(f.Key) != f.Value);
    }

    private bool HasChanges(EasContext c, string collectionId)
    {
        if (!long.TryParse(collectionId, out var folderId) || store.FindFolder(c.User.Id, folderId) is not { } folder) return false;
        return sync.LatestState(c.User.Id, c.Device.DeviceId, folderId) is { } state
            ? sync.Diff(folder, state).Count > 0
            : true; // never synced: tell the client to do so
    }
}
