using RJLP.MailServer.Mail;
using System.Collections.Concurrent;
using System.Text.Json;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>
/// What a device has for one folder, plus its sticky options. Items maps an id to a stamp that changes when
/// the item does: the read/flag bits for mail, the version number for contacts and events.
/// </summary>
public sealed class CollectionState
{
    /// <summary>Item id to change stamp, for everything the device holds.</summary>
    public Dictionary<long, int> Items { get; set; } = [];
    /// <summary>ActiveSync date filter (0 = everything).</summary>
    public int FilterType { get; set; }
    /// <summary>Body preferences from the last Options the device sent.</summary>
    public BodyOptions Body { get; set; } = new();
    /// <summary>Elements the device declared at its first sync; see <see cref="PimData.Merge"/>.</summary>
    public List<string>? Supported { get; set; }

    /// <summary>The stamp of an email: its read and flag bits.</summary>
    public static int Bits(MessageInfo m) => (m.Read ? 1 : 0) | (m.Flagged ? 2 : 0);
}

/// <summary>Differences between a folder and a device's copy of it.</summary>
public sealed record Changes(List<long> Deleted, List<long> SoftDeleted, List<(long Id, int Stamp)> Changed, List<(long Id, int Stamp)> Added)
{
    /// <summary>Total number of differences.</summary>
    public int Count => Deleted.Count + SoftDeleted.Count + Changed.Count + Added.Count;
}

/// <summary>Sync and GetItemEstimate for mail, contact and calendar folders.</summary>
public sealed class SyncHandler(MailStore store, ChangeNotifier notifier, Calendaring.Meetings meetings, Mail.Delivery delivery)
{
    private const int DefaultWindow = 100, MaxWindow = 512, MaxWaitSeconds = 3540;
    private readonly ConcurrentDictionary<(long, string), Lock> _locks = new();

    private static DateTime? Cutoff(int filterType)
    {
        int? days = filterType switch { 1 => 1, 2 => 3, 3 => 7, 4 => 14, 5 => 30, 6 => 90, 7 => 180, _ => null };
        return days is null ? null : DateTime.UtcNow.AddDays(-days.Value);
    }

    /// <summary>Compares a folder with what the device last received.</summary>
    public Changes Diff(FolderView folder, CollectionState state)
    {
        var mail = folder.Kind == FolderKind.Mail;
        // The date filter applies to mail only; all contacts and events are kept on the device.
        var current = mail
            ? store.Messages(folder.OwnerId, folder.Id, Cutoff(state.FilterType)).Select(m => (m.Id, Stamp: CollectionState.Bits(m))).ToList()
            : store.ItemVersions(folder.OwnerId, folder.Id).Select(i => (i.Id, Stamp: i.Version)).ToList();
        var ids = current.Select(m => m.Id).ToHashSet();
        var deleted = new List<long>();
        var soft = new List<long>();
        foreach (var id in state.Items.Keys.Where(id => !ids.Contains(id)))
            (mail && store.GetMessage(folder.OwnerId, id)?.FolderId == folder.Id ? soft : deleted).Add(id); // aged out of the filter
        return new Changes(deleted, soft,
            current.Where(m => state.Items.TryGetValue(m.Id, out var stamp) && stamp != m.Stamp).ToList(),
            current.Where(m => !state.Items.ContainsKey(m.Id)).ToList());
    }

    /// <summary>The most recently saved state of a folder for a device.</summary>
    public CollectionState? LatestState(long userId, string deviceId, long folderId) =>
        store.LatestState(userId, deviceId, folderId.ToString()) is { } latest
            ? JsonSerializer.Deserialize<CollectionState>(latest.State) : null;

    /// <summary>The Sync command. Returns null when a hanging request times out with nothing to report.</summary>
    public async Task<WbxmlNode?> SyncAsync(EasContext c)
    {
        // Partial and empty requests rely on server-side caching; status 13 asks for the full request instead.
        if (c.Request is null) return TopStatus(13);
        var request = c.Require("AirSync:Sync");
        var collections = request.Child("AirSync:Collections")?.All("AirSync:Collection").ToList() ?? [];
        if (request.Has("AirSync:Partial") || collections.Count == 0) return TopStatus(13);

        var wait = request.Has("AirSync:Wait") ? request.Int("AirSync:Wait") * 60 : request.Int("AirSync:HeartbeatInterval");
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(wait, 0, MaxWaitSeconds));
        var globalWindow = request.Int("AirSync:WindowSize", MaxWindow);
        var deviceLock = _locks.GetOrAdd((c.User.Id, c.Device.DeviceId), _ => new Lock());

        while (true)
        {
            var signal = notifier.NextChange(c.User.Id);
            List<WbxmlNode> results = [];
            var interesting = false;
            lock (deviceLock)
            {
                var remaining = Math.Clamp(globalWindow, 1, MaxWindow);
                foreach (var collection in collections)
                {
                    var (node, hasContent, sent) = SyncCollection(c, collection, remaining);
                    remaining = Math.Max(0, remaining - sent);
                    results.Add(node);
                    interesting |= hasContent;
                }
            }
            if (interesting || DateTime.UtcNow >= deadline)
            {
                // A hanging Sync with nothing to report is answered with an empty body.
                if (!interesting && wait > 0) return null;
                return new WbxmlNode("AirSync:Sync", new WbxmlNode("AirSync:Collections", results));
            }
            await ChangeNotifier.WaitAsync(signal, deadline, c.Aborted);
        }
    }

    private static WbxmlNode TopStatus(int status) => new("AirSync:Sync", new WbxmlNode("AirSync:Status", status));

    private (WbxmlNode Node, bool HasContent, int Sent) SyncCollection(EasContext c, WbxmlNode request, int globalRemaining)
    {
        var collectionId = request.Str("AirSync:CollectionId") ?? "";
        var keyText = request.Str("AirSync:SyncKey") ?? "";

        var folder = long.TryParse(collectionId, out var folderId) ? store.FindFolder(c.User.Id, folderId) : null;
        var className = folder?.Kind switch
        {
            FolderKind.Calendar => "Calendar", FolderKind.Contacts => "Contacts",
            FolderKind.Tasks => "Tasks", FolderKind.Notes => "Notes", _ => "Email"
        };

        WbxmlNode Reply(string key, int status)
        {
            var node = new WbxmlNode("AirSync:Collection");
            if (c.IsLegacy) node.Add(new WbxmlNode("AirSync:Class", className));
            return node.Add(new WbxmlNode("AirSync:SyncKey", key), new WbxmlNode("AirSync:CollectionId", collectionId),
                new WbxmlNode("AirSync:Status", status));
        }

        if (folder is null) return (Reply(keyText, 8), true, 0); // unknown, or no longer shared
        if (!long.TryParse(keyText, out var key) || key < 0) return (Reply(keyText, 3), true, 0);

        CollectionState state;
        if (key == 0)
        {
            store.ResetStates(c.User.Id, c.Device.DeviceId, collectionId);
            state = new CollectionState();
        }
        else if (store.LoadState(c.User.Id, c.Device.DeviceId, collectionId, key) is { } json)
            state = JsonSerializer.Deserialize<CollectionState>(json)!;
        else return (Reply(keyText, 3), true, 0);

        // Only the first sync declares which elements the device supports.
        if (key == 0) state.Supported = request.Child("AirSync:Supported")?.Children.Select(n => n.Name).ToList();

        var optionsChanged = false;
        // Some devices add a second Options block for SMS, which this server does not offer.
        if (request.All("AirSync:Options").FirstOrDefault(o => o.Str("AirSync:Class") != "SMS") is { } options)
        {
            var filter = options.Int("AirSync:FilterType");
            var body = BodyOptions.Parse(options);
            optionsChanged = filter != state.FilterType || JsonSerializer.Serialize(body) != JsonSerializer.Serialize(state.Body);
            state.FilterType = filter;
            state.Body = body;
        }

        if (key == 0)
        {
            Save(c, collectionId, 1, state);
            return (Reply("1", 1), true, 0);
        }

        var responses = new List<WbxmlNode>();
        var clientCommands = request.Child("AirSync:Commands")?.Children ?? [];
        var deletesAsMoves = request.Str("AirSync:DeletesAsMoves") != "0";
        foreach (var command in clientCommands)
        {
            if (folder.Kind == FolderKind.Mail) ApplyMailCommand(c, folder, command, deletesAsMoves, state, responses);
            else ApplyItemCommand(c, folder, key, command, state, responses);
        }

        var commands = new List<WbxmlNode>();
        var more = false;
        if (request.Str("AirSync:GetChanges") != "0")
        {
            var changes = Diff(folder, state);
            var window = Math.Min(Math.Clamp(request.Int("AirSync:WindowSize", DefaultWindow), 1, MaxWindow), globalRemaining);
            more = changes.Count > window;
            var room = window;
            foreach (var (ids, name) in new[] { (changes.Deleted, "AirSync:Delete"), (changes.SoftDeleted, "AirSync:SoftDelete") })
                foreach (var id in ids.Take(room).ToList())
                {
                    commands.Add(new WbxmlNode(name, new WbxmlNode("AirSync:ServerId", ItemId.Format(folderId, id))));
                    state.Items.Remove(id);
                    room--;
                }
            foreach (var (id, stamp) in changes.Changed.Take(room).ToList())
            {
                if (ApplicationData(c, folder, id, state, changeOnly: true) is not { } data) continue;
                commands.Add(new WbxmlNode("AirSync:Change", new WbxmlNode("AirSync:ServerId", ItemId.Format(folderId, id)), data));
                state.Items[id] = stamp;
                room--;
            }
            foreach (var (id, stamp) in changes.Added.Take(room).ToList())
            {
                if (ApplicationData(c, folder, id, state, changeOnly: false) is not { } data) continue;
                commands.Add(new WbxmlNode("AirSync:Add", new WbxmlNode("AirSync:ServerId", ItemId.Format(folderId, id)), data));
                state.Items[id] = stamp;
                room--;
            }
        }

        var advanced = commands.Count > 0 || clientCommands.Count > 0;
        var newKey = advanced ? key + 1 : key;
        if (advanced || optionsChanged) Save(c, collectionId, newKey, state);

        var reply = Reply(newKey.ToString(), 1);
        if (more) reply.Add(new WbxmlNode("AirSync:MoreAvailable"));
        if (responses.Count > 0) reply.Add(new WbxmlNode("AirSync:Responses", responses));
        if (commands.Count > 0) reply.Add(new WbxmlNode("AirSync:Commands", commands));
        return (reply, advanced || more, commands.Count);
    }

    private void Save(EasContext c, string collectionId, long key, CollectionState state) =>
        store.SaveState(c.User.Id, c.Device.DeviceId, collectionId, key, JsonSerializer.Serialize(state));

    /// <summary>The content of an item. A changed email only needs its flags, which is all that can change.</summary>
    private WbxmlNode? ApplicationData(EasContext c, FolderView folder, long id, CollectionState state, bool changeOnly)
    {
        const string element = "AirSync:ApplicationData";
        if (folder.Kind != FolderKind.Mail)
        {
            if (store.GetItem(folder.OwnerId, id) is not { } item) return null;
            var data = PimData.ApplicationData(element, item.Data, state.Body);
            return c.IsV16 && folder.Kind == FolderKind.Calendar ? Calendar16.ToDevice(data) : data;
        }
        if (store.GetMessage(folder.OwnerId, id) is not { } message) return null;
        if (changeOnly)
            return new WbxmlNode(element, new WbxmlNode("Email:Read", message.Read), EmailData.FlagNode(message.Flagged));
        return store.GetRaw(folder.OwnerId, id) is { } raw
            ? EmailData.ApplicationData(element, message, raw, state.Body, c.IsLegacy) : null;
    }

    private static WbxmlNode Result(WbxmlNode command, string serverId, int status) => new(command.Name,
        new WbxmlNode("AirSync:ServerId", serverId), new WbxmlNode("AirSync:Status", status));

    private void ApplyMailCommand(EasContext c, FolderView folder, WbxmlNode command, bool deletesAsMoves,
        CollectionState state, List<WbxmlNode> responses)
    {
        var serverId = command.Str("AirSync:ServerId") ?? "";
        var drafts = c.IsV16 && folder.Type == FolderType.Drafts && folder.OwnerId == c.User.Id;
        if (drafts && command.Name is "AirSync:Add" or "AirSync:Change")
        {
            SaveDraft(c, folder, command, state, responses);
            return;
        }
        if (command.Name == "AirSync:Add")
        {
            // Before version 16, email cannot be created through Sync.
            responses.Add(new WbxmlNode("AirSync:Add",
                new WbxmlNode("AirSync:ClientId", command.Str("AirSync:ClientId") ?? ""),
                new WbxmlNode("AirSync:Status", 6)));
            return;
        }

        var found = ItemId.TryParse(serverId, out var itemFolder, out var id) && itemFolder == folder.Id;
        var message = found ? store.GetMessage(folder.OwnerId, id) : null;
        if (message?.FolderId != folder.Id) message = null;

        if (!folder.CanWrite && command.Name != "AirSync:Fetch")
        {
            // Read-only share: refuse, and forget what the device has so the server's copy is sent again.
            responses.Add(Result(command, serverId, 7));
            if (command.Name == "AirSync:Delete") state.Items.Remove(id);
            else if (state.Items.ContainsKey(id)) state.Items[id] = -1;
            return;
        }

        switch (command.Name)
        {
            case "AirSync:Delete":
                // Deleting something already gone is success, so that retried requests are harmless.
                if (message is not null)
                {
                    var trash = store.FolderOfType(folder.OwnerId, FolderType.Deleted);
                    if (deletesAsMoves && folder.Id != trash.Id) store.MoveMessage(folder.OwnerId, id, trash.Id);
                    else store.DeleteMessage(folder.OwnerId, id);
                }
                if (found) state.Items.Remove(id);
                break;

            case "AirSync:Change":
                if (message is null)
                {
                    responses.Add(Result(command, serverId, 8));
                    break;
                }
                var data = command.Child("AirSync:ApplicationData");
                var bits = state.Items.GetValueOrDefault(id, CollectionState.Bits(message));
                if (data?.Str("Email:Read") is { } read)
                {
                    store.SetRead(folder.OwnerId, id, read == "1");
                    bits = read == "1" ? bits | 1 : bits & ~1;
                }
                if (data?.Child("Email:Flag") is { } flag)
                {
                    var flagged = flag.Int("Email:Status") == 2;
                    store.SetFlagged(folder.OwnerId, id, flagged);
                    bits = flagged ? bits | 2 : bits & ~2;
                }
                if (state.Items.ContainsKey(id)) state.Items[id] = bits;
                break;

            case "AirSync:Fetch":
                var raw = message is null ? null : store.GetRaw(folder.OwnerId, id);
                if (raw is null) responses.Add(Result(command, serverId, 8));
                else responses.Add(Result(command, serverId, 1).Add(
                    EmailData.ApplicationData("AirSync:ApplicationData", message!, raw, state.Body, c.IsLegacy)));
                break;
        }
    }

    /// <summary>Saves a draft written on a version 16 device, and sends it if asked.</summary>
    private void SaveDraft(EasContext c, FolderView folder, WbxmlNode command, CollectionState state, List<WbxmlNode> responses)
    {
        var adding = command.Name == "AirSync:Add";
        var serverId = command.Str("AirSync:ServerId") ?? "";
        long id = 0;
        byte[]? existing = null;
        if (!adding)
        {
            if (!ItemId.TryParse(serverId, out var itemFolder, out id) || itemFolder != folder.Id ||
                store.GetMessage(c.User.Id, id)?.FolderId != folder.Id || (existing = store.GetRaw(c.User.Id, id)) is null)
            {
                responses.Add(Result(command, serverId, 8));
                return;
            }
        }
        var data = command.Child("AirSync:ApplicationData");
        var (raw, added) = Drafts16.Build(c.User, existing, data);
        using var message = EmailData.Parse(raw);
        if (adding) id = store.AddMessage(c.User.Id, folder.Id, raw, read: true);
        else store.ReplaceMessage(c.User.Id, id, raw, message.Subject ?? "", message.To.ToString(), message.TextBody ?? "");

        if (data?.Child("Email2:Send") is not null)
        {
            var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes).Select(a => a.Address).ToList();
            if (recipients.Count > 0)
            {
                message.Bcc.Clear();
                using var ms = new MemoryStream();
                message.WriteCrlf(ms);
                try
                {
                    delivery.Route(c.User.Email, recipients, delivery.Sign(c.User, ms.ToArray()), c.User);
                    store.MoveMessage(c.User.Id, id, store.FolderOfType(c.User.Id, FolderType.Sent).Id);
                }
                catch (MailRefusedException) { /* it stays in Drafts, to be sent later */ }
            }
        }
        state.Items[id] = store.GetMessage(c.User.Id, id) is { } saved ? CollectionState.Bits(saved) : 0;
        var response = new WbxmlNode(command.Name);
        if (adding) response.Add(new WbxmlNode("AirSync:ClientId", command.Str("AirSync:ClientId") ?? ""));
        response.Add(new WbxmlNode("AirSync:ServerId", ItemId.Format(folder.Id, id)), new WbxmlNode("AirSync:Status", 1));
        if (added.Count > 0)
            response.Add(new WbxmlNode("AirSync:ApplicationData", new WbxmlNode("AirSyncBase:Attachments",
                added.Select(a => new WbxmlNode("AirSyncBase:Attachment", new WbxmlNode("AirSyncBase:ClientId", a.ClientId),
                    new WbxmlNode("AirSyncBase:FileReference", $"{id}:{a.Index}"))))));
        responses.Add(response);
    }

    /// <summary>
    /// Version 16 devices leave inviting people to the server. If the user organizes this event and it has
    /// attendees, send them the invitation or cancellation.
    /// </summary>
    private void Invite(EasContext c, FolderView folder, List<WbxmlNode> fields, bool cancel)
    {
        if (c.IsV16 && folder.Kind == FolderKind.Calendar && folder.OwnerId == c.User.Id) meetings.Invite(c.User, fields, cancel);
    }

    /// <summary>Marks an event with attendees as organized by this user, and gives new events an identifier.</summary>
    private static void CompleteEvent(EasContext c, FolderView folder, List<WbxmlNode> fields)
    {
        if (!c.IsV16 || folder.Kind != FolderKind.Calendar) return;
        void Default(string name, object value)
        {
            if (!fields.Any(f => f.Name == name)) fields.Add(new WbxmlNode(name, value));
        }
        Default("Calendar:UID", Guid.NewGuid().ToString("N").ToUpperInvariant());
        Default("Calendar:DtStamp", DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        if (folder.OwnerId != c.User.Id || !fields.Any(f => f.Name == "Calendar:Attendees" && f.Children.Count > 0)) return;
        var organizer = fields.FirstOrDefault(f => f.Name == "Calendar:OrganizerEmail")?.Value;
        if (!string.IsNullOrEmpty(organizer) && !organizer.Equals(c.User.Email, StringComparison.OrdinalIgnoreCase)) return;
        Default("Calendar:OrganizerEmail", c.User.Email);
        Default("Calendar:OrganizerName", c.User.DisplayName);
        fields.RemoveAll(f => f.Name == "Calendar:MeetingStatus");
        fields.Add(new WbxmlNode("Calendar:MeetingStatus", 1));
    }

    /// <summary>Add, change, delete and fetch of contacts, events, tasks and notes made on the device.</summary>
    private void ApplyItemCommand(EasContext c, FolderView folder, long syncKey, WbxmlNode command,
        CollectionState state, List<WbxmlNode> responses)
    {
        var fields = command.Child("AirSync:ApplicationData")?.Children ?? [];
        var instance = command.Str("AirSyncBase:InstanceId");
        var calendar16 = c.IsV16 && folder.Kind == FolderKind.Calendar;
        var sent = fields;
        if (calendar16) fields = Calendar16.FromDevice(fields);
        if (command.Name == "AirSync:Add")
        {
            var clientId = command.Str("AirSync:ClientId") ?? "";
            var response = new WbxmlNode("AirSync:Add", new WbxmlNode("AirSync:ClientId", clientId));
            if (!folder.CanWrite)
            {
                responses.Add(response.Add(new WbxmlNode("AirSync:Status", 7)));
                return;
            }
            var created = fields.Where(PimData.HasValue).ToList();
            CompleteEvent(c, folder, created);
            Invite(c, folder, created, cancel: false);
            if (folder.Kind == FolderKind.Calendar) Calendaring.MeetingCalendar.Supersede(store, folder.OwnerId, folder.Id, created);
            var added = store.AddItem(folder.OwnerId, folder.Id, PimData.Serialize(created),
                $"{c.Device.DeviceId}:{syncKey}:{clientId}");
            state.Items[added] = store.GetItem(folder.OwnerId, added)!.Version;
            responses.Add(response.Add(new WbxmlNode("AirSync:ServerId", ItemId.Format(folder.Id, added)),
                new WbxmlNode("AirSync:Status", 1)));
            return;
        }

        var serverId = command.Str("AirSync:ServerId") ?? "";
        var found = ItemId.TryParse(serverId, out var itemFolder, out var id) && itemFolder == folder.Id;
        var item = found ? store.GetItem(folder.OwnerId, id) : null;
        if (item?.FolderId != folder.Id) item = null;

        if (!folder.CanWrite && command.Name != "AirSync:Fetch")
        {
            responses.Add(Result(command, serverId, 7));
            if (command.Name == "AirSync:Delete") state.Items.Remove(id);
            else if (state.Items.ContainsKey(id)) state.Items[id] = -1;
            return;
        }

        switch (command.Name)
        {
            case "AirSync:Delete" or "AirSync:Change" when item is not null && instance is not null && folder.Kind == FolderKind.Calendar:
                var series = PimData.Parse(item.Data);
                Calendar16.ApplyToOccurrence(series, instance, command.Name == "AirSync:Delete" ? null : sent);
                state.Items[id] = store.UpdateItem(folder.OwnerId, id, PimData.Serialize(series));
                break;
            case "AirSync:Delete":
                if (item is not null)
                {
                    Invite(c, folder, PimData.Parse(item.Data), cancel: true);
                    store.DeleteItem(folder.OwnerId, id);
                }
                if (found) state.Items.Remove(id);
                break;
            case "AirSync:Change" when item is not null:
                var stored = PimData.Parse(item.Data);
                var merged = PimData.Merge(stored, fields, state.Supported);
                if (calendar16)
                {
                    // These belong to the server in version 16 and are not repeated by the device.
                    foreach (var keep in stored.Where(s => s.Name is "Calendar:UID" or "Calendar:OrganizerEmail" or "Calendar:OrganizerName"))
                        if (!merged.Any(m => m.Name == keep.Name)) merged.Add(keep);
                    CompleteEvent(c, folder, merged);
                    Invite(c, folder, merged, cancel: false);
                }
                state.Items[id] = store.UpdateItem(folder.OwnerId, id, PimData.Serialize(merged));
                break;
            case "AirSync:Fetch" when item is not null:
                var fetched = PimData.ApplicationData("AirSync:ApplicationData", item.Data, state.Body);
                responses.Add(Result(command, serverId, 1).Add(calendar16 ? Calendar16.ToDevice(fetched) : fetched));
                break;
            default:
                responses.Add(Result(command, serverId, 8));
                break;
        }
    }

    /// <summary>GetItemEstimate: how many changes a Sync would return.</summary>
    public WbxmlNode Estimate(EasContext c)
    {
        var request = c.Require("GetItemEstimate:GetItemEstimate");
        var responses = new List<WbxmlNode>();
        foreach (var collection in request.Child("GetItemEstimate:Collections")?.All("GetItemEstimate:Collection") ?? [])
        {
            var collectionId = collection.Str("GetItemEstimate:CollectionId") ?? "";
            var status = 1;
            var estimate = 0;
            var folder = long.TryParse(collectionId, out var folderId) ? store.FindFolder(c.User.Id, folderId) : null;
            if (folder is null) status = 2;
            else if (!long.TryParse(collection.Str("AirSync:SyncKey"), out var key) ||
                     store.LoadState(c.User.Id, c.Device.DeviceId, collectionId, key) is not { } json) status = 4;
            else
            {
                var state = JsonSerializer.Deserialize<CollectionState>(json)!;
                if (collection.Child("AirSync:Options") is { } options) state.FilterType = options.Int("AirSync:FilterType");
                estimate = Diff(folder, state).Count;
            }
            responses.Add(new WbxmlNode("GetItemEstimate:Response",
                new WbxmlNode("GetItemEstimate:Status", status),
                new WbxmlNode("GetItemEstimate:Collection",
                    new WbxmlNode("GetItemEstimate:CollectionId", collectionId),
                    new WbxmlNode("GetItemEstimate:Estimate", estimate))));
        }
        return new WbxmlNode("GetItemEstimate:GetItemEstimate", responses);
    }
}
