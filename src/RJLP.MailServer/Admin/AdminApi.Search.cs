using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Admin;

/// <summary>A new administrator; Current is the password of the administrator adding them.</summary>
public sealed record NewAdmin(string? Name, string? Password, string? Current, string? Role = null);
/// <summary>Confirms a change to the administrator accounts.</summary>
public sealed record Confirmation(string? Current);

/// <summary>One thing found by a search.</summary>
public sealed record SearchHit(string Type, long MailboxId, string Mailbox, long FolderId, string Folder, long Id, string Title,
    string Detail, DateTime? Date);

/// <summary>Searching a mailbox as a whole, and the administrator accounts.</summary>
public static partial class AdminApi
{
    private const int HitsPerType = 50;

    /// <summary>
    /// Searches mail, events, contacts, tasks and notes in the given folders. The folders are the access check:
    /// pass only those the person asking may see.
    /// </summary>
    private static List<SearchHit> SearchFolders(MailStore store, IEnumerable<FolderView> folders, string? text)
    {
        var query = text?.Trim() ?? "";
        if (query.Length is < 2 or > 200) return [];
        var hits = new List<SearchHit>();
        var owners = new Dictionary<long, string>();
        foreach (var view in folders)
        {
            var owner = view.OwnerId;
            if (!owners.TryGetValue(owner, out var email)) owners[owner] = email = store.GetUser(owner)?.Email ?? "";
            var folder = view.Folder;
            if (view.Kind == FolderKind.Mail)
                hits.AddRange(store.Search(owner, query, folder.Id, HitsPerType).Select(m => new SearchHit("mail", owner, email,
                    folder.Id, folder.Name, m.Id, m.Subject, m.From, m.Received)));
            else
                foreach (var item in store.Items(owner, folder.Id))
                {
                    var fields = PimData.Parse(item.Data);
                    if (!Matches(fields, query)) continue;
                    var type = view.Kind.ToString().ToLowerInvariant();
                    var (title, detail, date) = Describe(view.Kind, fields);
                    hits.Add(new SearchHit(type, owner, email, folder.Id, folder.Name, item.Id, title, detail, date));
                }
        }
        return hits.GroupBy(h => h.Type).SelectMany(g => g.OrderByDescending(h => h.Date).ThenBy(h => h.Title).Take(HitsPerType)).ToList();
    }

    // Identifiers, time zones and pictures are encoded data, not words anyone would look for.
    private static bool Matches(IEnumerable<WbxmlNode> fields, string query) => fields.Any(f =>
        f.Name is not ("Calendar:Timezone" or "Calendar:UID" or "Contacts:Picture") &&
        (f.Value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true || Matches(f.Children, query)));

    private static (string Title, string Detail, DateTime? Date) Describe(FolderKind kind, List<WbxmlNode> fields)
    {
        switch (kind)
        {
            case FolderKind.Calendar:
                var e = PimForms.ReadEvent(fields);
                return (e.Subject ?? "", e.Location ?? "", e.Start);
            case FolderKind.Tasks:
                var t = PimForms.ReadTask(fields);
                return (t.Subject ?? "", t.DueDate is null ? "" : "due " + t.DueDate, null);
            case FolderKind.Notes:
                var n = PimForms.ReadNote(fields);
                return (n.Subject ?? "", n.Text ?? "", null);
            default:
                var c = PimForms.ReadContact(fields);
                var name = string.Join(' ', new[] { c.FirstName, c.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                return (name.Length > 0 ? name : c.Company ?? c.Email ?? "", c.Email ?? c.Mobile ?? "", null);
        }
    }

    private static void MapAdministration(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/search", (long id, string? q, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            Audit(http, $"searched the mailbox of {user.Email}");
            return Results.Json(SearchFolders(store, store.VisibleFolders(id).Where(f => f.OwnerId == id), q));
        });

        api.MapGet("/admins", (HttpContext http, AdminSessions sessions, MailStore store) =>
        {
            var me = sessions.Find(http.Request.Cookies[Cookie]);
            return Results.Json(store.Admins().Select(name => new { name, role = store.AdminRole(name), totp = store.Security(name).Secret.Length > 0, you = name == me }));
        });

        // Adding or removing an administrator asks for the password again, so that an unattended browser is not enough.
        api.MapPost("/admins", (NewAdmin admin, HttpContext http, AdminSessions sessions, MailStore store, Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, admin.Current) is { } refused) return refused;
            var name = admin.Name?.Trim().ToLowerInvariant() ?? "";
            if (name.Length is 0 or > 64 || name.Any(c => char.IsControl(c) || c is '/' or '|' or ':')) return Fail("Enter a name.");
            if (store.AdminHash(name) is not null) return Fail("There is already an administrator with that name.");
            if (RoleName(store, admin.Role ?? "full") is null) return Fail("Unknown role.");
            store.SetAdmin(name, Passwords.Hash(admin.Password ?? ""));
            store.SetAdminRole(name, admin.Role ?? "full");
            Audit(http, $"added the administrator {name}");
            return Results.Json(Done);
        });

        api.MapPost("/admins/{name}/delete", (string name, Confirmation confirmation, HttpContext http, AdminSessions sessions,
            MailStore store, Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, confirmation.Current) is { } refused) return refused;
            // Never your own account, so at least one administrator always remains.
            if (name == sessions.Find(http.Request.Cookies[Cookie])) return Fail("You cannot remove your own account.");
            if (!store.DeleteAdmin(name)) return Fail("No such administrator.", 404);
            sessions.RemoveAll(name);
            Audit(http, $"removed the administrator {name}");
            return Results.Json(Done);
        });
    }

    private static IResult? Confirm(HttpContext http, AdminSessions sessions, Authenticator auth, string? password)
    {
        // Asking for the password again is for people at the pages; a script's token has none to give.
        if (sessions.Find(http.Request.Cookies[Cookie]) is not { } name) return Fail("Sign in to the administration pages to do this.", 403);
        if (auth.IsLockedOut(Remote(http))) return Fail("Too many attempts. Try again later.", 429);
        // The super administrator's password is kept by the first site.
        if (name.StartsWith(AdminSessions.Super, StringComparison.Ordinal))
        {
            name = name[AdminSessions.Super.Length..];
            auth = http.RequestServices.GetRequiredService<Sites.SiteHost>().Main.Get<Authenticator>();
        }
        return auth.AuthenticateAdmin(name, password ?? "", Remote(http)) ? null : Fail("Your password is wrong.", 403);
    }
}
