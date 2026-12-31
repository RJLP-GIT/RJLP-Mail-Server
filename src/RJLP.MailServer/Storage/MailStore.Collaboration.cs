namespace RJLP.MailServer.Storage;

/// <summary>A contact or calendar event. <see cref="Data"/> is its WBXML-encoded ApplicationData.</summary>
public sealed record PimItem(long Id, long UserId, long FolderId, byte[] Data, int Version);

/// <summary>Who may post to a distribution list.</summary>
public enum PostPolicy
{
    /// <summary>Anyone, including mail arriving from the Internet.</summary>
    Anyone,
    /// <summary>Only people signed in to this server.</summary>
    SignedIn,
    /// <summary>Only signed-in members of the group.</summary>
    Members
}

/// <summary>A set of addresses. With an <see cref="Address"/> it is also a distribution list.</summary>
public sealed record Group(long Id, string Name, string? Address, PostPolicy Policy);

/// <summary>Access levels for shared data.</summary>
public enum Access
{
    /// <summary>Not shared.</summary>
    None,
    /// <summary>Can view.</summary>
    Read,
    /// <summary>Can view and change.</summary>
    Write
}

/// <summary>Permission on one mailbox, granted to either a user or a group.</summary>
public sealed record Share(long Id, long OwnerId, long? UserId, long? GroupId, Access Mail, Access Calendar, Access Contacts, bool SendAs,
    bool OnBehalf = false, bool Invitations = false,
    Access Tasks = Access.None, Access Notes = Access.None)
{
    /// <summary>The level granted for one kind of data.</summary>
    public Access For(FolderKind kind) => kind switch
    {
        FolderKind.Calendar => Calendar,
        FolderKind.Contacts => Contacts,
        FolderKind.Mail => Mail,
        FolderKind.Tasks => Tasks,
        FolderKind.Notes => Notes,
        _ => Access.None
    };

    /// <summary>Whether any folder at all can be seen.</summary>
    public bool SeesSomething => (Mail, Calendar, Contacts, Tasks, Notes) != (Access.None, Access.None, Access.None, Access.None, Access.None);
}

/// <summary>
/// A folder as one particular user sees it: their own, or one shared with them. <see cref="Folder"/> is the
/// stored folder (its UserId is the owner); Name, ParentId and Type are what to show this user.
/// </summary>
public sealed record FolderView(Folder Folder, string Name, long ParentId, int Type, bool CanWrite)
{
    /// <summary>Folder id, used as the ActiveSync CollectionId.</summary>
    public long Id => Folder.Id;
    /// <summary>The mailbox that holds the folder.</summary>
    public long OwnerId => Folder.UserId;
    /// <summary>Mail, calendar or contacts.</summary>
    public FolderKind Kind => FolderType.KindOf(Folder.Type);
}

/// <summary>Contacts, calendars, groups and sharing.</summary>
public sealed partial class MailStore
{
    private void CreateCollaborationSchema()
    {
        _db.Script("""
            CREATE TABLE IF NOT EXISTS items(id INTEGER PRIMARY KEY AUTOINCREMENT,
              user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
              data BLOB NOT NULL, version INTEGER NOT NULL DEFAULT 1, client_ref TEXT);
            CREATE INDEX IF NOT EXISTS items_folder ON items(user_id, folder_id);
            CREATE TABLE IF NOT EXISTS groups(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
              address TEXT UNIQUE, policy INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS group_members(group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
              address TEXT NOT NULL, PRIMARY KEY(group_id, address));
            CREATE TABLE IF NOT EXISTS shares(id INTEGER PRIMARY KEY AUTOINCREMENT,
              owner_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              user_id INTEGER REFERENCES users(id) ON DELETE CASCADE,
              group_id INTEGER REFERENCES groups(id) ON DELETE CASCADE,
              mail INTEGER NOT NULL, calendar INTEGER NOT NULL, contacts INTEGER NOT NULL, send_as INTEGER NOT NULL);
            """);
        Column("shares", "on_behalf", "INTEGER NOT NULL DEFAULT 0");
        Column("shares", "invitations", "INTEGER NOT NULL DEFAULT 0");
        Column("shares", "tasks", "INTEGER NOT NULL DEFAULT 0");
        Column("shares", "notes", "INTEGER NOT NULL DEFAULT 0");
    }

    private void EnsureStandardFolders(long userId)
    {
        foreach (var (name, type) in new[] { ("Calendar", FolderType.Calendar), ("Contacts", FolderType.Contacts),
                     ("Tasks", FolderType.Tasks), ("Notes", FolderType.Notes) })
        {
            if (_db.Query("SELECT 1 FROM folders WHERE user_id=? AND type=?", r => 0, userId, type).Count > 0) continue;
            // A user may already have a mail folder with this name.
            var free = name;
            for (var i = 2; FolderNameTaken(userId, 0, free); i++) free = $"{name} {i}";
            _db.Execute("INSERT INTO folders(user_id, parent_id, name, type) VALUES(?,0,?,?)", userId, free, type);
        }
    }

    /// <summary>The mailbox holding a folder, or null.</summary>
    public long? FolderOwner(long folderId) =>
        _db.Query("SELECT user_id FROM folders WHERE id=?", r => (long?)r.Long(0), folderId).FirstOrDefault();

    /// <summary>The folder holding a message, or null.</summary>
    public long? MessageFolder(long messageId) =>
        _db.Query("SELECT folder_id FROM messages WHERE id=?", r => (long?)r.Long(0), messageId).FirstOrDefault();

    // ---- contacts and events ----

    private const string ItemCols = "id, user_id, folder_id, data, version";
    private static PimItem MapItem(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1), r.Long(2), r.Blob(3), r.Int(4));

    /// <summary>All items in a folder.</summary>
    public List<PimItem> Items(long userId, long folderId) =>
        _db.Query($"SELECT {ItemCols} FROM items WHERE user_id=? AND folder_id=? ORDER BY id", MapItem, userId, folderId);

    /// <summary>Ids and versions only, for detecting changes without loading content.</summary>
    public List<(long Id, int Version)> ItemVersions(long userId, long folderId) => _db.Query(
        "SELECT id, version FROM items WHERE user_id=? AND folder_id=? ORDER BY id", r => (r.Long(0), r.Int(1)), userId, folderId);

    /// <summary>One item of a mailbox.</summary>
    public PimItem? GetItem(long userId, long id) =>
        _db.Query($"SELECT {ItemCols} FROM items WHERE user_id=? AND id=?", MapItem, userId, id).FirstOrDefault();

    /// <summary>
    /// Adds an item. <paramref name="clientRef"/> identifies the request that created it, so that a phone
    /// repeating that request gets the existing item back instead of a duplicate.
    /// </summary>
    public long AddItem(long userId, long folderId, byte[] data, string? clientRef = null)
    {
        var id = _db.Transaction(() =>
        {
            if (clientRef is not null && _db.Query("SELECT id FROM items WHERE folder_id=? AND client_ref=?",
                    r => (long?)r.Long(0), folderId, clientRef).FirstOrDefault() is { } existing)
                return existing;
            return _db.Insert("INSERT INTO items(user_id, folder_id, data, client_ref) VALUES(?,?,?,?)", userId, folderId, data, clientRef);
        });
        Notify(userId);
        return id;
    }

    /// <summary>Replaces an item's content and returns its new version (0 if it does not exist).</summary>
    public int UpdateItem(long userId, long id, byte[] data)
    {
        if (IsHeld(userId)) KeepItem(userId, id); // what it said before is kept
        var version = _db.Query("UPDATE items SET data=?, version=version+1 WHERE user_id=? AND id=? RETURNING version",
            r => r.Int(0), data, userId, id).FirstOrDefault();
        if (version > 0) Notify(userId);
        return version;
    }

    /// <summary>Deletes an item.</summary>
    public void DeleteItem(long userId, long id)
    {
        var gone = _db.Transaction(() =>
        {
            KeepItem(userId, id);
            return _db.Execute("DELETE FROM items WHERE user_id=? AND id=?", userId, id) > 0;
        });
        if (gone) Notify(userId);
    }

    /// <summary>Moves an item, possibly into a shared folder of another mailbox.</summary>
    public bool MoveItem(long userId, long id, long folderId)
    {
        if (FolderOwner(folderId) is { } target && target != userId && IsHeld(userId)) KeepItem(userId, id);
        if (FolderOwner(folderId) is not { } owner ||
            _db.Execute("UPDATE items SET folder_id=?, user_id=? WHERE user_id=? AND id=?", folderId, owner, userId, id) == 0)
            return false;
        Notify(userId);
        if (owner != userId) Notify(owner);
        return true;
    }

    // ---- groups and distribution lists ----

    private const string GroupCols = "id, name, address, policy";
    private static Group MapGroup(SqliteDb.SqliteRow r) =>
        new(r.Long(0), r.Text(1), r.Text(2) is { Length: > 0 } a ? a : null, (PostPolicy)r.Int(3));

    /// <summary>All groups.</summary>
    public List<Group> Groups() => _db.Query($"SELECT {GroupCols} FROM groups ORDER BY name", MapGroup);
    /// <summary>A group by id.</summary>
    public Group? GetGroup(long id) => _db.Query($"SELECT {GroupCols} FROM groups WHERE id=?", MapGroup, id).FirstOrDefault();
    /// <summary>The distribution list with this address.</summary>
    public Group? FindGroup(string address) =>
        _db.Query($"SELECT {GroupCols} FROM groups WHERE address=?", MapGroup, Norm(address)).FirstOrDefault();

    /// <summary>True if the address belongs to a mailbox, alias or distribution list.</summary>
    public bool AddressInUse(string address) => FindRecipient(address) is not null || FindGroup(address) is not null;

    /// <summary>Creates (id 0) or updates a group together with its member list.</summary>
    public long SaveGroup(long id, string name, string? address, PostPolicy policy, IEnumerable<string> members)
    {
        if (!string.IsNullOrWhiteSpace(address)) Allowed(address);
        name = name.Trim();
        address = string.IsNullOrWhiteSpace(address) ? null : Norm(address);
        var list = members.Select(Norm).Where(m => m.Length > 0).Distinct().ToList();
        if (name.Length == 0) throw new ArgumentException("A group needs a name.");
        foreach (var m in list.Append(address).OfType<string>())
            if (!MimeKit.MailboxAddress.TryParse(m, out var parsed) || parsed.Address != m || !m.Contains('@'))
                throw new ArgumentException($"Not a valid email address: {m}");

        var affected = id == 0 ? [] : GroupUsers(id);
        id = _db.Transaction(() =>
        {
            if (Groups().Any(g => g.Id != id && g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A group with that name already exists.");
            if (address is not null && (FindRecipient(address) is not null || FindGroup(address) is { } other && other.Id != id))
                throw new ArgumentException("Address already in use.");
            if (id == 0)
                id = _db.Insert("INSERT INTO groups(name, address, policy) VALUES(?,?,?)", name, address, (int)policy);
            else if (_db.Execute("UPDATE groups SET name=?, address=?, policy=? WHERE id=?", name, address, (int)policy, id) == 0)
                throw new ArgumentException("No such group.");
            _db.Execute("DELETE FROM group_members WHERE group_id=?", id);
            foreach (var member in list) _db.Execute("INSERT INTO group_members(group_id, address) VALUES(?,?)", id, member);
            return id;
        });
        // Membership controls access to shared folders: tell anyone who gained or lost it.
        foreach (var user in affected.Union(GroupUsers(id))) Notify(user);
        return id;
    }

    /// <summary>Deletes a group and any access granted to it.</summary>
    public void DeleteGroup(long id)
    {
        var affected = GroupUsers(id);
        _db.Execute("DELETE FROM groups WHERE id=?", id);
        foreach (var user in affected) Notify(user);
    }

    /// <summary>The addresses directly in a group.</summary>
    public List<string> Members(long groupId) =>
        _db.Query("SELECT address FROM group_members WHERE group_id=? ORDER BY address", r => r.Text(0), groupId);

    /// <summary>All final addresses of a group, following nested lists. Safe against loops.</summary>
    public (List<User> Local, List<string> External) Expand(long groupId)
    {
        var users = new Dictionary<long, User>();
        var external = new HashSet<string>();
        var visited = new HashSet<long>();
        void Walk(long id)
        {
            if (!visited.Add(id)) return;
            foreach (var address in Members(id))
            {
                if (FindRecipient(address) is { } user) users[user.Id] = user;
                else if (FindGroup(address) is { } nested) Walk(nested.Id);
                else external.Add(address);
            }
        }
        Walk(groupId);
        return (users.Values.ToList(), external.ToList());
    }

    private List<long> GroupUsers(long groupId) => Expand(groupId).Local.Select(u => u.Id).ToList();

    // ---- sharing ----

    private const string ShareCols = "id, owner_id, user_id, group_id, mail, calendar, contacts, send_as, on_behalf, invitations, tasks, notes";
    private static Share MapShare(SqliteDb.SqliteRow r) => new(r.Long(0), r.Long(1),
        r.Long(2) is > 0 and var u ? u : null, r.Long(3) is > 0 and var g ? g : null,
        (Access)r.Int(4), (Access)r.Int(5), (Access)r.Int(6), r.Int(7) != 0, r.Int(8) != 0, r.Int(9) != 0, (Access)r.Int(10), (Access)r.Int(11));

    /// <summary>Who a mailbox is shared with.</summary>
    public List<Share> Shares(long ownerId) => _db.Query($"SELECT {ShareCols} FROM shares WHERE owner_id=? ORDER BY id", MapShare, ownerId);

    /// <summary>Grants access, replacing any earlier grant from this owner to the same user or group.</summary>
    public void SaveShare(long ownerId, long? userId, long? groupId, Access mail, Access calendar, Access contacts, bool sendAs,
        bool onBehalf = false, bool invitations = false,
        Access tasks = Access.None, Access notes = Access.None)
    {
        if (userId is null == groupId is null) throw new ArgumentException("Choose one person or one group.");
        if (userId == ownerId) throw new ArgumentException("A mailbox cannot be shared with itself.");
        if (GetUser(ownerId) is null || userId is { } u && GetUser(u) is null || groupId is { } g && GetGroup(g) is null)
            throw new ArgumentException("No such mailbox or group.");
        var before = SharedWith(ownerId);
        _db.Transaction(() =>
        {
            _db.Execute("DELETE FROM shares WHERE owner_id=? AND (user_id=? OR group_id=?)", ownerId, userId, groupId);
            if (mail != Access.None || calendar != Access.None || contacts != Access.None || sendAs || onBehalf || invitations ||
                tasks != Access.None || notes != Access.None)
                _db.Execute("INSERT INTO shares(owner_id, user_id, group_id, mail, calendar, contacts, send_as, on_behalf, invitations, tasks, notes) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                    ownerId, userId, groupId, (int)mail, (int)calendar, (int)contacts, sendAs, onBehalf, invitations, (int)tasks, (int)notes);
        });
        foreach (var member in before.Union(SharedWith(ownerId))) Notify(member);
    }

    /// <summary>Withdraws one grant.</summary>
    public void DeleteShare(long ownerId, long shareId)
    {
        var before = SharedWith(ownerId);
        _db.Execute("DELETE FROM shares WHERE owner_id=? AND id=?", ownerId, shareId);
        foreach (var member in before) Notify(member);
    }

    /// <summary>Users who have any access to this owner's data, directly or through a group.</summary>
    public List<long> SharedWith(long ownerId) => Shares(ownerId)
        .SelectMany(s => s.UserId is { } u ? [u] : GroupUsers(s.GroupId!.Value))
        .Where(u => u != ownerId).Distinct().ToList();

    /// <summary>The best access each owner has granted to this user.</summary>
    public Dictionary<long, Share> AccessTo(long userId)
    {
        var groups = new Dictionary<long, bool>();
        bool Member(long groupId) => groups.TryGetValue(groupId, out var m) ? m : groups[groupId] = GroupUsers(groupId).Contains(userId);

        return _db.Query($"SELECT {ShareCols} FROM shares WHERE owner_id<>?", MapShare, userId)
            .Where(s => s.UserId == userId || s.GroupId is { } g && Member(g))
            .GroupBy(s => s.OwnerId)
            .ToDictionary(g => g.Key, g => g.Aggregate((a, b) => a with
            {
                Mail = (Access)Math.Max((int)a.Mail, (int)b.Mail),
                Calendar = (Access)Math.Max((int)a.Calendar, (int)b.Calendar),
                Contacts = (Access)Math.Max((int)a.Contacts, (int)b.Contacts),
                SendAs = a.SendAs || b.SendAs,
                OnBehalf = a.OnBehalf || b.OnBehalf,
                Invitations = a.Invitations || b.Invitations,
                Tasks = (Access)Math.Max((int)a.Tasks, (int)b.Tasks),
                Notes = (Access)Math.Max((int)a.Notes, (int)b.Notes)
            }));
    }

    /// <summary>
    /// True if the user may put this address in From: their own, or a mailbox shared with them to send as or on
    /// behalf of. In the second case the message must also name them as its Sender.
    /// </summary>
    public bool CanSendAs(long userId, string address) =>
        FindRecipient(address) is { } owner && MaySendFor(userId, owner.Id);

    /// <summary>True if the user may send from this mailbox, in either way.</summary>
    public bool MaySendFor(long userId, long ownerId) =>
        userId == ownerId || AccessTo(userId).GetValueOrDefault(ownerId) is { } share && (share.SendAs || share.OnBehalf);

    /// <summary>True if the user may send from this mailbox only with their own name shown as well.</summary>
    public bool OnlyOnBehalf(long userId, long ownerId) =>
        userId != ownerId && AccessTo(userId).GetValueOrDefault(ownerId) is { SendAs: false, OnBehalf: true };

    /// <summary>Who is to be told of invitations sent to this mailbox.</summary>
    public List<long> InvitationDelegates(long ownerId) => Shares(ownerId).Where(s => s.Invitations)
        .SelectMany(s => s.UserId is { } u ? [u] : GroupUsers(s.GroupId!.Value))
        .Where(u => u != ownerId).Distinct().ToList();

    /// <summary>The user's own folders followed by folders shared with them. Every access check goes through here.</summary>
    public List<FolderView> VisibleFolders(long userId)
    {
        var views = Folders(userId).Select(f => new FolderView(f, f.Name, f.ParentId, f.Type, true)).ToList();
        foreach (var (ownerId, share) in AccessTo(userId).OrderBy(a => a.Key))
        {
            if (GetUser(ownerId) is not { } owner) continue;
            var folders = Folders(ownerId).Where(f => share.For(FolderType.KindOf(f.Type)) != Access.None &&
                                                      f.Type is not (FolderType.Drafts or FolderType.Outbox)).ToList();
            var shared = folders.Select(f => f.Id).ToHashSet();
            views.AddRange(folders.Select(f =>
            {
                var kind = FolderType.KindOf(f.Type);
                // A device may have only one Inbox, Calendar and so on, so shared folders use the user-created types.
                var type = kind switch
                {
                    FolderKind.Calendar => FolderType.UserCalendar,
                    FolderKind.Contacts => FolderType.UserContacts,
                    FolderKind.Tasks => FolderType.UserTasks,
                    FolderKind.Notes => FolderType.UserNotes,
                    _ => FolderType.UserMail
                };
                var parent = shared.Contains(f.ParentId) ? f.ParentId : 0;
                return new FolderView(f, parent == 0 ? $"{f.Name} ({owner.DisplayName})" : f.Name, parent, type,
                    share.For(kind) == Access.Write);
            }));
        }
        return views;
    }

    /// <summary>A folder, only if the user may see it.</summary>
    public FolderView? FindFolder(long userId, long folderId) => VisibleFolders(userId).FirstOrDefault(f => f.Id == folderId);
}
