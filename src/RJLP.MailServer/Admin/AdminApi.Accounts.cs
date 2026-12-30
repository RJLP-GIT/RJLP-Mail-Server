using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Admin;

/// <summary>A contact group to save; Id 0 makes a new one. Members is text with one or more addresses.</summary>
public sealed record ContactGroupEdit(long Id, string? Name, string? Members);
/// <summary>A new recovery address, with the current password to prove who asks.</summary>
public sealed record RecoveryChange(string? Address, string? Password);

/// <summary>Contact groups, the owner's devices and the recovery address. In webmail, for the owner only.</summary>
public static partial class AdminApi
{
    private static void MapAccounts(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/contactgroups", (long id, MailStore store) => Results.Json(store.ContactGroups(id)));

        api.MapPost("/users/{id:long}/contactgroups", (long id, ContactGroupEdit edit, MailStore store) =>
        {
            var name = edit.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100 || name.Any(char.IsControl)) return Fail("Give the group a name.");
            if (!InternetAddressList.TryParse((edit.Members ?? "").Replace(';', ',').Replace('\n', ','), out var parsed))
                return Fail("An address is not valid.");
            var members = parsed.Mailboxes.Where(m => m.Address.Contains('@')).Select(m => m.ToString()).Distinct().ToList();
            if (members.Count is 0 or > 500) return Fail("List between 1 and 500 addresses.");
            if (edit.Id == 0 && store.ContactGroups(id).Count >= 100) return Fail("Up to 100 groups can be kept.");
            return store.SaveContactGroup(id, edit.Id, name, members) ? Results.Json(Done) : Fail("No such group.", 404);
        });

        api.MapDelete("/users/{id:long}/contactgroups/{groupId:long}", (long id, long groupId, MailStore store) =>
        {
            store.DeleteContactGroup(id, groupId);
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/mydevices", (long id, MailStore store) => Results.Json(store.Devices(id).Select(d => new
        {
            d.DeviceId, d.DeviceType, waiting = !d.Approved, lastSeen = new DateTime(d.LastSeenTicks, DateTimeKind.Utc)
        })));

        api.MapPost("/users/{id:long}/mydevices/{device}/{action}", (long id, string device, string action, HttpContext http, MailStore store) =>
        {
            var done = action switch { "approve" => store.ApproveDevice(id, device), "remove" => store.RemoveDevice(id, device), _ => false };
            if (!done) return Fail("No such device.", 404);
            Audit(http, $"{action} own device {device}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/recovery", (long id, MailStore store, ServerOptions options) => Results.Json(new
        {
            enabled = options.Security.PasswordReset && store.GetUser(id) is { Directory: false }, address = store.RecoveryAddress(id)
        }));

        api.MapPut("/users/{id:long}/recovery", (long id, RecoveryChange change, HttpContext http, MailStore store, Authenticator auth,
            ServerOptions options) =>
        {
            if (!options.Security.PasswordReset || store.GetUser(id) is not { Directory: false } user) return Fail("Password reset is not offered.", 404);
            var from = Remote(http);
            if (auth.IsLockedOut(from)) return Fail("Too many attempts. Try again later.", 429);
            if (!Passwords.Verify(change.Password ?? "", user.PasswordHash))
            {
                auth.RecordFailure(from);
                return Fail("The current password is wrong.", 403);
            }
            var address = change.Address?.Trim() ?? "";
            if (address.Length > 0)
            {
                if (address.Length > 254 || !MailboxAddress.TryParse(address, out var parsed) || parsed.Address != address || !address.Contains('@'))
                    return Fail("Enter an email address.");
                if (store.FindRecipient(address)?.Id == id) return Fail("Use an address you can read without this password.");
            }
            store.SetRecoveryAddress(id, address);
            WebmailLog(http, user.Email, address.Length > 0 ? "set a recovery address" : "removed their recovery address");
            return Results.Json(Done);
        });
    }
}
