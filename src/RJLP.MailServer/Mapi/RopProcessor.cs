using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Carries out the remote operations (MS-OXCROPS) of one Outlook session. Objects Outlook has open are held
/// here under the handles it was given.
/// </summary>
public sealed partial class RopProcessor(MapiMailbox mailbox, Delivery delivery, ILogger log)
{
    private sealed record LogonHandle;
    private sealed record FolderHandle(MapiFolder Folder);
    private sealed record AttachmentHandle(MapiMessage Message, MapiAttachment Attachment);
    private sealed class StreamHandle(object target, int id, int type, byte[] content, bool writable)
    {
        public object Target => target;
        public int Id => id;
        public int Type => type;
        public bool Writable => writable;
        public bool Written { get; set; }
        public MemoryStream Data { get; } = Fill(content);
        private static MemoryStream Fill(byte[] content)
        {
            var stream = new MemoryStream();
            stream.Write(content);
            stream.Position = 0;
            return stream;
        }
    }

    private const int MaxHandles = 2000, MaxLogons = 16;
    private readonly Dictionary<uint, object> _objects = [];
    // A session can have several mailboxes open at once: its own and ones shared with it.
    private readonly MapiMailbox _own = mailbox;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, MapiMailbox> _logons = [];
    private readonly Dictionary<uint, MapiMailbox> _owners = [];
    private uint _nextHandle = 1;
    private long _version;
    private int _logonOf;

    /// <summary>Called when something in the mailbox changes, so open tables are read again.</summary>
    public void MailboxChanged() => Interlocked.Increment(ref _version);

    /// <summary>True if this session has the mailbox of this user open.</summary>
    public bool Shows(long userId) => _own.User.Id == userId || _logons.Values.Any(m => m.User.Id == userId);

    /// <summary>Runs a buffer of requests and returns the buffer of answers.</summary>
    /// <param name="buffer">RopSize, the requests, and the table of object handles.</param>
    public byte[] Execute(byte[] buffer, int maxOut)
    {
        var size = buffer.Length >= 2 ? buffer[0] | buffer[1] << 8 : 0;
        if (size < 2 || size > buffer.Length || (buffer.Length - size) % 4 != 0)
            throw new InvalidDataException("Not a buffer of operations.");
        var handles = new uint[(buffer.Length - size) / 4];
        var table = new MapiReader(buffer, size);
        for (var i = 0; i < handles.Length; i++) handles[i] = table.U32();

        // Sharing can be withdrawn at any time, so it is read again for each request.
        foreach (var logon in _logons.Values) logon.Refresh();
        var budget = Math.Clamp(maxOut, 0x1000, 0x7FF0) - 2 - handles.Length * 4;
        var requests = new MapiReader(buffer, 2, size);
        var output = new MapiWriter();
        while (requests.Remaining > 0)
        {
            var start = requests.Position;
            var response = new MapiWriter();
            var go = Run(requests, response, handles, budget - output.Length);
            Refused(response.ToArray());
            if (response.Length > budget - output.Length)
            {
                // Outlook sends the operations that did not fit again.
                output.U8(0xFF).U16(response.Length).Bytes(buffer.AsSpan(start, size - start));
                break;
            }
            output.Bytes(response.ToArray());
            if (!go) break;
        }

        // Tables tell Outlook when to read them again (RopNotify, table changed).
        var version = Interlocked.Read(ref _version);
        foreach (var (handle, value) in _objects)
            if (value is MapiTable { Notifies: true } t && t.Version < version && output.Length + 12 < budget)
            {
                mailbox = _owners[handle];
                t.Version = version;
                t.Reload();
                output.U8(0x2A).U32(handle).U8(LogonOf(mailbox)).U16(0x0100).U16(0x0001);
            }

        // And what happened in the mailbox, to each registration. What does not fit goes with the next answer.
        Gather(version);
        while (_pending.TryPeek(out var next) && output.Length + 6 + next.Data.Length < budget)
        {
            _pending.Dequeue();
            if (_objects.ContainsKey(next.Handle)) output.U8(0x2A).U32(next.Handle).U8(next.Logon).Bytes(next.Data);
        }

        var result = new MapiWriter().U16(output.Length + 2).Bytes(output.ToArray());
        foreach (var handle in handles) result.U32(handle);
        return result.ToArray();
    }

    // Operations that change something. Outlook reports a problem to its user when one of these is refused.
    private static readonly HashSet<int> Changes =
        [0x06, 0x08, 0x0A, 0x0C, 0x0E, 0x1C, 0x1D, 0x1E, 0x23, 0x24, 0x2D, 0x32, 0x33, 0x35, 0x36, 0x4A, 0x66, 0x72, 0x73, 0x74, 0x78, 0x80];

    // Every answer but Release's starts with the operation, a handle index and the result.
    private void Refused(byte[] answer)
    {
        if (answer.Length < 6) return;
        var error = BitConverter.ToUInt32(answer, 2);
        if (error == MapiError.Success) return;
        log.Log(Changes.Contains(answer[0]) ? LogLevel.Warning : LogLevel.Debug,
            "MAPI operation 0x{Rop:X2} from {Email} was refused with 0x{Error:X8}", answer[0], mailbox.User.Email, error);
    }

    private int LogonOf(MapiMailbox box) => _logons.FirstOrDefault(l => ReferenceEquals(l.Value, box)).Key;

    private uint Store(object value)
    {
        if (_objects.Count >= MaxHandles) Forget(_objects.Keys.Min());
        _objects[_nextHandle] = value;
        _owners[_nextHandle] = mailbox;
        return _nextHandle++;
    }

    private void Forget(uint handle)
    {
        _objects.Remove(handle);
        _owners.Remove(handle);
    }

    // A handle only works for the mailbox it was opened in.
    private T? Object<T>(uint[] handles, int index) where T : class =>
        index < handles.Length && _objects.TryGetValue(handles[index], out var value) &&
        ReferenceEquals(_owners[handles[index]], mailbox) ? value as T : null;

    private static void Head(MapiWriter w, int rop, int index, uint error = MapiError.Success) =>
        w.U8(rop).U8(index).U32(error);

    private void SetHandle(uint[] handles, int index, object value)
    {
        if (index < handles.Length) handles[index] = Store(value);
    }

    private static uint[] Tags(MapiReader r)
    {
        var tags = new uint[r.U16()];
        for (var i = 0; i < tags.Length; i++) tags[i] = r.U32();
        return tags;
    }

    private static ulong[] Ids(MapiReader r)
    {
        var ids = new ulong[r.U16()];
        for (var i = 0; i < ids.Length; i++) ids[i] = r.U64();
        return ids;
    }

    private IPropertyObject? Properties(uint[] handles, int index) => Object<object>(handles, index) switch
    {
        LogonHandle => mailbox.StoreProperties(),
        FolderHandle f => mailbox.FolderProperties(f.Folder),
        MapiMessage m => m,
        AttachmentHandle a => a.Attachment,
        _ => null
    };

    /// <summary>One operation. False means the rest of the buffer cannot be read.</summary>
    private bool Run(MapiReader r, MapiWriter w, uint[] handles, int room)
    {
        int rop = r.U8();
        int logonId = r.U8();
        int index = r.U8(); // the handle most operations work on
        mailbox = _logons.GetValueOrDefault(logonId, _own);
        _logonOf = logonId;
        log.LogDebug("MAPI operation 0x{Rop:X2} for {Email}", rop, mailbox.User.Email);
        if (Folders(rop, index, r, w, handles) || Tables(rop, index, r, w, handles, room) || Access(rop, index, r, w, handles) ||
            Messages(rop, index, r, w, handles, room) || Sync(rop, index, r, w, handles, room)) return true;

        switch (rop)
        {
            case 0x01: // Release: no answer
                if (index >= handles.Length || !_objects.TryGetValue(handles[index], out var gone)) return true;
                mailbox = _owners[handles[index]];
                Forget(handles[index]);
                if (gone is StreamHandle { Written: true } s) Commit(s);
                return true;

            case 0xFE: // Logon
            {
                var flags = r.U8();
                r.U32(); // open flags
                r.U32(); // store state
                var essdnSize = r.U16();
                var essdn = System.Text.Encoding.Latin1.GetString(r.Bytes(essdnSize)).TrimEnd('\0');
                if ((flags & 1) == 0)
                {
                    Head(w, rop, index, MapiError.NotSupported);
                    return true;
                }
                if (Open(essdn) is not { } opened || _logons.Count >= MaxLogons && !_logons.ContainsKey(logonId))
                {
                    log.LogWarning("MAPI sign-in of {Email} asked to open a mailbox not shared with them, {Other}",
                        _own.User.Email, ServerHost.Printable(essdn));
                    Head(w, rop, index, MapiError.UnknownUser);
                    return true;
                }
                // A logon id used again leaves nothing of the earlier one usable.
                mailbox = _logons[logonId] = opened;
                SetHandle(handles, index, new LogonHandle());
                Head(w, rop, index);
                w.U8(flags);
                foreach (var id in mailbox.LogonFolders()) w.U64(id);
                var now = DateTime.UtcNow;
                var response = !mailbox.IsShared ? 0x07 : mailbox.Share is { SendAs: true } or { OnBehalf: true } ? 0x05 : 0x01;
                w.U8(response).Guid(mailbox.MailboxGuid).U16(1).Guid(mailbox.ReplicaGuid)
                    .U8(now.Second).U8(now.Minute).U8(now.Hour).U8((int)now.DayOfWeek).U8(now.Day).U8(now.Month).U16(now.Year)
                    .U64(PropValue.FileTime(now)).U32(0);
                return true;
            }

            case 0x07: // GetPropertiesSpecific
            {
                int limit = r.U16();
                r.U16(); // want Unicode: the tags say what is wanted
                var tags = Tags(r);
                if (Properties(handles, index) is not { } o)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                Head(w, rop, index);
                var each = Math.Max(256, (room - 64) / 2);
                MapiValues.WriteRow(w, o, tags, limit == 0 ? each : Math.Min(limit, each), truncate: false);
                return true;
            }

            case 0x08: // GetPropertiesAll
            case 0x09: // GetPropertiesList
            {
                if (rop == 0x08) r.Bytes(4); // size limit and want Unicode
                if (Properties(handles, index) is not { } o)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var all = o.Ids.Order().Select(id => (Id: id, Value: o.Get(id))).Where(p => p.Value is not null).ToList();
                Head(w, rop, index);
                w.U16(all.Count);
                foreach (var (id, value) in all)
                {
                    var type = PropValue.TypeOf(value!);
                    var large = MapiValues.Size(value!) > 2048;
                    w.U32((uint)(id << 16 | (rop == 0x08 && large ? PropType.Error : type)));
                    if (rop != 0x08) continue;
                    if (large) w.U32(MapiError.NotEnoughMemory);
                    else PropValue.Write(w, type, value!);
                }
                return true;
            }

            case 0x0A: // SetProperties
            case 0x79: // SetPropertiesNoReplicate
            {
                var data = new MapiReader(r.Bytes(r.U16()));
                var count = data.U16();
                var target = Object<object>(handles, index);
                for (var i = 0; i < count; i++)
                {
                    var tag = data.U32();
                    var value = PropValue.Read(data, (int)(tag & 0xFFFF));
                    Set(target, (int)(tag >> 16), value);
                }
                Head(w, rop, index, target is null ? MapiError.NullObject : MapiError.Success);
                if (target is not null) w.U16(0); // no problems
                return true;
            }

            case 0x0B: // DeleteProperties
            case 0x7A:
            {
                var tags = Tags(r);
                var target = Object<object>(handles, index);
                foreach (var tag in tags) Set(target, (int)(tag >> 16), null);
                Head(w, rop, index, target is null ? MapiError.NullObject : MapiError.Success);
                if (target is not null) w.U16(0);
                return true;
            }

            case 0x29: // RegisterNotification
            {
                int output = r.U8();
                var types = r.U16();
                if ((types & 0x0400) != 0) r.U8(); // extended
                var whole = r.U8() != 0;
                var (folder, message) = whole ? (0UL, 0UL) : (r.U64(), r.U64());
                Register(new SinkHandle(types, whole, folder, message, _logonOf), handles, output);
                Head(w, rop, output);
                return true;
            }

            case 0x43: // LongTermIdFromId
            {
                var id = r.U64();
                Head(w, rop, index);
                w.Guid(mailbox.ReplicaGuid).Bytes(MapiMailbox.Counter(id)).U16(0);
                return true;
            }

            case 0x44: // IdFromLongTermId
            {
                var guid = r.Guid();
                var counter = r.Bytes(6);
                r.U16();
                if (guid != mailbox.ReplicaGuid)
                {
                    Head(w, rop, index, MapiError.NotFound);
                    return true;
                }
                Head(w, rop, index);
                w.U16(1).Bytes(counter);
                return true;
            }

            case 0x7F: // GetLocalReplicaIds: numbers Outlook may use for things it makes itself
            {
                var wanted = (int)Math.Min(r.U32(), 0x10000);
                Head(w, rop, index);
                var from = MapiMailbox.MakeId(0x0300_0000_0000UL + (ulong)mailbox.Store.ReserveIds(Math.Clamp(wanted, 1, 0x10000)));
                w.Guid(mailbox.ReplicaGuid).Bytes(MapiMailbox.Counter(from));
                return true;
            }

            case 0x56: // GetPropertyIdsFromNames
            {
                var flags = r.U8();
                var count = r.U16();
                var ids = new List<int>();
                for (var i = 0; i < count; i++)
                {
                    var kind = r.U8();
                    var guid = r.Guid();
                    int lid = 0;
                    string name = "";
                    if (kind == 0) lid = (int)r.U32();
                    else if (kind == 1) name = System.Text.Encoding.Unicode.GetString(r.Bytes(r.U8())).TrimEnd('\0');
                    // The first set of properties numbers itself.
                    if (guid == PsMapi && kind == 0) ids.Add(lid);
                    else
                    {
                        var key = $"{guid:N}:{(kind == 0 ? $"l{lid}" : $"n{name}")}";
                        ids.Add((flags & 2) != 0 || mailbox.Store.HasNamedProperty(mailbox.User.Id, key) ? mailbox.Store.NamedPropertyId(mailbox.User.Id, key) ?? 0 : 0);
                    }
                }
                Head(w, rop, index);
                w.U16(ids.Count);
                foreach (var id in ids) w.U16(id);
                return true;
            }

            case 0x55: // GetNamesFromPropertyIds
            {
                var count = r.U16();
                var ids = Enumerable.Range(0, count).Select(_ => (int)r.U16()).ToList();
                Head(w, rop, index);
                w.U16(ids.Count);
                foreach (var id in ids)
                {
                    var key = mailbox.Store.NamedProperty(mailbox.User.Id, id);
                    if (key is null) w.U8(0).Guid(PsMapi).U32((uint)id);
                    else if (key[33] == 'l') w.U8(0).Guid(Guid.Parse(key[..32])).U32(uint.Parse(key[34..]));
                    else
                    {
                        var name = System.Text.Encoding.Unicode.GetBytes(key[34..] + "\0");
                        w.U8(1).Guid(Guid.Parse(key[..32])).U8(name.Length).Bytes(name);
                    }
                }
                return true;
            }

            case 0x86: // TellVersion
                r.Bytes(6);
                Head(w, rop, index);
                return true;

            case 0x47: // SetSpooler
                Head(w, rop, index);
                return true;

            default:
                log.LogWarning("MAPI operation 0x{Rop:X2} from {Email} is not supported; the rest of its request was not read",
                    rop, mailbox.User.Email);
                Head(w, rop, index, MapiError.NotSupported);
                return false;
        }
    }

    private static readonly Guid PsMapi = new("00020328-0000-0000-c000-000000000046");

    // The mailbox named at sign-in: the person's own, or one with something shared with them.
    private MapiMailbox? Open(string dn)
    {
        var actor = _own.User;
        if (MapiMailbox.EmailOfDn(dn) is not { } email || email.Equals(actor.Email, StringComparison.OrdinalIgnoreCase)) return _own;
        if (_own.Store.FindUser(email) is not { Enabled: true } owner) return null;
        var other = new MapiMailbox(_own.Store, _own.Options, owner, actor);
        return other.Share is { SeesSomething: true }
            ? other : null;
    }

    private void Set(object? target, int id, object? value)
    {
        switch (target)
        {
            case MapiMessage m: m.Set(id, value); break;
            case AttachmentHandle a:
                a.Attachment.Properties[id] = value;
                a.Message.ContentChanged();
                break;
            case FolderHandle f: Keep(f.Folder, id, value); break;
            case LogonHandle: Keep(null, id, value); break;
        }
    }

    // View settings and the like that Outlook puts on a folder, or on the mailbox.
    private void Keep(MapiFolder? folder, int id, object? value)
    {
        if (mailbox.IsShared) return;
        var store = mailbox.Store;
        var user = mailbox.User.Id;
        if (folder is not null)
        {
            var counter = MapiMailbox.CounterOf(folder.Id);
            if (counter is >= 0x0600_0000_0000 and < 0x0700_0000_0000) return; // gone with the session
            if (id == Pid.DisplayName)
            {
                // Renaming a folder.
                if (value is string { Length: > 0 and <= 200 } name && folder.DbId != 0 && Storage.FolderType.IsUserCreated(folder.Type) &&
                    store.GetFolder(user, folder.DbId) is { } now && !store.FolderNameTaken(user, now.ParentId, name, folder.DbId))
                {
                    store.UpdateFolder(user, folder.DbId, now.ParentId, name);
                    MailboxChanged();
                }
                return;
            }
        }
        var data = value is null ? null : MapiStored.Write([(id, value)]);
        if (data is null || data.Length <= 64 * 1024)
            store.SetFolderSetting(user, folder is null ? 0 : (long)MapiMailbox.CounterOf(folder.Id), id, data);
    }
}
