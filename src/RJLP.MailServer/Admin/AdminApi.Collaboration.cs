using RJLP.MailServer.Calendaring;
using System.Text.Json;
using RJLP.MailServer.Acme;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>Request to add a folder; Kind is "calendar", "contacts", "tasks" or "notes".</summary>
public sealed record NewFolder(string? Name, string? Kind);
/// <summary>Request to share a mailbox with one user or one group.</summary>
public sealed record ShareUpdate(long? UserId, long? GroupId, Access Mail, Access Calendar, Access Contacts, bool SendAs,
    bool OnBehalf = false, bool Invitations = false,
    Access Tasks = Access.None, Access Notes = Access.None);
/// <summary>A group as submitted by the web form.</summary>
public sealed record GroupUpdate(string? Name, string? Address, PostPolicy Policy, List<string>? Members);
/// <summary>The Let's Encrypt form; Directory is "production", "staging" or "custom".</summary>
public sealed record AcmeUpdate(bool Enabled, bool AgreeToTerms, string? Email, List<string>? Names, string? Directory, int HttpPort);

/// <summary>An address that can be offered while typing. Detail says where an alias leads or whose contact it is.</summary>
public sealed record KnownAddress(string Address, string Name, string Kind, string Detail);

/// <summary>API routes for contacts, calendars, sharing, groups and automatic certificates.</summary>
public static partial class AdminApi
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static void MapPim(RouteGroupBuilder api)
    {
        // Calendar, contact, task and note folders of one mailbox.
        api.MapGet("/users/{id:long}/folders", (long id, HttpContext http, MailStore store) =>
        {
            var writable = Writable(store, http, id);
            return Results.Json(Allowed(store, http, id).Where(f => FolderType.KindOf(f.Type) != FolderKind.Mail).Select(f => new
            {
                f.Id, f.Name, kind = FolderType.KindOf(f.Type).ToString().ToLowerInvariant(),
                standard = !FolderType.IsUserCreated(f.Type), items = store.ItemVersions(id, f.Id).Count,
                canWrite = writable?.Contains(f.Id) ?? true
            }));
        });

        api.MapPost("/users/{id:long}/folders", (long id, NewFolder folder, HttpContext http, MailStore store) =>
        {
            var name = folder.Name?.Trim() ?? "";
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (http.Items.TryGetValue(ViewerItem, out var viewer))
            {
                var share = store.AccessTo((long)viewer!).GetValueOrDefault(id);
                if (!(folder.Kind == "calendar" && share?.Calendar == Access.Write ||
                      folder.Kind == "contacts" && share?.Contacts == Access.Write ||
                      folder.Kind == "tasks" && share?.Tasks == Access.Write || folder.Kind == "notes" && share?.Notes == Access.Write))
                    return Fail("You do not have that access to this mailbox.", 403);
            }
            if (name.Length is 0 or > 256 || name.Any(char.IsControl)) return Fail("Enter a name.");
            if (store.FolderNameTaken(id, 0, name)) return Fail("A folder with that name already exists.");
            var type = folder.Kind switch
            {
                "calendar" => FolderType.UserCalendar, "tasks" => FolderType.UserTasks, "notes" => FolderType.UserNotes,
                _ => FolderType.UserContacts
            };
            store.CreateFolder(id, 0, name, type);
            Audit(http, $"created the folder {name} for {user.Email}");
            return Results.Json(Done);
        });

        api.MapDelete("/users/{id:long}/folders/{folderId:long}", (long id, long folderId, HttpContext http, MailStore store) =>
        {
            if (store.GetFolder(id, folderId) is not { } folder || !FolderType.IsUserCreated(folder.Type))
                return Fail("That folder cannot be deleted.");
            store.DeleteFolder(id, folderId);
            Audit(http, $"deleted the folder {folder.Name}");
            return Results.Json(Done);
        });

        // Contacts, events, tasks or notes, depending on the folder.
        api.MapGet("/folders/{folderId:long}/items", (long folderId, MailStore store) =>
        {
            if (Pim(store, folderId) is not { } folder) return Fail("No such folder.", 404);
            var kind = FolderType.KindOf(folder.Type);
            return Results.Json(store.Items(folder.UserId, folderId).Select(i =>
            {
                var fields = PimData.Parse(i.Data);
                object data = kind switch
                {
                    FolderKind.Calendar => PimForms.ReadEvent(fields), FolderKind.Tasks => PimForms.ReadTask(fields),
                    FolderKind.Notes => PimForms.ReadNote(fields), _ => PimForms.ReadContact(fields)
                };
                return new { i.Id, data };
            }));
        });

        api.MapPost("/folders/{folderId:long}/items", (long folderId, JsonElement? body, HttpContext http, MailStore store, Meetings meetings) =>
            SaveItem(store, meetings, http, folderId, null, body ?? default));
        api.MapPut("/folders/{folderId:long}/items/{itemId:long}",
            (long folderId, long itemId, JsonElement? body, HttpContext http, MailStore store, Meetings meetings) =>
                SaveItem(store, meetings, http, folderId, itemId, body ?? default));

        api.MapDelete("/folders/{folderId:long}/items/{itemId:long}", (long folderId, long itemId, HttpContext http, MailStore store, Meetings meetings) =>
        {
            if (Pim(store, folderId) is not { } folder || store.GetItem(folder.UserId, itemId) is not { } item || item.FolderId != folderId)
                return Fail("No such item.", 404);
            store.DeleteItem(folder.UserId, itemId);
            // Guests of a meeting the owner arranged are told it is off.
            if (FolderType.KindOf(folder.Type) == FolderKind.Calendar && !http.Items.ContainsKey(ViewerItem) &&
                store.GetUser(folder.UserId) is { } organizer)
                meetings.Invite(organizer, PimData.Parse(item.Data), cancel: true);
            Audit(http, $"deleted an item from {folder.Name} of {store.GetUser(folder.UserId)?.Email}");
            return Results.Json(Done);
        });

    }

    private static void MapCollaboration(RouteGroupBuilder api)
    {
        // Sharing one mailbox with people or groups.
        api.MapGet("/users/{id:long}/shares", (long id, MailStore store) => Results.Json(store.Shares(id).Select(s => new
        {
            s.Id, s.UserId, s.GroupId, s.Mail, s.Calendar, s.Contacts, s.SendAs, s.OnBehalf, s.Invitations, s.Tasks, s.Notes,
            name = s.UserId is { } u ? store.GetUser(u)?.Email : "Group: " + store.GetGroup(s.GroupId!.Value)?.Name
        })));
        api.MapPut("/users/{id:long}/shares", (long id, ShareUpdate share, HttpContext http, MailStore store) =>
        {
            if (!new[] { share.Mail, share.Calendar, share.Contacts, share.Tasks, share.Notes }.All(Enum.IsDefined)) return Fail("Unknown access level.");
            store.SaveShare(id, share.UserId, share.GroupId, share.Mail, share.Calendar, share.Contacts, share.SendAs,
                share.OnBehalf, share.Invitations, share.Tasks, share.Notes);
            Audit(http, $"changed sharing of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
        api.MapDelete("/users/{id:long}/shares/{shareId:long}", (long id, long shareId, HttpContext http, MailStore store) =>
        {
            store.DeleteShare(id, shareId);
            Audit(http, $"stopped sharing {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        // Groups and distribution lists.
        // Suggestions for adding members to a group: addresses this server knows about.
        api.MapGet("/addresses", (string? q, MailStore store) => Results.Json(Addresses(store, q)));

        api.MapGet("/groups", (MailStore store) => Results.Json(store.Groups()
            .Select(g => new { g.Id, g.Name, g.Address, g.Policy, members = store.Members(g.Id) })));
        api.MapPost("/groups", (GroupUpdate group, HttpContext http, MailStore store) => SaveGroup(store, http, 0, group));
        api.MapPut("/groups/{id:long}", (long id, GroupUpdate group, HttpContext http, MailStore store) => SaveGroup(store, http, id, group));
        api.MapDelete("/groups/{id:long}", (long id, HttpContext http, MailStore store) =>
        {
            if (store.GetGroup(id) is not { } group) return Fail("No such group.", 404);
            store.DeleteGroup(id);
            Audit(http, $"deleted the group {group.Name}");
            return Results.Json(Done);
        });

        // Let's Encrypt.
        api.MapPost("/certificate/acme", async (AcmeUpdate update, HttpContext http, ServerOptions options, AcmeService acme) =>
        {
            var next = new AcmeOptions
            {
                Enabled = update.Enabled,
                AgreeToTerms = update.AgreeToTerms,
                Email = update.Email?.Trim() ?? "",
                Names = (update.Names ?? []).Select(n => n.Trim().ToLowerInvariant()).Where(n => n.Length > 0).Distinct().ToList(),
                // Only the two Let's Encrypt services, or a private authority already set in the file.
                DirectoryUrl = update.Directory switch
                {
                    "production" => AcmeOptions.Production,
                    "staging" => AcmeOptions.Staging,
                    _ => options.Acme.DirectoryUrl
                },
                HttpPort = update.HttpPort,
                TrustedRootFile = options.Acme.TrustedRootFile
            };
            if (next.HttpPort is < 1 or > 65535) return Fail("The challenge port is not valid.");
            if (next.Enabled && !next.AgreeToTerms) return Fail("Accept the terms of service to continue.");
            var saved = ConfigFile.ReadRaw(options);
            saved.Acme = next;
            ConfigFile.Save(options.ConfigFile, saved);
            if (options.IsSite) next.TrustedRootFile = "";
            options.Acme = next;
            Audit(http, "changed automatic certificate settings");
            if (!next.Enabled) return Results.Json(Done);
            try { await acme.RequestAsync(http.RequestAborted); }
            catch (AcmeException ex) { return Fail("Settings saved, but no certificate was issued. " + ex.Message); }
            return Results.Json(Done);
        });
    }

    /// <summary>A folder of contacts, events, tasks or notes, whoever owns it.</summary>
    private static Folder? Pim(MailStore store, long folderId) =>
        store.FolderOwner(folderId) is { } owner && store.GetFolder(owner, folderId) is { } folder &&
        FolderType.KindOf(folder.Type) != FolderKind.Mail ? folder : null;

    private static IResult SaveItem(MailStore store, Meetings meetings, HttpContext http, long folderId, long? itemId, JsonElement body)
    {
        if (Pim(store, folderId) is not { } folder) return Fail("No such folder.", 404);
        var existing = itemId is { } id ? store.GetItem(folder.UserId, id) : null;
        if (itemId is not null && existing?.FolderId != folderId) return Fail("No such item.", 404);
        if (body.ValueKind != JsonValueKind.Object) return Fail("Some values are missing or not valid.");
        var fields = existing is null ? [] : PimData.Parse(existing.Data);
        var owner = store.GetUser(folder.UserId)!;
        EventForm? meeting = null;
        List<string> removed = [];
        try
        {
            fields = FolderType.KindOf(folder.Type) switch
            {
                FolderKind.Calendar => PimForms.WriteEvent(meeting = body.Deserialize<EventForm>(Web)!, fields),
                FolderKind.Tasks => PimForms.WriteTask(body.Deserialize<TaskForm>(Web)!, fields),
                FolderKind.Notes => PimForms.WriteNote(body.Deserialize<NoteForm>(Web)!, fields),
                _ => PimForms.WriteContact(body.Deserialize<ContactForm>(Web)!, fields)
            };
        }
        catch (JsonException) { return Fail("Some values are missing or not valid."); }

        // Invitations go out in the owner's name, so only the owner arranges meetings.
        var own = !http.Items.ContainsKey(ViewerItem);
        if (meeting?.Attendees is { } guests && own) removed = PimForms.SetAttendees(fields, guests, owner);

        if (existing is null) store.AddItem(folder.UserId, folderId, PimData.Serialize(fields));
        else store.UpdateItem(folder.UserId, existing.Id, PimData.Serialize(fields));
        if (meeting?.Attendees is not null && own)
        {
            if (removed.Count > 0) meetings.Invite(owner, PimForms.ForOnly(fields, removed), cancel: true);
            meetings.Invite(owner, fields);
        }
        Audit(http, $"saved an item in {folder.Name} of {owner.Email}");
        return Results.Json(Done);
    }

    private const int Suggestions = 20;

    /// <summary>Mailboxes, aliases, lists and contacts whose name or address contains the text.</summary>
    private static List<KnownAddress> Addresses(MailStore store, string? text)
    {
        var users = store.Users();
        return Find(store, text, users, users, aliases: true);
    }

    /// <summary>What a mailbox owner is offered: their own contacts, then the mailboxes and lists here.</summary>
    private static List<object> Recipients(MailStore store, User owner, string? text)
    {
        var users = store.Users();
        var profiles = store.Profiles();
        // Job title and department of people here, to tell similar names apart.
        var roles = users.ToDictionary(u => u.Email, u => profiles.GetValueOrDefault(u.Id) is { } p
            ? string.Join(", ", new[] { p.JobTitle, p.Department }.Where(v => v.Length > 0)) : "", StringComparer.OrdinalIgnoreCase);
        var query = text?.Trim() ?? "";
        // The owner's own groups come first, and put everyone in them into the box.
        var groups = query.Length == 0 ? [] : store.ContactGroups(owner.Id)
            .Where(g => g.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(5)
            .Select(g => (object)new { Address = $"{g.Members.Length} people", g.Name, role = "group", value = string.Join(", ", g.Members) }).ToList();
        return [.. groups, .. Find(store, text, users, [owner], aliases: false, contactsFirst: true).Select(a => (object)new
        {
            a.Address, a.Name, role = roles.GetValueOrDefault(a.Address) ?? "",
            // Ready to put in an address box, with the name quoted where it needs to be.
            value = a.Name.Length > 0 ? new MimeKit.MailboxAddress(a.Name.Replace(';', ' '), a.Address).ToString() : a.Address
        })];
    }

    private static List<KnownAddress> Find(MailStore store, string? text, List<User> directory, List<User> contactOwners,
        bool aliases, bool contactsFirst = false)
    {
        var query = text?.Trim() ?? "";
        if (query.Length is < 1 or > 100) return [];
        var found = new Dictionary<string, KnownAddress>(StringComparer.OrdinalIgnoreCase);
        void Offer(string? address, string name, string kind, string detail)
        {
            if (found.Count >= Suggestions || address?.Trim() is not { Length: > 0 } email || !email.Contains('@')) return;
            if (email.Contains(query, StringComparison.OrdinalIgnoreCase) || name.Contains(query, StringComparison.OrdinalIgnoreCase))
                found.TryAdd(email, new KnownAddress(email, name, kind, detail));
        }

        void Directory()
        {
            foreach (var user in directory) Offer(user.Email, user.DisplayName, "mailbox", "");
            foreach (var group in store.Groups()) Offer(group.Address, group.Name, "list", "");
            if (aliases)
                foreach (var (alias, email) in store.Aliases()) Offer(alias, "", "alias", email);
        }
        if (!contactsFirst) Directory();
        // Contacts are read only while there is room, as that means decoding every one.
        foreach (var user in contactOwners)
            foreach (var folder in store.Folders(user.Id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Contacts))
            {
                if (found.Count >= Suggestions) break;
                foreach (var item in store.Items(user.Id, folder.Id))
                {
                    var contact = PimForms.ReadContact(PimData.Parse(item.Data));
                    var name = string.Join(' ', new[] { contact.FirstName, contact.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (name.Length == 0) name = contact.Company ?? "";
                    Offer(Plain(contact.Email), name, "contact", user.Email);
                    Offer(Plain(contact.Email2), name, "contact", user.Email);
                }
            }
        if (contactsFirst) Directory();
        return [.. found.Values];
    }

    // Phones may store a contact's address as "Name" <address>.
    private static string? Plain(string? address) =>
        address is not null && MimeKit.MailboxAddress.TryParse(address, out var parsed) ? parsed.Address : address;

    private static IResult SaveGroup(MailStore store, HttpContext http, long id, GroupUpdate group)
    {
        if (!Enum.IsDefined(group.Policy)) return Fail("Unknown posting rule.");
        store.SaveGroup(id, group.Name ?? "", group.Address, group.Policy, group.Members ?? []);
        Audit(http, $"saved the group {group.Name}");
        return Results.Json(Done);
    }
}
