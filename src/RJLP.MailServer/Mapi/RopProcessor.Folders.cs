using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

public sealed partial class RopProcessor
{
    /// <summary>Opening, making and clearing folders, and moving what is in them.</summary>
    private bool Folders(int rop, int index, MapiReader r, MapiWriter w, uint[] handles)
    {
        var store = mailbox.Store;
        var user = mailbox.User.Id;
        switch (rop)
        {
            case 0x02: // OpenFolder
            {
                int output = r.U8();
                var id = r.U64();
                r.U8();
                var folder = mailbox.Folder(id) ?? Session(id);
                if (folder is null)
                {
                    Head(w, rop, output, MapiError.NotFound);
                    return true;
                }
                SetHandle(handles, output, new FolderHandle(folder));
                Head(w, rop, output);
                w.U8(0).U8(0); // no rules, not a public folder replica
                return true;
            }

            case 0x1C: // CreateFolder
            {
                int output = r.U8();
                var search = r.U8() == 2;
                var unicode = r.U8() != 0;
                var openExisting = r.U8() != 0;
                r.U8();
                var name = unicode ? r.Unicode() : r.Ascii();
                if (unicode) r.Unicode();
                else r.Ascii(); // comment
                var parent = Object<FolderHandle>(handles, index)?.Folder;
                if (parent is null || name.Length is 0 or > 200)
                {
                    Head(w, rop, output, parent is null ? MapiError.NullObject : MapiError.InvalidParameter);
                    return true;
                }
                MapiFolder folder;
                var existed = false;
                if (search) folder = NewSearch(parent.Id, name);
                else if (parent.DbId != 0 || parent.Id == MapiMailbox.MakeId(MapiMailbox.IpmSubtree))
                {
                    if (!(parent.DbId != 0 ? mailbox.CanWrite(parent) : mailbox.CanAddTopFolder))
                    {
                        Head(w, rop, output, MapiError.NoAccess);
                        return true;
                    }
                    var found = store.Folders(user).FirstOrDefault(f => f.ParentId == parent.DbId &&
                        f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (found is not null && !openExisting)
                    {
                        Head(w, rop, output, MapiError.DuplicateName);
                        return true;
                    }
                    existed = found is not null;
                    // A folder that is there but not shared cannot be had by asking for its name.
                    if (found is not null && (mailbox.Stored(found.Id) is not { } shown || !mailbox.CanWrite(shown)))
                    {
                        Head(w, rop, output, MapiError.NoAccess);
                        return true;
                    }
                    // A folder made under the calendar or contacts holds the same kind of thing.
                    var type = parent.DbId == 0 ? FolderType.UserMail : FolderType.KindOf(parent.Type) switch
                    {
                        FolderKind.Calendar => FolderType.UserCalendar, FolderKind.Contacts => FolderType.UserContacts,
                        FolderKind.Tasks => FolderType.UserTasks, FolderKind.Notes => FolderType.UserNotes, _ => FolderType.UserMail
                    };
                    var dbId = found?.Id ?? store.CreateFolder(user, parent.DbId, name, type);
                    folder = mailbox.Stored(dbId)!;
                }
                else
                {
                    // Outlook's own working folders, outside the part the person sees, last as long as the session.
                    folder = new(MapiMailbox.MakeId(0x0600_0000_0000UL + _nextHandle), parent.Id, name, 0, 0);
                }
                SetHandle(handles, output, new FolderHandle(folder));
                Head(w, rop, output);
                w.U64(folder.Id).Bool(existed);
                if (existed) w.U8(0).U8(0);
                return true;
            }

            case 0x1D: // DeleteFolder
            {
                r.U8();
                var id = r.U64();
                if (RemoveSearch(id))
                {
                    Head(w, rop, index);
                    w.U8(0);
                    return true;
                }
                var folder = mailbox.Folder(id);
                if (folder is null || folder.DbId == 0 || !FolderType.IsUserCreated(folder.Type) || !mailbox.CanWrite(folder))
                {
                    Head(w, rop, index, folder is null ? MapiError.NotFound : MapiError.NoAccess);
                    return true;
                }
                store.DeleteFolder(user, folder.DbId);
                MailboxChanged();
                Head(w, rop, index);
                w.U8(0); // completed in full
                return true;
            }

            case 0x1E or 0x91: // DeleteMessages, HardDeleteMessages: permanent either way
            {
                r.U8();
                r.U8();
                var ids = Ids(r);
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var all = Delete(folder, ids);
                MailboxChanged();
                Head(w, rop, index);
                w.Bool(!all); // not completed in full
                return true;
            }

            case 0x58 or 0x92: // EmptyFolder
            {
                r.U8();
                r.U8();
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null || folder.DbId == 0 || !mailbox.CanWrite(folder))
                {
                    Head(w, rop, index, folder is null || folder.DbId == 0 ? MapiError.NullObject : MapiError.NoAccess);
                    return true;
                }
                Delete(folder, Contents(folder).Select(e => e.Id).ToArray());
                MailboxChanged();
                Head(w, rop, index);
                w.U8(0);
                return true;
            }

            case 0x33: // MoveCopyMessages: here the handle already read is the source
            {
                int destination = r.U8();
                var ids = Ids(r);
                r.U8();
                var copy = r.U8() != 0;
                var from = Object<FolderHandle>(handles, index)?.Folder;
                var to = Object<FolderHandle>(handles, destination)?.Folder;
                if (from is null || to is null || to.DbId == 0)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var moved = Located(from, ids).Count(x => Transfer(x.Home, to, x.Entry, copy));
                MailboxChanged();
                Head(w, rop, index);
                w.Bool(moved < ids.Length); // some could not be moved there
                return true;
            }

            case 0x66: // SetReadFlags
            {
                r.U8();
                var flags = r.U8();
                var ids = Ids(r);
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var messages = Located(folder, ids.Length > 0 ? ids : Contents(folder).Select(e => e.Id).ToArray());
                if ((flags & 0x30) == 0)
                    foreach (var (home, entry) in messages)
                        if (entry.Kind == MailStore.MapiMessageKind && mailbox.CanWrite(home))
                            store.SetRead(user, entry.DbId, (flags & 0x04) == 0);
                MailboxChanged();
                Head(w, rop, index);
                w.U8(0);
                return true;
            }

            case 0x26: // SetReceiveFolder
                r.U64();
                r.Ascii();
                Head(w, rop, index, MapiError.NotSupported);
                return true;

            case 0x27: // GetReceiveFolder
                r.Ascii();
                Head(w, rop, index);
                w.U64(mailbox.OfType(FolderType.Inbox).Id).Ascii("");
                return true;

            case 0x68: // GetReceiveFolderTable
                Head(w, rop, index);
                w.U32(1).U8(0).U64(mailbox.OfType(FolderType.Inbox).Id).Ascii("").U64(PropValue.FileTime(DateTime.UtcNow));
                return true;

            case 0x6D: // GetTransportFolder
                Head(w, rop, index);
                w.U64(mailbox.OfType(FolderType.Outbox).Id);
                return true;

            case 0x7B: // GetStoreState
                Head(w, rop, index);
                w.U32(0);
                return true;

            case 0x49: // GetAddressTypes
                Head(w, rop, index);
                w.U16(2).U16(8).Ascii("EX").Ascii("SMTP");
                return true;

            case 0x60: // GetPerUserLongTermIds: nothing to do with public folders
                r.Guid();
                Head(w, rop, index);
                w.U16(0);
                return true;

            case 0x61: // GetPerUserGuid
                r.Bytes(24);
                Head(w, rop, index, MapiError.NotFound);
                return true;

            case 0x63: // ReadPerUserInformation
                r.Bytes(24);
                r.U8();
                r.U32();
                r.U16();
                Head(w, rop, index);
                w.U8(1).U16(0);
                return true;

            case 0x30: // SetSearchCriteria
            {
                var data = r.Bytes(r.U16());
                var scope = Ids(r);
                var flags = r.U32();
                Head(w, rop, index, Search(Object<FolderHandle>(handles, index)?.Folder, data, scope, flags));
                return true;
            }

            case 0x31: // GetSearchCriteria
            {
                r.U8(); // Unicode
                var wantRestriction = r.U8() != 0;
                var wantFolders = r.U8() != 0;
                if (Object<FolderHandle>(handles, index)?.Folder is not { } folder || Criteria(folder) is not { } criteria)
                {
                    Head(w, rop, index, MapiError.NotFound);
                    return true;
                }
                Head(w, rop, index);
                var data = wantRestriction ? criteria.Data : [];
                var scope = wantFolders ? criteria.Folders : [];
                w.U16(data.Length).Bytes(data).U8(_logonOf).U16(scope.Length);
                foreach (var id in scope) w.U64(id);
                w.U32(criteria.Recursive ? 0x1000u | 0x4u : 0x1000u); // finished
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>A message or item of a folder.</summary>
    private sealed record Entry(int Kind, long DbId, ulong Id);

    /// <summary>The mail and items of a folder: Deleted Items has both.</summary>
    private List<Entry> Contents(MapiFolder folder)
    {
        if (folder.DbId == 0 || !mailbox.CanRead(folder)) return [];
        Entry Of(int kind, long id) => new(kind, id, mailbox.IdOf(kind, id));
        return
        [
            .. mailbox.Store.Messages(mailbox.User.Id, folder.DbId).Select(m => Of(MailStore.MapiMessageKind, m.Id)),
            .. (mailbox.ShowsItemsIn(folder) ? mailbox.Store.ItemVersions(mailbox.User.Id, folder.DbId) : [])
                .Select(i => Of(MailStore.MapiItemKind, i.Id))
        ];
    }

    /// <summary>Outlook's settings messages of a folder, which only the owner sees.</summary>
    private List<Entry> SettingsOf(MapiFolder folder) => mailbox.IsShared ? [] :
        [.. mailbox.Store.Settings(mailbox.User.Id, (long)MapiMailbox.CounterOf(folder.Id))
            .Select(id => new Entry(MailStore.MapiSettingKind, id, mailbox.IdOf(MailStore.MapiSettingKind, id)))];

    // Only what really is in the folder, so a stale list cannot touch something moved since. What a search
    // folder lists is found in the folders it searches.
    private List<(MapiFolder Home, Entry Entry)> Located(MapiFolder folder, ulong[] ids)
    {
        var wanted = ids.ToHashSet();
        return (IsSearch(folder) ? Scope(folder) : [folder])
            .SelectMany(home => Contents(home).Concat(SettingsOf(home)).Where(e => wanted.Contains(e.Id)).Select(e => (home, e)))
            .ToList();
    }

    private List<Entry> InFolder(MapiFolder folder, ulong[] ids) => Located(folder, ids).Select(x => x.Entry).ToList();

    /// <summary>Removes for good. False if some of them could not be.</summary>
    private bool Delete(MapiFolder folder, ulong[] ids)
    {
        var done = 0;
        foreach (var (home, entry) in Located(folder, ids))
        {
            if (entry.Kind == MailStore.MapiSettingKind) mailbox.Store.DeleteSetting(mailbox.User.Id, entry.DbId);
            else if (!mailbox.CanWrite(home)) continue;
            else if (entry.Kind == MailStore.MapiMessageKind) mailbox.Store.DeleteMessage(mailbox.User.Id, entry.DbId);
            else mailbox.Store.DeleteItem(mailbox.User.Id, entry.DbId);
            done++;
        }
        return done >= ids.Length;
    }

    /// <summary>Moves or copies one thing. False if it cannot go there.</summary>
    private bool Transfer(MapiFolder from, MapiFolder to, Entry entry, bool copy)
    {
        var store = mailbox.Store;
        var user = mailbox.User.Id;
        var target = FolderType.KindOf(to.Type);
        var deleting = !copy && to.Type == FolderType.Deleted && to.DbId != 0;
        if (to.DbId == 0 || entry.Kind == MailStore.MapiSettingKind) return false;
        // Moving takes something away, so it needs the right to change both ends; deleting only needs the first.
        if (!copy && !mailbox.CanWrite(from)) return false;
        if (!mailbox.CanWrite(to) && !deleting) return false;
        if (entry.Kind == MailStore.MapiItemKind)
        {
            if (store.GetItem(user, entry.DbId) is not { } item) return false;
            var kind = MapiMessage.KindOfItem(Eas.PimData.Parse(item.Data), from);
            if (to.Type != FolderType.Deleted && target != kind) return false;
            if (!copy) store.MoveItem(user, entry.DbId, to.DbId);
            else store.AddItem(user, to.DbId, item.Data);
            return true;
        }
        if (target != FolderKind.Mail) return false;
        if (!copy) return store.MoveMessage(user, entry.DbId, to.DbId);
        if (store.GetMessage(user, entry.DbId) is not { } message || store.GetRaw(user, entry.DbId) is not { } raw ||
            store.IsOverQuota(mailbox.User)) return false;
        store.AddMessage(user, to.DbId, raw, message.Read, message.Received);
        return true;
    }
}
