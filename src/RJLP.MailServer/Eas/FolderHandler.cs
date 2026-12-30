using System.Text.Json;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>FolderSync, FolderCreate, FolderDelete and FolderUpdate.</summary>
public sealed class FolderHandler(MailStore store)
{
    /// <summary>Sync-state key under which a device's folder list is remembered.</summary>
    public const string Collection = "folders";

    /// <summary>Changes whenever anything a device shows about the folder changes.</summary>
    public static string Signature(FolderView f) => $"{f.ParentId}|{f.Type}|{f.Name}";

    /// <summary>The hierarchy as this user sees it, including folders shared with them.</summary>
    public Dictionary<long, string> Snapshot(long userId, bool legacy) => Visible(userId, legacy).ToDictionary(f => f.Id, Signature);

    /// <summary>Protocol 12.1 has no notes, so those folders are not shown to it.</summary>
    private List<FolderView> Visible(long userId, bool legacy) =>
        store.VisibleFolders(userId).Where(f => !legacy || f.Kind != FolderKind.Notes).ToList();

    private Dictionary<long, string>? Load(EasContext c, long key) =>
        store.LoadState(c.User.Id, c.Device.DeviceId, Collection, key) is { } json
            ? JsonSerializer.Deserialize<Dictionary<long, string>>(json) : null;

    private void Save(EasContext c, long key, Dictionary<long, string> state) =>
        store.SaveState(c.User.Id, c.Device.DeviceId, Collection, key, JsonSerializer.Serialize(state));

    /// <summary>FolderSync: sends folder changes since the device's sync key.</summary>
    public WbxmlNode Sync(EasContext c)
    {
        const string root = "FolderHierarchy:FolderSync";
        var keyText = c.Require(root).Str("FolderHierarchy:SyncKey") ?? "";
        if (!long.TryParse(keyText, out var key)) return Status(root, 10);

        Dictionary<long, string> known = [];
        if (key == 0) store.ResetStates(c.User.Id, c.Device.DeviceId, Collection);
        else if (Load(c, key) is { } state) known = state;
        else return Status(root, 9);

        var folders = Visible(c.User.Id, c.IsLegacy);
        var changes = new List<WbxmlNode>();
        foreach (var f in folders)
        {
            var existed = known.TryGetValue(f.Id, out var old);
            if (existed && old == Signature(f)) continue;
            changes.Add(new WbxmlNode(existed ? "FolderHierarchy:Update" : "FolderHierarchy:Add",
                new WbxmlNode("FolderHierarchy:ServerId", f.Id),
                new WbxmlNode("FolderHierarchy:ParentId", f.ParentId),
                new WbxmlNode("FolderHierarchy:DisplayName", f.Name),
                new WbxmlNode("FolderHierarchy:Type", f.Type)));
        }
        foreach (var id in known.Keys.Except(folders.Select(f => f.Id)))
            changes.Add(new WbxmlNode("FolderHierarchy:Delete", new WbxmlNode("FolderHierarchy:ServerId", id)));

        var newKey = key == 0 || changes.Count > 0 ? key + 1 : key;
        if (newKey != key) Save(c, newKey, folders.ToDictionary(f => f.Id, Signature));

        return new WbxmlNode(root,
            new WbxmlNode("FolderHierarchy:Status", 1),
            new WbxmlNode("FolderHierarchy:SyncKey", newKey),
            new WbxmlNode("FolderHierarchy:Changes", new WbxmlNode("FolderHierarchy:Count", changes.Count), changes));
    }

    private static WbxmlNode Status(string root, int status) =>
        new(root, new WbxmlNode("FolderHierarchy:Status", status));

    /// <summary>Runs a hierarchy change requested by the client and advances its folder sync key.</summary>
    private WbxmlNode Change(EasContext c, string root, Func<WbxmlNode, Dictionary<long, string>, (int Status, long? NewId)> apply)
    {
        var request = c.Require(root);
        if (!long.TryParse(request.Str("FolderHierarchy:SyncKey"), out var key) || Load(c, key) is not { } state)
            return Status(root, 9);
        var (status, newId) = apply(request, state);
        if (status != 1) return Status(root, status);
        Save(c, key + 1, state);
        var response = new WbxmlNode(root,
            new WbxmlNode("FolderHierarchy:Status", 1),
            new WbxmlNode("FolderHierarchy:SyncKey", key + 1));
        if (newId is { } id) response.Add(new WbxmlNode("FolderHierarchy:ServerId", id));
        return response;
    }

    private static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && !name.Any(char.IsControl);

    private bool ValidParent(long userId, long parentId) => parentId == 0 || store.GetFolder(userId, parentId) is not null;

    /// <summary>FolderCreate.</summary>
    public WbxmlNode Create(EasContext c) => Change(c, "FolderHierarchy:FolderCreate", (request, state) =>
    {
        var name = request.Str("FolderHierarchy:DisplayName");
        if (!long.TryParse(request.Str("FolderHierarchy:ParentId"), out var parent) || !ValidName(name)) return (10, null);
        if (!ValidParent(c.User.Id, parent)) return (5, null);
        if (store.FolderNameTaken(c.User.Id, parent, name!)) return (2, null);
        // Types 12, 13 and 14 are user-created mail, calendar and contact folders.
        var type = request.Int("FolderHierarchy:Type") is var t && FolderType.IsUserCreated(t) ? t : FolderType.UserMail;
        var id = store.CreateFolder(c.User.Id, parent, name!, type);
        state[id] = Signature(store.FindFolder(c.User.Id, id)!);
        return (1, id);
    });

    /// <summary>FolderDelete.</summary>
    public WbxmlNode Delete(EasContext c) => Change(c, "FolderHierarchy:FolderDelete", (request, state) =>
    {
        if (!long.TryParse(request.Str("FolderHierarchy:ServerId"), out var id) || store.GetFolder(c.User.Id, id) is not { } folder)
            return (4, null);
        if (!FolderType.IsUserCreated(folder.Type)) return (3, null);
        store.DeleteFolder(c.User.Id, id);
        var remaining = store.VisibleFolders(c.User.Id).Select(f => f.Id).ToHashSet();
        foreach (var gone in state.Keys.Where(k => !remaining.Contains(k)).ToList()) state.Remove(gone);
        return (1, null);
    });

    /// <summary>FolderUpdate (rename or move).</summary>
    public WbxmlNode Update(EasContext c) => Change(c, "FolderHierarchy:FolderUpdate", (request, state) =>
    {
        var name = request.Str("FolderHierarchy:DisplayName");
        if (!long.TryParse(request.Str("FolderHierarchy:ServerId"), out var id) || store.GetFolder(c.User.Id, id) is not { } folder)
            return (4, null);
        if (!FolderType.IsUserCreated(folder.Type)) return (3, null);
        if (!long.TryParse(request.Str("FolderHierarchy:ParentId"), out var parent) || !ValidName(name)) return (10, null);
        if (!ValidParent(c.User.Id, parent) || store.IsDescendant(c.User.Id, parent, id)) return (5, null);
        if (store.FolderNameTaken(c.User.Id, parent, name!, id)) return (2, null);
        store.UpdateFolder(c.User.Id, id, parent, name!);
        state[id] = Signature(store.FindFolder(c.User.Id, id)!);
        return (1, null);
    });
}
