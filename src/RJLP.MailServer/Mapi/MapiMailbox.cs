using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>A folder as Outlook sees it: a stored one, or one of the fixed folders every mailbox has.</summary>
/// <param name="DbId">The stored folder, or 0 for a folder that only exists for Outlook.</param>
public sealed record MapiFolder(ulong Id, ulong ParentId, string Name, long DbId, int Type, string Class = "IPF.Note");

/// <summary>One mailbox seen through MAPI: identifiers and the properties of the store and folders.</summary>
/// <param name="user">Whose mailbox it is.</param>
/// <param name="actor">Who is signed in, when that is someone the mailbox is shared with.</param>
public sealed class MapiMailbox(MailStore store, ServerOptions options, User user, User? actor = null)
{
    private Share? _share;
    private bool _shareRead;

    /// <summary>The signed-in person.</summary>
    public User Actor => actor ?? user;
    /// <summary>True when the signed-in person is not the owner: only what is shared can be reached.</summary>
    public bool IsShared => Actor.Id != user.Id;

    /// <summary>What the owner has shared with the signed-in person. Read again after <see cref="Refresh"/>.</summary>
    public Share? Share
    {
        get
        {
            if (!_shareRead) (_share, _shareRead) = (IsShared ? store.AccessTo(Actor.Id).GetValueOrDefault(user.Id) : null, true);
            return _share;
        }
    }

    /// <summary>Forgets what was known about sharing, so that a withdrawn grant stops at once.</summary>
    public void Refresh() => _shareRead = false;

    /// <summary>What the signed-in person may do with a folder. Every read and write of a shared mailbox asks here.</summary>
    public Access AccessFor(MapiFolder folder)
    {
        if (!IsShared) return Access.Write;
        if (Share is not { SeesSomething: true } share)
            return Access.None;
        // Folders that only exist for Outlook can be looked at; nothing in them is kept.
        if (folder.DbId == 0) return Access.Read;
        if (folder.Type is Storage.FolderType.Drafts or Storage.FolderType.Outbox) return Access.None;
        return share.For(Storage.FolderType.KindOf(folder.Type));
    }

    public bool CanRead(MapiFolder folder) => AccessFor(folder) != Access.None;

    /// <summary>
    /// Whether appointments, contacts, tasks and notes in this folder are shown. Deleted Items holds all of them,
    /// whatever is shared, so someone else sees none there.
    /// </summary>
    public bool ShowsItemsIn(MapiFolder folder) => !IsShared || Storage.FolderType.KindOf(folder.Type) != FolderKind.Mail;
    public bool CanWrite(MapiFolder folder) => AccessFor(folder) == Access.Write;

    /// <summary>True if folders can be made at the top of the mailbox.</summary>
    public bool CanAddTopFolder => !IsShared || Share?.Mail == Access.Write;

    // Numbers below these are the fixed folders.
    private const ulong FolderBase = 0x0100_0000_0000, MessageBase = 0x0200_0000_0000, ChosenBase = 0x0300_0000_0000,
        ItemBase = 0x0400_0000_0000, ItemEnd = 0x0500_0000_0000, SettingBase = 0x0800_0000_0000, SettingEnd = 0x0900_0000_0000;
    private readonly Dictionary<(Guid, uint), int> _named = [];

    /// <summary>The number this mailbox uses for a named property.</summary>
    public int Named(Guid set, uint lid)
    {
        if (_named.TryGetValue((set, lid), out var id)) return id;
        return _named[(set, lid)] = store.NamedPropertyId(user.Id, $"{set:N}:l{lid}") ?? 0;
    }

    /// <summary>The number for a property known by a name rather than a number.</summary>
    public int Named(Guid set, string name) => store.NamedPropertyId(user.Id, $"{set:N}:n{name}") ?? 0;

    /// <summary>What a property number at or above 0x8000 stands for.</summary>
    public (Guid Set, uint Lid, string? Name)? NameOf(int id)
    {
        if (store.NamedProperty(user.Id, id) is not { } key) return null;
        return key[33] == 'l' ? (Guid.Parse(key[..32]), uint.Parse(key[34..]), null) : (Guid.Parse(key[..32]), 0, key[34..]);
    }
    public const ulong Root = 1, DeferredAction = 2, SpoolerQueue = 3, IpmSubtree = 4, CommonViews = 9, Schedule = 10,
        Search = 11, Views = 12, Shortcuts = 13;

    public User User => user;
    public MailStore Store => store;
    public ServerOptions Options => options;

    public Guid MailboxGuid { get; } = Derive("mailbox", user.Id);
    public Guid ReplicaGuid { get; } = Derive("replica", user.Id);

    private static Guid Derive(string kind, long id) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"activesync-mapi:{kind}:{id}")));

    /// <summary>The distinguished name Outlook knows a mailbox by.</summary>
    public static string DnOf(string email) => $"/o=ActiveSync/ou=Exchange Administrative Group/cn=Recipients/cn={email}";

    /// <summary>The address inside a distinguished name made by <see cref="DnOf"/>, or null.</summary>
    public static string? EmailOfDn(string dn)
    {
        const string marker = "/cn=Recipients/cn=";
        var at = dn.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? null : dn[(at + marker.Length)..];
    }

    // An identifier is a two byte replica number (1) followed by a six byte counter, most significant byte first.
    public static ulong MakeId(ulong counter)
    {
        ulong id = 1;
        for (var i = 0; i < 6; i++) id |= ((counter >> (8 * (5 - i))) & 0xFF) << (16 + 8 * i);
        return id;
    }

    public static ulong CounterOf(ulong id)
    {
        ulong counter = 0;
        for (var i = 0; i < 6; i++) counter = (counter << 8) | ((id >> (16 + 8 * i)) & 0xFF);
        return counter;
    }

    public static ulong FolderId(long dbId) => MakeId(FolderBase + (ulong)dbId);
    /// <summary>The identifier of a message (kind 0) or of a calendar, contact, task or note item (kind 1).</summary>
    public ulong IdOf(int kind, long dbId) => MakeId(store.OutlookId(kind, dbId) is { } chosen
        ? (ulong)chosen : kind switch
        {
            MailStore.MapiItemKind => ItemBase, MailStore.MapiSettingKind => SettingBase, _ => MessageBase
        } + (ulong)dbId);

    /// <summary>As <see cref="IdOf"/>, where the number Outlook chose (0 for none) is already known.</summary>
    public static ulong IdFor(int kind, long dbId, long chosen) => MakeId(chosen != 0
        ? (ulong)chosen : (kind == MailStore.MapiItemKind ? ItemBase : MessageBase) + (ulong)dbId);

    /// <summary>What an identifier refers to. The caller still has to check it belongs to this mailbox.</summary>
    public (int Kind, long DbId)? Resolve(ulong id)
    {
        var c = CounterOf(id);
        if (c is >= MessageBase and < ChosenBase) return (MailStore.MapiMessageKind, (long)(c - MessageBase));
        if (c is >= ItemBase and < ItemEnd) return (MailStore.MapiItemKind, (long)(c - ItemBase));
        if (c is >= SettingBase and < SettingEnd) return (MailStore.MapiSettingKind, (long)(c - SettingBase));
        return store.ByOutlookId((long)c) is { } found ? (found.Kind, found.Id) : null;
    }

    /// <summary>The six byte counter of an identifier as it appears inside keys and entry ids.</summary>
    public static byte[] Counter(ulong id) => BitConverter.GetBytes(id)[2..8];

    public byte[] SourceKey(ulong id) => [.. ReplicaGuid.ToByteArray(), .. Counter(id)];

    public byte[] FolderEntryId(ulong folderId) => new MapiWriter()
        .U32(0).Guid(MailboxGuid).U16(1).Guid(ReplicaGuid).Bytes(Counter(folderId)).U16(0).ToArray();

    public byte[] MessageEntryId(ulong folderId, ulong messageId) => new MapiWriter()
        .U32(0).Guid(MailboxGuid).U16(7).Guid(ReplicaGuid).Bytes(Counter(folderId)).U16(0)
        .Guid(ReplicaGuid).Bytes(Counter(messageId)).U16(0).ToArray();

    /// <summary>The address book entry id of a person (MS-OXCDATA 2.2.5.2).</summary>
    public static byte[] AddressBookEntryId(string dn, int displayType = 0) => new MapiWriter()
        .U32(0).Bytes(Nspi.Provider).U32(1).U32((uint)displayType).Ascii(dn).ToArray();

    private static string ClassOf(int type) => Storage.FolderType.KindOf(type) switch
    {
        FolderKind.Calendar => "IPF.Appointment",
        FolderKind.Contacts => "IPF.Contact",
        FolderKind.Tasks => "IPF.Task",
        FolderKind.Notes => "IPF.StickyNote",
        _ => "IPF.Note"
    };

    /// <summary>Every folder, the fixed ones first.</summary>
    public List<MapiFolder> Folders()
    {
        var fixedIds = new (ulong Id, ulong Parent, string Name)[]
        {
            (Root, 0, ""), (DeferredAction, Root, "Deferred Action"), (SpoolerQueue, Root, "Spooler Queue"),
            (IpmSubtree, Root, "Top of Information Store"), (CommonViews, Root, "Common Views"),
            (Schedule, Root, "Schedule"), (Search, Root, "Finder"), (Views, Root, "Views"), (Shortcuts, Root, "Shortcuts")
        };
        var list = fixedIds.Select(f => new MapiFolder(MakeId(f.Id), f.Parent == 0 ? 0 : MakeId(f.Parent), f.Name, 0, 0)).ToList();
        var stored = store.Folders(user.Id).ToList();
        if (IsShared)
            stored = stored.Where(f => CanRead(new MapiFolder(0, 0, f.Name, f.Id, f.Type))).ToList();
        // A folder Outlook made while offline keeps the number Outlook gave it.
        var ids = stored.ToDictionary(f => f.Id, f => store.OutlookId(MailStore.MapiFolderKind, f.Id) is { } chosen
            ? MakeId((ulong)chosen) : FolderId(f.Id));
        list.AddRange(stored.Select(f => new MapiFolder(ids[f.Id],
            ids.TryGetValue(f.ParentId, out var parent) ? parent : MakeId(IpmSubtree), f.Name, f.Id, f.Type, ClassOf(f.Type))));
        return list;
    }

    public MapiFolder? Folder(ulong id) => Folders().FirstOrDefault(f => f.Id == id);

    /// <summary>The folder stored under a database id.</summary>
    public MapiFolder? Stored(long dbId) => Folders().FirstOrDefault(f => f.DbId == dbId);

    public MapiFolder OfType(int type) => Folders().First(f => f.DbId == store.FolderOfType(user.Id, type).Id);

    // The identifier of a standard folder, whether or not the signed-in person may open it.
    private ulong IdOfType(int type)
    {
        var dbId = store.FolderOfType(user.Id, type).Id;
        return store.OutlookId(MailStore.MapiFolderKind, dbId) is { } chosen ? MakeId((ulong)chosen) : FolderId(dbId);
    }

    /// <summary>The thirteen folders a sign-in names, in the order the protocol fixes.</summary>
    public ulong[] LogonFolders() =>
    [
        MakeId(Root), MakeId(DeferredAction), MakeId(SpoolerQueue), MakeId(IpmSubtree),
        IdOfType(Storage.FolderType.Inbox), IdOfType(Storage.FolderType.Outbox), IdOfType(Storage.FolderType.Sent),
        IdOfType(Storage.FolderType.Deleted),
        MakeId(CommonViews), MakeId(Schedule), MakeId(Search), MakeId(Views), MakeId(Shortcuts)
    ];

    public IPropertyObject StoreProperties()
    {
        var (_, bytes) = store.Usage(user.Id);
        var self = AddressBookEntryId(DnOf(Actor.Email));
        var owner = AddressBookEntryId(DnOf(user.Email));
        var bag = new PropertyBag
        {
            [Pid.DisplayName] = user.Email,
            [Pid.ObjectType] = 1,
            [Pid.MailboxOwnerName] = user.DisplayName,
            [Pid.UserEntryId] = self,
            [Pid.MailboxOwnerEntryId] = owner,
            [Pid.StoreSupportMask] = 0x00040000 | 0x1 | 0x4 | 0x8 | 0x10 | 0x20, // entry ids, creating, modifying, submitting, Unicode
            [Pid.StoreState] = 0,
            [Pid.MessageSize] = (int)Math.Min(bytes, int.MaxValue),
            [Pid.MaxSubmitMessageSize] = options.MaxMessageBytes / 1024,
            [Pid.OutOfOfficeState] = false,
            [Pid.RecordKey] = MailboxGuid.ToByteArray(),
            [Pid.InstanceKey] = MailboxGuid.ToByteArray()
        };
        if (user.QuotaMb > 0) bag[Pid.ProhibitSendQuota] = user.QuotaMb * 1024;
        Overlay(bag, 0);
        return bag;
    }

    public IPropertyObject FolderProperties(MapiFolder folder, List<MapiFolder>? all = null)
    {
        all ??= Folders();
        // Deleted Items holds appointments, contacts and tasks as well as mail.
        var readable = folder.DbId != 0 && CanRead(folder);
        var mail = readable && Storage.FolderType.KindOf(folder.Type) == FolderKind.Mail ? store.Messages(user.Id, folder.DbId) : [];
        var items = readable && ShowsItemsIn(folder) ? store.ItemVersions(user.Id, folder.DbId) : [];
        var write = CanWrite(folder);
        var depth = 0;
        for (var parent = folder.ParentId; parent != 0 && depth < 64; depth++)
            parent = all.FirstOrDefault(f => f.Id == parent)?.ParentId ?? 0;
        var bag = new PropertyBag
        {
            [Pid.DisplayName] = folder.Name,
            [Pid.FolderId] = (long)folder.Id,
            [Pid.ParentFolderId] = (long)folder.ParentId,
            [Pid.ContainerClass] = folder.Class,
            [Pid.ContentCount] = mail.Count + items.Count,
            [Pid.ContentUnread] = mail.Count(m => !m.Read),
            [Pid.AssociatedContentCount] = IsShared ? 0 : store.Settings(user.Id, (long)CounterOf(folder.Id)).Count,
            [Pid.Subfolders] = all.Any(f => f.ParentId == folder.Id),
            [Pid.FolderType] = folder.ParentId == 0 ? 0 : 1,
            [Pid.ObjectType] = 3,
            [Pid.Access] = write ? 0x3F : 0x02,
            [Pid.Rights] = !IsShared ? 0x7FB : write ? 0x47B : 0x401,
            [Pid.Depth] = depth,
            [Pid.MessageSize] = mail.Sum(m => m.Size),
            [Pid.AttributeHidden] = false,
            [Pid.Comment] = "",
            [Pid.EntryId] = FolderEntryId(folder.Id),
            [Pid.ParentEntryId] = FolderEntryId(folder.ParentId == 0 ? folder.Id : folder.ParentId),
            [Pid.InstanceKey] = Counter(folder.Id),
            [Pid.RecordKey] = FolderEntryId(folder.Id),
            [Pid.SourceKey] = SourceKey(folder.Id),
            [Pid.ParentSourceKey] = SourceKey(folder.ParentId),
            [Pid.ChangeKey] = SourceKey(MakeId((ulong)(folder.DbId == 0 ? 1 : store.ChangeNumbers(MailStore.MapiFolderKind, folder.DbId).Change))),
            [Pid.CreationTime] = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            [Pid.LastModificationTime] = mail.Count > 0 ? mail.Max(m => m.Received) : new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        // Outlook finds its special folders through the root and the inbox (MS-OXOSFLD).
        if (folder.Id == MakeId(Root) || folder.Type == Storage.FolderType.Inbox)
            foreach (var (property, type) in new[]
                     {
                         (0x36D0, Storage.FolderType.Calendar), (0x36D1, Storage.FolderType.Contacts), (0x36D3, Storage.FolderType.Notes),
                         (0x36D4, Storage.FolderType.Tasks), (Pid.DraftsEntryId, Storage.FolderType.Drafts)
                     })
                if (all.FirstOrDefault(f => f.DbId != 0 && f.Type == type) is { } special)
                    bag[property] = FolderEntryId(special.Id);
        Overlay(bag, (long)CounterOf(folder.Id));
        return bag;
    }

    // What Outlook set itself, such as view settings. It never replaces anything the server works out.
    private void Overlay(PropertyBag bag, long folder)
    {
        if (IsShared) return;
        foreach (var (id, data) in store.FolderSettings(user.Id, folder))
            if (!bag.Has(id) && MapiStored.Read(data).TryGetValue(id, out var value)) bag[id] = value;
    }
}
