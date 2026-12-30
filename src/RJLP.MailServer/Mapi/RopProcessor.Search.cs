using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Searching on the server (MS-OXCFOLD 2.2.1.4): Outlook makes a search folder, says what to look for and
/// where, and reads what it lists. Search folders last as long as the session.
/// </summary>
public sealed partial class RopProcessor
{
    private sealed class SearchFolder(MapiFolder folder, MapiMailbox owner)
    {
        public MapiFolder Folder => folder;
        public MapiMailbox Owner => owner;
        public byte[] Data { get; set; } = [];
        public Func<IPropertyObject, bool>? Match { get; set; }
        public ulong[] Folders { get; set; } = [];
        public bool Recursive { get; set; }
    }

    private const int MaxSearches = 50;
    private readonly List<SearchFolder> _searches = [];

    private MapiFolder NewSearch(ulong parent, string name)
    {
        if (_searches.Count >= MaxSearches) _searches.RemoveAt(0);
        var folder = new MapiFolder(MapiMailbox.MakeId(0x0600_0000_0000UL + _nextHandle), parent, name, 0, 0);
        _searches.Add(new SearchFolder(folder, mailbox));
        return folder;
    }

    private SearchFolder? Criteria(MapiFolder folder) =>
        _searches.FirstOrDefault(s => s.Folder.Id == folder.Id && ReferenceEquals(s.Owner, mailbox));

    private bool IsSearch(MapiFolder folder) => folder.DbId == 0 && Criteria(folder) is not null;

    // A folder that exists only in this session.
    private MapiFolder? Session(ulong id) =>
        _searches.FirstOrDefault(s => s.Folder.Id == id && ReferenceEquals(s.Owner, mailbox))?.Folder ??
        _objects.Where(o => ReferenceEquals(_owners[o.Key], mailbox)).Select(o => o.Value).OfType<FolderHandle>()
            .FirstOrDefault(f => f.Folder.Id == id)?.Folder;

    private bool RemoveSearch(ulong id) => _searches.RemoveAll(s => s.Folder.Id == id && ReferenceEquals(s.Owner, mailbox)) > 0;

    private uint Search(MapiFolder? folder, byte[] data, ulong[] scope, uint flags)
    {
        if (folder is null) return MapiError.NullObject;
        if (Criteria(folder) is not { } search) return MapiError.NotSupported;
        if (data.Length > 0)
        {
            if (MapiValues.ReadRestriction(new MapiReader(data)) is not { } match) return MapiError.TooComplex;
            (search.Data, search.Match) = (data, match);
        }
        if (scope.Length > 0) search.Folders = scope.Take(200).ToArray();
        if ((flags & 0x04) != 0) search.Recursive = true;
        if ((flags & 0x08) != 0) search.Recursive = false;
        MailboxChanged();
        return MapiError.Success;
    }

    /// <summary>The stored folders a search looks in, among those the signed-in person may read.</summary>
    private List<MapiFolder> Scope(MapiFolder folder)
    {
        if (Criteria(folder) is not { } search) return [];
        var all = mailbox.Folders();
        var found = new Dictionary<ulong, MapiFolder>();
        var queue = new Queue<(ulong Id, int Depth)>(search.Folders.Select(id => (id, 0)));
        var seen = new HashSet<ulong>();
        while (queue.TryDequeue(out var next))
        {
            if (!seen.Add(next.Id)) continue;
            if (all.FirstOrDefault(f => f.Id == next.Id) is { DbId: not 0 } stored && mailbox.CanRead(stored))
                found[stored.Id] = stored;
            // The top of the mailbox holds no mail itself, so naming it means everything under it.
            if ((search.Recursive || next.Id == MapiMailbox.MakeId(MapiMailbox.IpmSubtree)) && next.Depth < 32)
                foreach (var child in all.Where(f => f.ParentId == next.Id)) queue.Enqueue((child.Id, next.Depth + 1));
        }
        return [.. found.Values];
    }

    private List<IPropertyObject> Found(MapiFolder folder) => Criteria(folder)?.Match is not { } match ? [] :
        Scope(folder).SelectMany(f => Listing(f, associated: false)).Where(match).ToList();

    /// <summary>A message in a list. Its text and who it is to are read only if something asks.</summary>
    private sealed class MailRow(MapiMailbox mailbox, MessageInfo info, PropertyBag summary) : IPropertyObject, ISubObjects
    {
        private MapiMessage? _whole;

        public object? Get(int id) => id == Pid.Body ? mailbox.Store.MessageText(mailbox.User.Id, info.Id) : summary.Get(id);
        public IEnumerable<int> Ids => summary.Ids;

        public IEnumerable<IPropertyObject> Sub(int id)
        {
            _whole ??= MapiMessage.Open(mailbox, MailStore.MapiMessageKind, info.Id);
            if (_whole is null) return [];
            if (id == 0x0E13) return _whole.Attachments;
            if (id != 0x0E12) return [];
            return _whole.Recipients.Select(r => new PropertyBag
            {
                [Pid.DisplayName] = r.Name, [Pid.EmailAddress] = r.Email, [Pid.SmtpAddress] = r.Email, [Pid.RecipientType] = r.Type
            });
        }
    }
}
