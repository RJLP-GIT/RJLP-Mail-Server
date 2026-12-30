namespace RJLP.MailServer.Mapi;

public sealed partial class RopProcessor
{
    /// <summary>Lists of folders, messages and attachments (MS-OXCTABL).</summary>
    private bool Tables(int rop, int index, MapiReader r, MapiWriter w, uint[] handles, int room)
    {
        switch (rop)
        {
            case 0x04: // GetHierarchyTable
            case 0x05: // GetContentsTable
            {
                int output = r.U8();
                var flags = r.U8();
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null)
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                var table = rop == 0x04
                    ? new MapiTable(() => Subfolders(folder, deep: (flags & 0x04) != 0)) { Notifies = (flags & 0x10) == 0 }
                    : new MapiTable(() => Listing(folder, associated: (flags & 0x02) != 0)) { Notifies = (flags & 0x10) == 0 };
                if (rop == 0x05 && RJLP.MailServer.Storage.FolderType.KindOf(folder.Type) == RJLP.MailServer.Storage.FolderKind.Mail)
                    table.Sort([(Pid.MessageDeliveryTime, true)]);
                table.Version = Interlocked.Read(ref _version);
                SetHandle(handles, output, table);
                Head(w, rop, output);
                w.U32((uint)table.Rows.Count);
                return true;
            }

            case 0x21: // GetAttachmentTable
            {
                int output = r.U8();
                r.U8();
                var message = Object<MapiMessage>(handles, index);
                var table = new MapiTable(() => message is not null ? [.. message.Attachments] : []) { Notifies = false };
                SetHandle(handles, output, table);
                Head(w, rop, output);
                return true;
            }

            case 0x12: // SetColumns
            {
                r.U8();
                var tags = Tags(r);
                if (Object<MapiTable>(handles, index) is not { } table) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    table.Columns = tags;
                    Head(w, rop, index);
                    w.U8(0); // done
                }
                return true;
            }

            case 0x13: // SortTable
            {
                r.U8();
                var count = r.U16();
                r.U16();
                r.U16(); // categories are not offered
                var order = new List<(int, bool)>();
                for (var i = 0; i < count; i++)
                {
                    var tag = r.U32();
                    order.Add(((int)(tag >> 16), r.U8() == 1));
                }
                if (Object<MapiTable>(handles, index) is not { } table) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    table.Sort(order);
                    Head(w, rop, index);
                    w.U8(0);
                }
                return true;
            }

            case 0x14: // Restrict
            {
                r.U8();
                var data = r.Bytes(r.U16());
                var table = Object<MapiTable>(handles, index);
                var restriction = data.Length == 0 ? null : MapiValues.ReadRestriction(new MapiReader(data));
                if (table is null) Head(w, rop, index, MapiError.NullObject);
                else if (data.Length > 0 && restriction is null) Head(w, rop, index, MapiError.TooComplex);
                else
                {
                    table.Restrict(restriction);
                    Head(w, rop, index);
                    w.U8(0);
                }
                return true;
            }

            case 0x15: // QueryRows
            {
                var flags = r.U8();
                var forward = r.U8() != 0;
                int wanted = r.U16();
                if (Object<MapiTable>(handles, index) is not { } table)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var rows = table.Rows;
                var position = Math.Clamp(table.Position, 0, rows.Count);
                var body = new MapiWriter();
                var count = 0;
                while (count < wanted && (forward ? position < rows.Count : position > 0))
                {
                    var row = new MapiWriter();
                    MapiValues.WriteRow(row, rows[forward ? position : position - 1], table.Columns, 510, truncate: true);
                    if (body.Length + row.Length > room - 16) break;
                    body.Bytes(row.ToArray());
                    count++;
                    position += forward ? 1 : -1;
                }
                if ((flags & 1) == 0) table.Position = position; // unless told not to move
                // Origin: 0 the start, 1 the middle, 2 the end.
                var origin = forward ? position >= rows.Count ? 2 : 1 : position <= 0 ? 0 : 1;
                Head(w, rop, index);
                w.U8(origin).U16(count).Bytes(body.ToArray());
                return true;
            }

            case 0x16: // GetStatus
                Head(w, rop, index);
                w.U8(0);
                return true;

            case 0x17: // QueryPosition
            {
                if (Object<MapiTable>(handles, index) is not { } table) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    Head(w, rop, index);
                    w.U32((uint)Math.Min(table.Position, table.Rows.Count)).U32((uint)table.Rows.Count);
                }
                return true;
            }

            case 0x18: // SeekRow
            {
                var origin = r.U8();
                var move = unchecked((int)r.U32());
                var report = r.U8() != 0;
                if (Object<MapiTable>(handles, index) is not { } table)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var from = origin switch { 0 => 0, 2 => table.Rows.Count, _ => table.Position };
                var to = (int)Math.Clamp((long)from + move, 0, table.Rows.Count);
                table.Position = to;
                Head(w, rop, index);
                w.Bool(report && to - from != move).U32(unchecked((uint)(to - from)));
                return true;
            }

            case 0x37: // QueryColumnsAll
            {
                if (Object<MapiTable>(handles, index) is not { } table) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    var tags = table.Rows.SelectMany(row => row.Ids.Select(id => (Id: id, Value: row.Get(id))))
                        .Where(p => p.Value is not null).DistinctBy(p => p.Id)
                        .Select(p => (uint)(p.Id << 16 | PropValue.TypeOf(p.Value!))).ToList();
                    Head(w, rop, index);
                    w.U16(tags.Count);
                    foreach (var tag in tags) w.U32(tag);
                }
                return true;
            }

            case 0x4F: // FindRow
            {
                var flags = r.U8();
                var data = r.Bytes(r.U16());
                var origin = r.U8();
                r.Bytes(r.U16()); // bookmarks are not offered
                var table = Object<MapiTable>(handles, index);
                var match = data.Length == 0 ? null : MapiValues.ReadRestriction(new MapiReader(data));
                if (table is null || match is null)
                {
                    Head(w, rop, index, table is null ? MapiError.NullObject : MapiError.TooComplex);
                    return true;
                }
                var rows = table.Rows;
                var back = (flags & 1) != 0;
                var at = origin switch { 0 => 0, 2 => rows.Count - 1, _ => table.Position };
                while (at >= 0 && at < rows.Count && !match(rows[at])) at += back ? -1 : 1;
                if (at < 0 || at >= rows.Count)
                {
                    Head(w, rop, index, MapiError.NotFound);
                    return true;
                }
                table.Position = at;
                Head(w, rop, index);
                w.U8(0).U8(1);
                MapiValues.WriteRow(w, rows[at], table.Columns, 510, truncate: true);
                return true;
            }

            case 0x81: // ResetTable
            {
                if (Object<MapiTable>(handles, index) is not { } table) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    table.Columns = [];
                    table.Sort([]);
                    table.Restrict(null);
                    Head(w, rop, index);
                }
                return true;
            }

            default:
                return false;
        }
    }

    private List<IPropertyObject> Subfolders(MapiFolder parent, bool deep)
    {
        var all = mailbox.Folders();
        var result = new List<IPropertyObject>();
        void Add(ulong id, int depth)
        {
            foreach (var child in all.Where(f => f.ParentId == id))
            {
                result.Add(mailbox.FolderProperties(child, all));
                if (deep && depth < 32) Add(child.Id, depth + 1);
            }
        }
        Add(parent.Id, 0);
        return result;
    }

    private List<IPropertyObject> Listing(MapiFolder folder, bool associated)
    {
        var user = mailbox.User.Id;
        if (associated)
            return SettingsOf(folder).Select(e => mailbox.Store.Setting(user, e.DbId) is { } stored
                    ? (IPropertyObject)MapiMessage.SettingSummary(mailbox, folder, e.DbId, stored.Data) : null)
                .OfType<IPropertyObject>().ToList();
        if (IsSearch(folder)) return Found(folder);
        if (folder.DbId == 0 || !mailbox.CanRead(folder)) return [];
        return
        [
            .. mailbox.Store.Messages(user, folder.DbId).Select(m => new MailRow(mailbox, m, MapiMessage.Summary(mailbox, folder, m))),
            .. (mailbox.ShowsItemsIn(folder) ? mailbox.Store.Items(user, folder.DbId) : [])
                .Select(i => MapiMessage.ItemSummary(mailbox, folder, i))
        ];
    }
}
