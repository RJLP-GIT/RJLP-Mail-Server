using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Tells Outlook what changed (MS-OXCNOTIF). Outlook in cached mode keeps few lists open: it registers for events
/// and synchronises the folders they name. The events are worked out by comparing the mailbox with how it was.
/// </summary>
public sealed partial class RopProcessor
{
    private const int NewMail = 0x0002, Created = 0x0004, Deleted = 0x0008, Modified = 0x0010, OfMessage = 0x8000,
        HasCounts = 0x3000, MaxPending = 500, MaxMessageEvents = 50;

    // What one registration asked for.
    private sealed record SinkHandle(int Types, bool WholeStore, ulong Folder, ulong Message, int Logon);

    private sealed record Watch(long Version, Dictionary<ulong, MapiFolder> Folders,
        Dictionary<(int Kind, long Id), ObjectState> Objects);

    private sealed record ObjectState(ulong Folder, ulong Id, long Change, long Read, bool Unread);

    private sealed record Change(int Flags, ulong Folder, ulong Message, byte[] Data);

    private readonly Dictionary<long, Watch> _watches = [];
    private readonly Queue<(uint Handle, int Logon, byte[] Data)> _pending = new();

    /// <summary>True if Outlook has something to be told.</summary>
    public bool HasNews
    {
        get
        {
            var version = Interlocked.Read(ref _version);
            return _pending.Count > 0 || _watches.Values.Any(w => w.Version < version) ||
                _objects.Values.OfType<MapiTable>().Any(t => t.Notifies && t.Version < version);
        }
    }

    private void Register(SinkHandle sink, uint[] handles, int output)
    {
        SetHandle(handles, output, sink);
        if (!_watches.ContainsKey(mailbox.User.Id)) _watches[mailbox.User.Id] = Look(mailbox, Interlocked.Read(ref _version));
    }

    private Watch Look(MapiMailbox box, long version)
    {
        var folders = box.Folders().Where(f => f.DbId != 0).ToList();
        var byDbId = folders.ToDictionary(f => f.DbId);
        var objects = new Dictionary<(int, long), ObjectState>();
        foreach (var o in box.Store.ObjectStates(box.User.Id))
            if (byDbId.TryGetValue(o.Folder, out var folder) && box.CanRead(folder) &&
                (o.Kind == MailStore.MapiMessageKind || box.ShowsItemsIn(folder)))
                objects[(o.Kind, o.Id)] = new ObjectState(folder.Id, MapiMailbox.IdFor(o.Kind, o.Id, o.Chosen), o.Change, o.Read, o.Unread);
        return new Watch(version, folders.ToDictionary(f => f.Id), objects);
    }

    // Puts what changed since the last look in the queue, once for each registration that asked for it.
    private void Gather(long version)
    {
        foreach (var (userId, before) in _watches.ToList())
        {
            if (before.Version >= version) continue;
            var sinks = _objects.Where(o => o.Value is SinkHandle && _owners[o.Key].User.Id == userId)
                .Select(o => (Handle: o.Key, Sink: (SinkHandle)o.Value)).ToList();
            if (sinks.Count == 0)
            {
                _watches.Remove(userId);
                continue;
            }
            var now = Look(_owners[sinks[0].Handle], version);
            _watches[userId] = now;
            foreach (var change in Compare(before, now))
                foreach (var (handle, sink) in sinks)
                {
                    if ((sink.Types & change.Flags & 0x0FFF) == 0) continue;
                    if (!sink.WholeStore && (sink.Folder != change.Folder || sink.Message != 0 && sink.Message != change.Message)) continue;
                    if (_pending.Count >= MaxPending) _pending.Dequeue();
                    _pending.Enqueue((handle, sink.Logon, change.Data));
                }
        }
    }

    private static List<Change> Compare(Watch before, Watch now)
    {
        var changes = new List<Change>();
        var touched = new HashSet<ulong>();
        var messages = new List<Change>();

        void Message(int type, ObjectState o)
        {
            var w = new MapiWriter().U16(type | OfMessage).U64(o.Folder).U64(o.Id);
            if (type is Created or Modified) w.U16(0); // no list of what changed
            if (type == NewMail) w.U32(0).U8(0).Ascii("IPM.Note"); // unread, class in ASCII
            messages.Add(new Change(type, o.Folder, o.Id, w.ToArray()));
            touched.Add(o.Folder);
        }

        foreach (var (key, o) in now.Objects)
        {
            var had = before.Objects.GetValueOrDefault(key);
            if (had is not null && had.Folder == o.Folder)
            {
                if (had.Change != o.Change || had.Read != o.Read || had.Unread != o.Unread) Message(Modified, o);
                continue;
            }
            if (had is not null) Message(Deleted, had);
            else if (key.Kind == MailStore.MapiMessageKind && o.Unread &&
                     now.Folders.GetValueOrDefault(o.Folder)?.Type == FolderType.Inbox) Message(NewMail, o);
            Message(Created, o);
        }
        foreach (var (key, o) in before.Objects)
            if (!now.Objects.ContainsKey(key)) Message(Deleted, o);

        foreach (var (id, folder) in now.Folders)
            if (!before.Folders.TryGetValue(id, out var had))
                changes.Add(new Change(Created, folder.ParentId, 0,
                    new MapiWriter().U16(Created).U64(id).U64(folder.ParentId).U16(0).ToArray()));
            else if (had.Name != folder.Name || had.ParentId != folder.ParentId) touched.Add(id);
        foreach (var (id, folder) in before.Folders)
            if (!now.Folders.ContainsKey(id))
                changes.Add(new Change(Deleted, folder.ParentId, 0,
                    new MapiWriter().U16(Deleted).U64(id).U64(folder.ParentId).ToArray()));

        // After a large change the folders say enough: Outlook synchronises each one named.
        if (messages.Count <= MaxMessageEvents) changes.AddRange(messages);
        foreach (var id in touched.Where(now.Folders.ContainsKey))
        {
            var held = now.Objects.Values.Where(o => o.Folder == id).ToList();
            changes.Add(new Change(Modified, id, 0, new MapiWriter().U16(Modified | HasCounts).U64(id).U16(0)
                .U32((uint)held.Count).U32((uint)held.Count(o => o.Unread)).ToArray()));
        }
        return changes;
    }
}
