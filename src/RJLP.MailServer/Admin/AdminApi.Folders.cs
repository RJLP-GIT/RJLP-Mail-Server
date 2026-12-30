using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A folder to make, or what an existing one is to be called and where it is to be.</summary>
public sealed record FolderChange(string? Name, long? ParentId);

/// <summary>Making, renaming, moving and deleting folders.</summary>
public static partial class AdminApi
{
    // Folders the server and mail programs look for by name or type stay as they are.
    private static bool IsFixed(Folder folder) =>
        !FolderType.IsUserCreated(folder.Type) || folder is { ParentId: 0, Type: FolderType.UserMail, Name: "Junk Email" };

    private static string? BadFolderName(string name) =>
        name.Length is 0 or > 200 || name.Any(char.IsControl) ? "Enter a name." :
        name.Contains('/') ? "A folder name cannot contain /." : null;

    // Someone working in a shared mailbox can only put folders among those they can see and change.
    private static bool MayHold(MailStore store, HttpContext http, long owner, long parent) =>
        Writable(store, http, owner) is not { } writable || (parent == 0
            ? store.AccessTo((long)http.Items[ViewerItem]!).GetValueOrDefault(owner)?.Mail == Access.Write
            : writable.Contains(parent));

    private static void MapFolders(RouteGroupBuilder api)
    {
        static Folder? Mail(MailStore store, long user, long id) =>
            store.GetFolder(user, id) is { } folder && FolderType.KindOf(folder.Type) == FolderKind.Mail ? folder : null;

        api.MapPost("/users/{id:long}/mail/folders", (long id, FolderChange change, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var name = change.Name?.Trim() ?? "";
            var parent = change.ParentId ?? 0;
            if (BadFolderName(name) is { } wrong) return Fail(wrong);
            if (parent != 0 && Mail(store, id, parent) is null || !MayHold(store, http, id, parent)) return Fail("No such folder.", 404);
            if (store.FolderNameTaken(id, parent, name)) return Fail("A folder with that name already exists there.");
            var made = store.CreateFolder(id, parent, name);
            Audit(http, $"created the folder {name} for {user.Email}");
            return Results.Json(new { id = made });
        });

        api.MapPost("/users/{id:long}/mail/folders/{folderId:long}",
            (long id, long folderId, FolderChange change, HttpContext http, MailStore store) =>
        {
            if (Mail(store, id, folderId) is not { } folder) return Fail("No such folder.", 404);
            if (IsFixed(folder)) return Fail("That folder cannot be renamed or moved.");
            var name = change.Name?.Trim() ?? folder.Name;
            var parent = change.ParentId ?? folder.ParentId;
            if (BadFolderName(name) is { } wrong) return Fail(wrong);
            if (parent != 0 && Mail(store, id, parent) is null || parent != folder.ParentId && !MayHold(store, http, id, parent))
                return Fail("No such folder.", 404);
            if (parent == folderId || store.IsDescendant(id, parent, folderId)) return Fail("A folder cannot be moved into itself.");
            if (store.FolderNameTaken(id, parent, name, folderId)) return Fail("A folder with that name already exists there.");
            store.UpdateFolder(id, folderId, parent, name);
            Audit(http, $"renamed or moved the folder {folder.Name} of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        // A folder goes to Deleted Items first; deleting it from there removes it.
        api.MapDelete("/users/{id:long}/mail/folders/{folderId:long}", (long id, long folderId, HttpContext http, MailStore store) =>
        {
            if (Mail(store, id, folderId) is not { } folder) return Fail("No such folder.", 404);
            if (IsFixed(folder)) return Fail("That folder cannot be deleted.");
            var trash = store.FolderOfType(id, FolderType.Deleted).Id;
            var removed = store.IsDescendant(id, folderId, trash);
            if (removed) store.DeleteFolder(id, folderId);
            else
            {
                var name = folder.Name;
                for (var i = 2; store.FolderNameTaken(id, trash, name, folderId); i++) name = $"{folder.Name} {i}";
                store.UpdateFolder(id, folderId, trash, name);
            }
            Audit(http, $"deleted the folder {folder.Name} of {store.GetUser(id)?.Email}");
            return Results.Json(new { removed });
        });

        api.MapPost("/users/{id:long}/folders/{folderId:long}",
            (long id, long folderId, FolderChange change, HttpContext http, MailStore store) =>
        {
            if (store.GetFolder(id, folderId) is not { } folder || FolderType.KindOf(folder.Type) == FolderKind.Mail || IsFixed(folder))
                return Fail("That folder cannot be renamed.");
            var name = change.Name?.Trim() ?? "";
            if (BadFolderName(name) is { } wrong) return Fail(wrong);
            if (store.FolderNameTaken(id, folder.ParentId, name, folderId)) return Fail("A folder with that name already exists.");
            store.UpdateFolder(id, folderId, folder.ParentId, name);
            Audit(http, $"renamed the folder {folder.Name} of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
    }
}
