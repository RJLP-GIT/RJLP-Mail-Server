using System.Text.Json;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A password set for someone by an administrator or the helpdesk.</summary>
public sealed record PasswordReset(string? Password, bool MustChange = true);
/// <summary>Whether a new password is required at the next webmail sign-in.</summary>
public sealed record MustChange(bool On);
/// <summary>A new role for an administrator, with the password of whoever changes it.</summary>
public sealed record RoleChange(string? Role, string? Current);

/// <summary>A role to add (no id) or change, with the password of whoever does it.</summary>
public sealed record RoleEdit(string? Id, string? Name, List<string>? Permissions, string? Current);

/// <summary>Administrator roles, password rules and forced password changes.</summary>
public static partial class AdminApi
{
    private static bool MayCall(MailStore store, string admin, HttpRequest request) => store.AdminRole(admin) is var role && role == "full" ||
        role == "sitekeeper" && Keeper.IsMatch($"{request.Method} {request.Path.Value}") || role != "sitekeeper" && AdminPermissions.Allow(Granted(store, admin), request.Method, request.Path.Value ?? "");

    // What an administrator's role holds. A role that no longer exists holds nothing.
    private static List<string> Granted(MailStore store, string admin)
    {
        var role = store.AdminRole(admin);
        return role == "full" ? AdminPermissions.All.Select(p => p.Id).ToList()
            : store.Roles().FirstOrDefault(r => r.Id == role)?.Permissions ?? [];
    }

    // The parts of the settings that decide who can get in, what is copied elsewhere and where updates come from.
    private static bool OnlyFullMayChange(ServerOptions before, ServerOptions after)
    {
        static string Guarded(ServerOptions o) => JsonSerializer.Serialize(new object[]
        {
            o.Oidc, o.Ldap, o.Compliance, o.Updates, o.Admin, o.Security.AdminNetworks, o.Security.TrustedProxies, o.Security.AdminCountries, o.Security.AdminBlockedCountries, o.Security.CountryFile,
            o.Security.MailCountries, o.Security.MailBlockedCountries, o.Security.MaxMindAccountId, o.Security.MaxMindLicenseKey,
            o.Security.MaxStayAdminMinutes, o.Security.MaxStayWebmailMinutes
        });
        return Guarded(before) != Guarded(after);
    }

    // Put in the mailbox, and sent to the recovery address as well: whoever now knows the password could delete
    // the first, but not the second.
    private static void TellOfSignInChange(HttpContext http, MailStore store, User user, string what)
    {
        store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, Notices.SignInChanged(user.Email, user, what, store.LocalTime(user.Id, DateTime.UtcNow)));
        var recovery = store.RecoveryAddress(user.Id);
        if (recovery.Length == 0) return;
        var sender = $"postmaster@{Delivery.DomainOf(user.Email)}";
        http.RequestServices.GetRequiredService<Delivery>()
            .Route(sender, [recovery], Notices.SignInChanged(recovery, user, what, store.LocalTime(user.Id, DateTime.UtcNow)), fromServer: true);
    }

    // A role's name, or null when there is no such role.
    private static string? RoleName(MailStore store, string? id) =>
        id == "full" ? "Full administrator" : store.Roles().FirstOrDefault(r => r.Id == id)?.Name;

    private static void MapRoles(RouteGroupBuilder api)
    {
        api.MapPost("/users/{id:long}/helpdesk-reset", (long id, PasswordReset reset, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (user.Directory) return Fail("This password is managed by your organisation's directory.");
            var password = reset.Password ?? "";
            if (store.PasswordRules().Problem(password) is { } problem) return Fail(problem);
            store.SetPassword(id, Passwords.Hash(password));
            store.DeletePasskeys(MailStore.PasskeyOwner(id));
            store.SetMustChangePassword(id, reset.MustChange);
            TellOfSignInChange(http, store, user, "set a new password");
            Audit(http, $"reset the password of {user.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/password-state", (long id, MailStore store) =>
            Results.Json(new { mustChange = store.MustChangePassword(id) }));

        api.MapPut("/users/{id:long}/password-state", (long id, MustChange change, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            store.SetMustChangePassword(id, change.On);
            Audit(http, $"{(change.On ? "required" : "stopped requiring")} a new password of {user.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/password-rules", (MailStore store) => Results.Json(store.PasswordRules()));

        api.MapPut("/password-rules", (PasswordRules rules, HttpContext http, MailStore store) =>
        {
            if (rules.MinLength is < 8 or > 64) return Fail("The shortest length can be from 8 to 64.");
            store.SetPasswordRules(rules);
            Audit(http, "changed the password rules");
            return Results.Json(Done);
        });

        api.MapPost("/admins/{name}/role", (string name, RoleChange change, HttpContext http, AdminSessions sessions, MailStore store,
            Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, change.Current) is { } refused) return refused;
            // Never your own, so that an administrator with every right always remains.
            if (name == sessions.Find(http.Request.Cookies[Cookie])) return Fail("You cannot change your own role.");
            if (RoleName(store, change.Role) is not { } role) return Fail("Unknown role.");
            if (!store.SetAdminRole(name, change.Role!)) return Fail("No such administrator.", 404);
            Audit(http, $"gave {name} the role {role}");
            return Results.Json(Done);
        });

        api.MapGet("/roles", (MailStore store) =>
        {
            var held = store.Admins().Select(store.AdminRole).ToList();
            return Results.Json(new
            {
                permissions = AdminPermissions.All.Select(p => new { p.Id, p.Name, p.Help }),
                roles = store.Roles().Select(r => new { r.Id, r.Name, r.Permissions, builtIn = r.Id == MailStore.Helpdesk.Id, admins = held.Count(x => x == r.Id) })
            });
        });

        api.MapPost("/roles", (RoleEdit edit, HttpContext http, AdminSessions sessions, MailStore store, Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, edit.Current) is { } refused) return refused;
            var name = edit.Name?.Trim() ?? "";
            var permissions = (edit.Permissions ?? []).Distinct().ToList();
            if (name.Length is 0 or > 40 || name.Any(char.IsControl)) return Fail("Give the role a name of up to 40 characters.");
            if (permissions.Count == 0 || permissions.Any(p => AdminPermissions.All.All(a => a.Id != p)))
                return Fail("Tick what the role may do.");
            var all = store.Roles();
            var id = edit.Id is { Length: > 0 } given ? given : Guid.NewGuid().ToString("N");
            if (id == MailStore.Helpdesk.Id) return Fail("The Helpdesk role cannot be changed. Make a role of your own instead.");
            if (edit.Id is { Length: > 0 } && all.All(r => r.Id != id)) return Fail("No such role.", 404);
            if (name.Equals("Full administrator", StringComparison.OrdinalIgnoreCase) ||
                all.Any(r => r.Id != id && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return Fail("There is already a role with that name.");
            if (edit.Id is not { Length: > 0 } && all.Count >= 30) return Fail("Remove a role you no longer use first.");
            store.SaveRole(new AdminRole(id, name, permissions));
            Audit(http, $"saved the role {name}: {string.Join(", ", permissions)}");
            return Results.Json(new { id });
        });

        api.MapPost("/roles/{id}/delete", (string id, Confirmation confirmation, HttpContext http, AdminSessions sessions, MailStore store,
            Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, confirmation.Current) is { } refused) return refused;
            if (id == MailStore.Helpdesk.Id || store.Roles().FirstOrDefault(r => r.Id == id) is not { } role)
                return Fail("That role cannot be removed.");
            if (store.Admins().Any(a => store.AdminRole(a) == id)) return Fail("Give its administrators another role first.");
            store.DeleteRole(id);
            Audit(http, $"removed the role {role.Name}");
            return Results.Json(Done);
        });
    }
}
