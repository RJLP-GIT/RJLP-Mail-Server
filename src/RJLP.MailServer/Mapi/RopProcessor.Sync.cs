using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Incremental change synchronisation (MS-OXCFXICS), which Outlook's cached mode is built on. The server keeps
/// no record per computer: Outlook sends back what it holds, and the difference from the mailbox is worked out.
/// </summary>
public sealed partial class RopProcessor
{
    private const uint IdsetGiven = 0x40170003, CnsetSeen = 0x67960102, CnsetSeenFai = 0x67DA0102, CnsetRead = 0x67D20102;

    /// <summary>What a cache already holds.</summary>
    private sealed class SyncState
    {
        public IdSet Given = new(), Seen = new(), SeenFai = new(), Read = new();
        public MemoryStream? Upload;
        public uint Property;

        public void Begin(uint property) => (Property, Upload) = (property, new MemoryStream());

        public void Finish()
        {
            if (Upload is null) return;
            var set = IdSet.Parse(Upload.ToArray());
            // The first of these is sent with either of two types.
            if ((Property >> 16) == 0x4017) Given = set;
            else if (Property == CnsetSeen) Seen = set;
            else if (Property == CnsetSeenFai) SeenFai = set;
            else if (Property == CnsetRead) Read = set;
            Upload = null;
        }

        public void Write(FastTransferWriter w, bool contents)
        {
            w.Marker(FastTransferWriter.StateBegin);
            w.Property(0x4017, PropType.Binary, Given.Serialize(), 0x0003);
            w.Property(0x6796, Seen.Serialize());
            if (contents)
            {
                w.Property(0x67DA, SeenFai.Serialize());
                w.Property(0x67D2, Read.Serialize());
            }
            w.Marker(FastTransferWriter.StateEnd);
        }
    }

    private sealed class Download(MapiFolder? folder, int type) : IDisposable
    {
        public MapiFolder? Folder => folder;
        /// <summary>Set for a copy of one object rather than a synchronisation.</summary>
        public IEnumerable<FastTransferWriter>? Copy { get; init; }
        public bool Contents => type == 1;
        public int Flags { get; init; }
        public int Extra { get; init; }
        public HashSet<int> PropertyIds { get; init; } = [];
        public SyncState State { get; init; } = new();
        /// <summary>True for a request for the state alone.</summary>
        public bool StateOnly { get; init; }
        public IEnumerator<FastTransferWriter>? Chunks { get; set; }
        public FastTransferWriter? Current { get; set; }
        public int Offset { get; set; }
        public void Dispose() => Chunks?.Dispose();
    }

    private sealed class Collector(MapiFolder folder, bool contents)
    {
        public MapiFolder Folder => folder;
        public bool Contents => contents;
        public SyncState State { get; } = new();
    }

    private SyncState? StateOf(uint[] handles, int index) =>
        Object<object>(handles, index) switch { Download d => d.State, Collector c => c.State, _ => null };

    private bool Sync(int rop, int index, MapiReader r, MapiWriter w, uint[] handles, int room)
    {
        var store = mailbox.Store;
        var user = mailbox.User.Id;
        switch (rop)
        {
            case 0x70: // SynchronizationConfigure
            {
                int output = r.U8();
                var type = r.U8();
                r.U8(); // send options
                var flags = r.U16();
                r.Bytes(r.U16()); // a restriction: everything is sent
                var extra = (int)r.U32();
                var tags = Tags(r);
                if (Object<FolderHandle>(handles, index)?.Folder is not { } folder || type is not (1 or 2))
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                SetHandle(handles, output, new Download(folder, type)
                {
                    Flags = flags, Extra = extra, PropertyIds = tags.Select(t => (int)(t >> 16)).ToHashSet()
                });
                Head(w, rop, output);
                return true;
            }

            case 0x75: // SynchronizationUploadStateStreamBegin
            {
                var property = r.U32();
                r.U32();
                var state = StateOf(handles, index);
                state?.Begin(property);
                Head(w, rop, index, state is null ? MapiError.NullObject : MapiError.Success);
                return true;
            }

            case 0x76: // SynchronizationUploadStateStreamContinue
            {
                var size = r.U32();
                var data = r.Bytes(checked((int)size));
                var state = StateOf(handles, index);
                if (state?.Upload is not { } upload || upload.Length + data.Length > 4 * 1024 * 1024)
                    Head(w, rop, index, MapiError.Failed);
                else
                {
                    upload.Write(data);
                    Head(w, rop, index);
                }
                return true;
            }

            case 0x77: // SynchronizationUploadStateStreamEnd
            {
                var state = StateOf(handles, index);
                state?.Finish();
                Head(w, rop, index, state is null ? MapiError.NullObject : MapiError.Success);
                return true;
            }

            case 0x4D: // FastTransferSourceCopyTo: everything but the listed properties
            case 0x69: // FastTransferSourceCopyProperties: only the listed ones
            {
                int output = r.U8();
                var level = r.U8(); // not zero: leave out what is inside it
                if (rop == 0x4D) r.U32(); else r.U8(); // copy flags
                r.U8(); // send options
                var listed = Tags(r).Select(t => (int)(t >> 16)).ToHashSet();
                bool Wanted(int property) => listed.Contains(property) == (rop == 0x69);
                var copy = Object<object>(handles, index) switch
                {
                    MapiMessage m => CopyMessage(m, Wanted, level == 0),
                    AttachmentHandle a => CopyAttachment(a, Wanted),
                    FolderHandle f => CopyFolder(f.Folder, Wanted, level == 0, 0),
                    _ => null
                };
                if (copy is null)
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                SetHandle(handles, output, new Download(null, 0) { Copy = copy });
                Head(w, rop, output);
                return true;
            }

            case 0x4E: // FastTransferSourceGetBuffer
            {
                int size = r.U16();
                if (size == 0xBABE) size = r.U16();
                if (Object<Download>(handles, index) is not { } download)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                // With little room left, ask for the operation again on its own before anything is taken from the stream.
                if (room < 600)
                {
                    w.Bytes(new byte[Math.Max(room, 0) + 1]);
                    return true;
                }
                var (chunk, done) = Next(download, Math.Clamp(Math.Min(size, room - 24), 64, 0x7B00));
                Head(w, rop, index);
                w.U16(done ? 3 : 1).U16(0).U16(1).U8(0).U16(chunk.Length).Bytes(chunk);
                return true;
            }

            case 0x82: // SynchronizationGetTransferState
            {
                int output = r.U8();
                var state = StateOf(handles, index);
                var (folder, contents) = Object<object>(handles, index) switch
                {
                    Download d => (d.Folder, d.Contents),
                    Collector c => (c.Folder, c.Contents),
                    _ => (null, false)
                };
                if (state is null || folder is null)
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                SetHandle(handles, output, new Download(folder, contents ? 1 : 2) { State = state, StateOnly = true });
                Head(w, rop, output);
                return true;
            }

            case 0x7E: // SynchronizationOpenCollector
            {
                int output = r.U8();
                var contents = r.U8() != 0;
                if (Object<FolderHandle>(handles, index)?.Folder is not { } folder)
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                SetHandle(handles, output, new Collector(folder, contents));
                Head(w, rop, output);
                return true;
            }

            case 0x72: // SynchronizationImportMessageChange
            {
                int output = r.U8();
                var flags = r.U8();
                var values = Values(r);
                if (Object<Collector>(handles, index) is not { Folder.DbId: not 0 } collector ||
                    values.GetValueOrDefault(Pid.SourceKey) is not byte[] { Length: 22 } key)
                {
                    Head(w, rop, output, MapiError.NotSupported);
                    return true;
                }
                var associated = (flags & 0x10) != 0;
                var ours = new Guid(key.AsSpan(0, 16)) == mailbox.ReplicaGuid;
                var id = IdFromKey(key);
                var message = ours && mailbox.Resolve(id) is { } found ? MapiMessage.Open(mailbox, found.Kind, found.DbId) : null;
                if (message is null)
                {
                    if (associated ? mailbox.IsShared : !mailbox.CanWrite(collector.Folder))
                    {
                        Head(w, rop, output, MapiError.NoAccess);
                        return true;
                    }
                    message = MapiMessage.New(mailbox, collector.Folder, associated);
                    if (ours) message.OutlookId = (long)MapiMailbox.CounterOf(id);
                }
                message.Imported = collector.State;
                SetHandle(handles, output, message);
                Head(w, rop, output);
                w.U64(0);
                return true;
            }

            case 0x73: // SynchronizationImportHierarchyChange
            {
                var hierarchy = Values(r);
                Values(r);
                var collector = Object<Collector>(handles, index);
                if (collector is null || hierarchy.GetValueOrDefault(Pid.SourceKey) is not byte[] { Length: 22 } key ||
                    hierarchy.GetValueOrDefault(Pid.DisplayName) is not string { Length: > 0 and <= 200 } name)
                {
                    Head(w, rop, index, MapiError.InvalidParameter);
                    return true;
                }
                var parent = hierarchy.GetValueOrDefault(Pid.ParentSourceKey) is byte[] { Length: 22 } parentKey
                    ? mailbox.Folder(IdFromKey(parentKey)) : collector.Folder;
                if (parent is null || parent.DbId == 0 && parent.Id != MapiMailbox.MakeId(MapiMailbox.IpmSubtree))
                {
                    Head(w, rop, index, MapiError.NotSupported);
                    return true;
                }
                var folder = mailbox.Folder(IdFromKey(key));
                long dbId;
                if (!(parent.DbId != 0 ? mailbox.CanWrite(parent) : mailbox.CanAddTopFolder) ||
                    folder is { DbId: not 0 } && !mailbox.CanWrite(folder))
                {
                    Head(w, rop, index, MapiError.NoAccess);
                    return true;
                }
                if (folder is { DbId: not 0 })
                {
                    dbId = folder.DbId;
                    if (FolderType.IsUserCreated(folder.Type) && !store.IsDescendant(user, parent.DbId, dbId) &&
                        !store.FolderNameTaken(user, parent.DbId, name, dbId))
                        store.UpdateFolder(user, dbId, parent.DbId, name);
                }
                else
                {
                    var existing = store.Folders(user).FirstOrDefault(f => f.ParentId == parent.DbId &&
                        f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (existing is not null && (mailbox.Stored(existing.Id) is not { } shown || !mailbox.CanWrite(shown)))
                    {
                        Head(w, rop, index, MapiError.NoAccess);
                        return true;
                    }
                    dbId = existing?.Id ?? store.CreateFolder(user, parent.DbId, name);
                    if (new Guid(key.AsSpan(0, 16)) == mailbox.ReplicaGuid)
                        store.SetOutlookId(MailStore.MapiFolderKind, dbId, (long)MapiMailbox.CounterOf(IdFromKey(key)));
                }
                Remember(collector.State, IdFromKey(key), store.ChangeNumbers(MailStore.MapiFolderKind, dbId).Change);
                MailboxChanged();
                Head(w, rop, index);
                w.U64(0);
                return true;
            }

            case 0x74: // SynchronizationImportDeletes
            {
                var flags = r.U8();
                var values = Values(r);
                if (Object<Collector>(handles, index) is not { } collector)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var ids = values.Values.OfType<byte[][]>().SelectMany(v => v).Where(k => k.Length == 22).Select(IdFromKey).ToArray();
                if ((flags & 0x01) != 0) // folders
                {
                    foreach (var folder in ids.Select(mailbox.Folder))
                        if (folder is { DbId: not 0 } && FolderType.IsUserCreated(folder.Type) && mailbox.CanWrite(folder))
                            store.DeleteFolder(user, folder.DbId);
                }
                else Delete(collector.Folder, ids);
                MailboxChanged();
                Head(w, rop, index);
                return true;
            }

            case 0x78: // SynchronizationImportMessageMove
            {
                byte[] Block() => r.Bytes(checked((int)r.U32()));
                var fromFolder = Block();
                var fromMessage = Block();
                Block();
                var newKey = Block();
                Block();
                var collector = Object<Collector>(handles, index);
                var source = fromFolder.Length == 22 ? mailbox.Folder(IdFromKey(fromFolder)) : null;
                var entry = source is not null && fromMessage.Length == 22
                    ? InFolder(source, [IdFromKey(fromMessage)]).FirstOrDefault() : null;
                if (collector is not { Folder.DbId: not 0 } || source is null || entry is null)
                {
                    Head(w, rop, index, MapiError.NotFound);
                    return true;
                }
                if (!Transfer(source, collector.Folder, entry, copy: false))
                {
                    Head(w, rop, index, MapiError.NoAccess);
                    return true;
                }
                if (newKey.Length == 22 && new Guid(newKey.AsSpan(0, 16)) == mailbox.ReplicaGuid)
                {
                    store.SetOutlookId(entry.Kind, entry.DbId, (long)MapiMailbox.CounterOf(IdFromKey(newKey)));
                    Remember(collector.State, IdFromKey(newKey), store.ChangeNumbers(entry.Kind, entry.DbId).Change);
                }
                MailboxChanged();
                Head(w, rop, index);
                w.U64(0);
                return true;
            }

            case 0x80: // SynchronizationImportReadStateChanges
            {
                var data = new MapiReader(r.Bytes(r.U16()));
                var collector = Object<Collector>(handles, index);
                while (data.Remaining > 0)
                {
                    var key = data.Bytes(data.U16());
                    var read = data.U8() != 0;
                    if (collector is null || key.Length != 22 || !mailbox.CanWrite(collector.Folder) ||
                        InFolder(collector.Folder, [IdFromKey(key)]).FirstOrDefault() is not { Kind: MailStore.MapiMessageKind } entry)
                        continue;
                    store.SetRead(user, entry.DbId, read);
                    var change = store.ChangeNumbers(entry.Kind, entry.DbId).Read;
                    collector.State.Read.Add(mailbox.ReplicaGuid, (ulong)change);
                }
                MailboxChanged();
                Head(w, rop, index, collector is null ? MapiError.NullObject : MapiError.Success);
                return true;
            }

            case 0x93: // SetLocalReplicaMidsetDeleted
                r.Bytes(r.U16());
                Head(w, rop, index);
                return true;

            default:
                return false;
        }
    }

    private static Dictionary<int, object> Values(MapiReader r)
    {
        var count = r.U16();
        var values = new Dictionary<int, object>();
        for (var i = 0; i < count; i++)
        {
            var tag = r.U32();
            values[(int)(tag >> 16)] = PropValue.Read(r, (int)(tag & 0xFFFF));
        }
        return values;
    }

    // A source key is a replica GUID and a counter; an identifier holds the same counter after the replica number.
    private static ulong IdFromKey(byte[] key)
    {
        ulong id = 1;
        for (var i = 0; i < 6; i++) id |= (ulong)key[16 + i] << (16 + 8 * i);
        return id;
    }

    private void Remember(SyncState state, ulong id, long change)
    {
        state.Given.Add(mailbox.ReplicaGuid, MapiMailbox.CounterOf(id));
        state.Seen.Add(mailbox.ReplicaGuid, (ulong)change);
    }

    // The next piece of a stream. Markers, tags and fixed values are never cut in two.
    private (byte[] Data, bool Done) Next(Download download, int size)
    {
        download.Chunks ??= Stream(download).GetEnumerator();
        var result = new MemoryStream();
        while (true)
        {
            if (download.Current is null)
            {
                if (!download.Chunks.MoveNext()) return (result.ToArray(), true);
                (download.Current, download.Offset) = (download.Chunks.Current, 0);
            }
            var writer = download.Current;
            var room = size - (int)result.Length;
            var end = writer.Cut(download.Offset, room);
            result.Write(writer.Slice(download.Offset, end - download.Offset));
            download.Offset = end;
            if (end < writer.Length) return (result.ToArray(), false);
            download.Current = null;
        }
    }

    private FastTransferWriter NewWriter() => new(mailbox.NameOf);

    private IEnumerable<FastTransferWriter> Stream(Download download)
    {
        if (download.StateOnly)
        {
            var only = NewWriter();
            download.State.Write(only, download.Contents);
            yield return only;
            yield break;
        }
        foreach (var piece in download.Copy ?? (download.Contents ? ContentStream(download) : HierarchyStream(download)))
            yield return piece;
    }

    private IEnumerable<FastTransferWriter> ContentStream(Download download)
    {
        var store = mailbox.Store;
        var replica = mailbox.ReplicaGuid;
        var state = download.State;
        var folder = download.Folder!;
        var last = store.LastChange();
        // Outlook asks for mail and items, for its own settings messages, or for both.
        List<Entry> entries = [.. (download.Flags & 0x20) != 0 ? Contents(folder) : [], .. (download.Flags & 0x10) != 0 ? SettingsOf(folder) : []];
        var existing = Contents(folder).Concat(SettingsOf(folder)).Select(e => MapiMailbox.CounterOf(e.Id)).ToHashSet();
        var readChanged = new List<(ulong Id, bool Read)>();

        foreach (var entry in Enumerable.Reverse(entries))
        {
            var (change, readChange) = store.ChangeNumbers(entry.Kind, entry.DbId);
            var counter = MapiMailbox.CounterOf(entry.Id);
            var setting = entry.Kind == MailStore.MapiSettingKind;
            var known = state.Given.Contains(replica, counter);
            if (known && (setting ? state.SeenFai : state.Seen).Contains(replica, (ulong)change))
            {
                if ((download.Flags & 0x08) != 0 && readChange > 1 && !state.Read.Contains(replica, (ulong)readChange) &&
                    store.GetMessage(mailbox.User.Id, entry.DbId) is { } info)
                    readChanged.Add((counter, info.Read));
                continue;
            }
            if (MapiMessage.Open(mailbox, entry.Kind, entry.DbId) is not { } message) continue;
            var w = NewWriter();
            w.Marker(FastTransferWriter.Change);
            w.Property(Pid.SourceKey, mailbox.SourceKey(entry.Id));
            w.Property(Pid.LastModificationTime, message.Get(Pid.LastModificationTime) ?? message.Get(Pid.MessageDeliveryTime) ?? DateTime.UtcNow);
            var changeKey = mailbox.SourceKey(MapiMailbox.MakeId((ulong)change));
            w.Property(Pid.ChangeKey, changeKey);
            w.Property(Pid.PredecessorChangeList, (byte[])[(byte)changeKey.Length, .. changeKey]);
            w.Property(0x67AA, setting);
            if ((download.Extra & 0x1) != 0) w.Property(Pid.Mid, PropType.Int64, (long)entry.Id);
            if ((download.Extra & 0x2) != 0) w.Property(Pid.MessageSize, message.Get(Pid.MessageSize) ?? 0);
            if ((download.Extra & 0x4) != 0) w.Property(0x67A4, PropType.Int64, (long)MapiMailbox.MakeId((ulong)change));
            w.Marker(FastTransferWriter.Message);

            // The list names properties to leave out, unless the flag says it names the only ones wanted.
            var only = (download.Flags & 0x80) != 0;
            foreach (var id in message.Ids.Order())
                if (!NotInStream.Contains(id) && download.PropertyIds.Contains(id) == only && message.Get(id) is { } value)
                    w.Property(id, value);

            Parts(w, message, 0);
            yield return w;
        }

        var tail = NewWriter();
        // Kept in the state: what was just listed, and what was held of the kinds not asked about.
        var present = entries.Select(e => MapiMailbox.CounterOf(e.Id)).ToHashSet();
        present.UnionWith(existing.Where(c => state.Given.Contains(replica, c)));
        if ((download.Flags & 0x02) == 0)
        {
            var gone = state.Given.Except(replica, existing.ToList()).ToList();
            if (gone.Count > 0)
            {
                tail.Marker(FastTransferWriter.Deletions);
                tail.Property(0x67E5, IdSet.SerializeShort(gone));
            }
        }
        if (readChanged.Count > 0)
        {
            tail.Marker(FastTransferWriter.ReadChanges);
            foreach (var (tag, read) in new[] { (0x402D, true), (0x402E, false) })
            {
                var ids = readChanged.Where(c => c.Read == read).Select(c => (c.Id, c.Id)).ToList();
                if (ids.Count > 0) tail.Property(tag, IdSet.SerializeShort(ids));
            }
        }
        state.Given = new IdSet();
        foreach (var counter in present) state.Given.Add(replica, counter);
        state.Seen = new IdSet();
        state.Seen.Add(replica, 1, (ulong)last);
        state.SeenFai = state.Seen;
        state.Read = state.Seen;
        state.Write(tail, contents: true);
        tail.Marker(FastTransferWriter.End);
        yield return tail;
    }

    private const int Recipients = 0x0E12, Attachments = 0x0E13, AttachData = 0x3701,
        SubfolderTable = 0x360E, NormalContents = 0x360F, AssociatedContents = 0x3610;

    private IEnumerable<FastTransferWriter> CopyMessage(MapiMessage message, Func<int, bool> wanted, bool inside)
    {
        var w = NewWriter();
        Body(w, message, wanted);
        Parts(w, message, 0, inside && wanted(Recipients), inside && wanted(Attachments));
        yield return w;
    }

    private IEnumerable<FastTransferWriter> CopyAttachment(AttachmentHandle source, Func<int, bool> wanted)
    {
        var w = NewWriter();
        AttachmentContent(w, source.Message, source.Attachment, 0, wanted);
        yield return w;
    }

    // A folder's properties, then its settings messages, its items and the folders in it.
    private IEnumerable<FastTransferWriter> CopyFolder(MapiFolder folder, Func<int, bool> wanted, bool inside, int depth)
    {
        var w = NewWriter();
        var properties = mailbox.FolderProperties(folder);
        foreach (var id in properties.Ids.Order())
            if (!NotInStream.Contains(id) && wanted(id) && properties.Get(id) is { } value) w.Property(id, value);
        yield return w;
        if (!inside) yield break;
        foreach (var (property, entries, start) in new[]
                 {
                     (AssociatedContents, SettingsOf(folder), FastTransferWriter.StartAssociated),
                     (NormalContents, Contents(folder), FastTransferWriter.StartMessage)
                 })
        {
            if (!wanted(property)) continue;
            var head = NewWriter();
            head.Property(0x4016, PropType.Int32, property << 16 | 0x000D);
            yield return head;
            foreach (var entry in entries)
            {
                if (MapiMessage.Open(mailbox, entry.Kind, entry.DbId) is not { } message) continue;
                var item = NewWriter();
                item.Marker(start);
                Body(item, message, _ => true);
                Parts(item, message, 0);
                item.Marker(FastTransferWriter.EndMessage);
                yield return item;
            }
        }
        if (!wanted(SubfolderTable) || depth >= 16) yield break;
        var children = NewWriter();
        children.Property(0x4016, PropType.Int32, SubfolderTable << 16 | 0x000D);
        yield return children;
        foreach (var child in mailbox.Folders().Where(f => f.ParentId == folder.Id).ToList())
        {
            var begin = NewWriter();
            begin.Marker(FastTransferWriter.StartSubfolder);
            yield return begin;
            foreach (var piece in CopyFolder(child, _ => true, true, depth + 1)) yield return piece;
            var end = NewWriter();
            end.Marker(FastTransferWriter.EndFolder);
            yield return end;
        }
    }

    private static void Body(FastTransferWriter w, MapiMessage message, Func<int, bool> wanted)
    {
        foreach (var id in message.Ids.Order())
            if (!NotInStream.Contains(id) && wanted(id) && message.Get(id) is { } value) w.Property(id, value);
    }

    // The recipients and attachments of a message, including messages attached to it.
    private static void Parts(FastTransferWriter w, MapiMessage message, int depth, bool recipients = true, bool attachments = true)
    {
        if (recipients) w.Property(0x4016, PropType.Int32, 0x0E12000D); // the recipients that follow replace any held
        var row = 0;
        foreach (var recipient in recipients ? message.Recipients : [])
        {
            w.Marker(FastTransferWriter.StartRecipient);
            w.Property(Pid.RowId, row++);
            w.Property(Pid.DisplayName, recipient.Name);
            w.Property(Pid.AddressType, "SMTP");
            w.Property(Pid.EmailAddress, recipient.Email);
            w.Property(Pid.SmtpAddress, recipient.Email);
            w.Property(Pid.RecipientType, recipient.Type);
            w.Property(Pid.ObjectType, 6);
            w.Property(Pid.DisplayType, 0);
            w.Marker(FastTransferWriter.EndRecipient);
        }
        if (!attachments) return;
        w.Property(0x4016, PropType.Int32, 0x0E13000D);
        foreach (var attachment in message.Attachments)
        {
            w.Marker(FastTransferWriter.NewAttach);
            w.Property(Pid.AttachNumber, attachment.Number);
            AttachmentContent(w, message, attachment, depth, _ => true);
            w.Marker(FastTransferWriter.EndAttach);
        }
    }

    private static void AttachmentContent(FastTransferWriter w, MapiMessage message, MapiAttachment attachment, int depth,
        Func<int, bool> wanted)
    {
        foreach (var id in attachment.Ids.Order())
            if (id != Pid.AttachNumber && wanted(id) && attachment.Get(id) is { } value) w.Property(id, value);
        if (attachment.Get(Pid.AttachMethod) is not MapiAttachment.EmbeddedMethod || depth >= 4 || !wanted(AttachData) ||
            message.Embed(attachment, create: false) is not { } held) return;
        w.Marker(FastTransferWriter.StartEmbed);
        Body(w, held, _ => true);
        Parts(w, held, depth + 1);
        w.Marker(FastTransferWriter.EndEmbed);
    }

    // Properties that say where a copy is, which the other side works out for itself.
    private static readonly HashSet<int> NotInStream =
    [
        Pid.Mid, Pid.FolderId, Pid.ParentFolderId, Pid.InstId, Pid.InstanceNum, Pid.RowType, Pid.EntryId, Pid.ParentEntryId,
        Pid.InstanceKey, Pid.RecordKey, Pid.SourceKey, Pid.ParentSourceKey, Pid.ChangeKey, Pid.PredecessorChangeList,
        Pid.Access, Pid.AccessLevel, Pid.ObjectType, Pid.LastModificationTime, Pid.MessageSize, Pid.HasAttachments, Pid.Read
    ];

    private IEnumerable<FastTransferWriter> HierarchyStream(Download download)
    {
        var store = mailbox.Store;
        var replica = mailbox.ReplicaGuid;
        var state = download.State;
        var last = store.LastChange();
        var all = mailbox.Folders();
        var present = new List<ulong>();
        var w = NewWriter();

        // Parents come before their children.
        var top = download.Folder!.Id;
        var queue = new Queue<MapiFolder>(all.Where(f => f.ParentId == top));
        while (queue.TryDequeue(out var folder) && present.Count < 5000)
        {
            foreach (var child in all.Where(f => f.ParentId == folder.Id)) queue.Enqueue(child);
            var counter = MapiMailbox.CounterOf(folder.Id);
            present.Add(counter);
            var change = folder.DbId == 0 ? 1 : store.ChangeNumbers(MailStore.MapiFolderKind, folder.DbId).Change;
            if (state.Given.Contains(replica, counter) && state.Seen.Contains(replica, (ulong)change)) continue;
            var properties = mailbox.FolderProperties(folder, all);
            var changeKey = mailbox.SourceKey(MapiMailbox.MakeId((ulong)change));
            w.Marker(FastTransferWriter.Change);
            w.Property(Pid.ParentSourceKey, folder.ParentId == top ? [] : mailbox.SourceKey(folder.ParentId));
            w.Property(Pid.SourceKey, mailbox.SourceKey(folder.Id));
            w.Property(Pid.LastModificationTime, properties.Get(Pid.LastModificationTime)!);
            w.Property(Pid.ChangeKey, changeKey);
            w.Property(Pid.PredecessorChangeList, (byte[])[(byte)changeKey.Length, .. changeKey]);
            w.Property(Pid.DisplayName, folder.Name);
            if ((download.Extra & 0x1) != 0) w.Property(Pid.FolderId, PropType.Int64, (long)folder.Id);
            w.Property(Pid.ParentFolderId, PropType.Int64, (long)folder.ParentId);
            foreach (var id in new[]
                     {
                         Pid.FolderType, Pid.ContainerClass, Pid.Comment, Pid.AttributeHidden, Pid.ContentCount,
                         Pid.ContentUnread, Pid.Subfolders, 0x36D0, 0x36D1, 0x36D3, 0x36D4, Pid.DraftsEntryId
                     }.Union(mailbox.IsShared ? [] : store.FolderSettings(mailbox.User.Id, (long)counter).Select(s => s.Id)))
                if (properties.Get(id) is { } value) w.Property(id, value);
        }

        var gone = state.Given.Except(replica, present).ToList();
        if (gone.Count > 0 && (download.Flags & 0x02) == 0)
        {
            w.Marker(FastTransferWriter.Deletions);
            w.Property(0x67E5, IdSet.SerializeShort(gone));
        }
        state.Given = new IdSet();
        foreach (var counter in present) state.Given.Add(replica, counter);
        state.Seen = new IdSet();
        state.Seen.Add(replica, 1, (ulong)last);
        state.Write(w, contents: false);
        w.Marker(FastTransferWriter.End);
        yield return w;
    }
}
