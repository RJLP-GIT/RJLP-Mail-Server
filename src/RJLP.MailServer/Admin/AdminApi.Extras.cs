using System.Globalization;
using System.Text;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Admin;

/// <summary>A .vcf, .ics or .csv file to read into a folder, base64 encoded.</summary>
public sealed record PimImport(string? Name, string? Data);
/// <summary>An address a mailbox owner blocks.</summary>
public sealed record BlockedSender(string? Value);
/// <summary>A browser's push subscription, and how far its clock is from UTC.</summary>
public sealed record PushRequest(string? Endpoint, string? P256dh, string? Auth, int OffsetMinutes);

/// <summary>Free time, reminders, importing contacts and calendars, blocked senders and app sign-ins.</summary>
public static partial class AdminApi
{
    private static void MapExtras(RouteGroupBuilder api)
    {
        // When people here are busy, for arranging a meeting. Only the times are given, never what they are for.
        api.MapGet("/users/{id:long}/freebusy", (long id, string? who, DateTime from, DateTime to, MailStore store) =>
        {
            var start = from.ToUniversalTime();
            var end = to.ToUniversalTime();
            if (end <= start || end - start > TimeSpan.FromDays(62)) return Fail("Ask for up to two months.");
            return Results.Json((who ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(100).Select(address =>
            {
                var user = store.FindRecipient(address);
                var busy = user is null ? [] : store.Folders(user.Id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Calendar)
                    .SelectMany(f => store.Items(user.Id, f.Id))
                    .SelectMany(item => Recurrence.Occurrences(PimData.Parse(item.Data), start, end))
                    .Where(o => o.Busy != 0).OrderBy(o => o.Start)
                    .Select(o => (object)new { start = DateTime.SpecifyKind(o.Start, DateTimeKind.Utc), end = DateTime.SpecifyKind(o.End, DateTimeKind.Utc) })
                    .ToList();
                return new { address, known = user is not null, busy };
            }));
        });

        // Appointments whose reminder time has come, and tasks due today. "today" is the reader's date.
        api.MapGet("/users/{id:long}/reminders", (long id, string? today, MailStore store) => Results.Json(Reminders.Due(store, id, today)));

        // Notifications while webmail is closed: the key to subscribe with, and this browser's subscription.
        api.MapGet("/users/{id:long}/push", (long id, PushService push, ServerOptions options) =>
            Results.Json(new { allowed = options.Webmail.AllowPush, key = options.Webmail.AllowPush ? push.PublicKey : "" }));
        api.MapPost("/users/{id:long}/push", (long id, PushRequest request, MailStore store, ServerOptions options) =>
        {
            if (!options.Webmail.AllowPush) return Fail("Notifications while webmail is closed are switched off.", 403);
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (!PushService.IsPushService(request.Endpoint ?? "") || request.P256dh?.Length is not (> 80 and < 100) ||
                request.Auth?.Length is not (> 20 and < 30))
                return Fail("This browser's notification service is not supported.");
            store.SavePush(id, request.Endpoint!, request.P256dh, request.Auth, Stamp(store, user), Math.Clamp(request.OffsetMinutes, -840, 840));
            return Results.Json(Done);
        });
        api.MapDelete("/users/{id:long}/push", (long id, string? endpoint, MailStore store) =>
        {
            store.DeletePush(id, endpoint ?? "");
            return Results.Json(Done);
        });

        api.MapPost("/folders/{folderId:long}/import", (long folderId, PimImport file, HttpContext http, MailStore store) =>
        {
            if (Pim(store, folderId) is not { } folder) return Fail("No such folder.", 404);
            var bytes = Convert.FromBase64String(file.Data ?? "");
            if (bytes.Length > 20 * 1024 * 1024) return Fail("The file is too large.");
            var result = PimImporter.Run(store, folder, Path.GetExtension(file.Name ?? "").ToLowerInvariant(), Encoding.UTF8.GetString(bytes));
            Audit(http, $"imported {result.Added} item(s) into {folder.Name} of {store.GetUser(folder.UserId)?.Email}");
            return Results.Json(result);
        });

        // The owner's own blocked and allowed senders.
        api.MapGet("/users/{id:long}/blocked", (long id, MailStore store) => Results.Json(store.Blocks(id)));
        api.MapPost("/users/{id:long}/blocked", (long id, BlockedSender sender, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (store.Blocks(id).Count >= 1000) return Fail("The list is full.");
            store.SaveBlock(id, "sender", sender.Value ?? "", allow: false, "added by hand");
            Audit(http, $"blocked a sender for {user.Email}");
            return Results.Json(Done);
        });
        api.MapDelete("/users/{id:long}/blocked/{ruleId:long}", (long id, long ruleId, HttpContext http, MailStore store) =>
        {
            store.DeleteBlock(id, ruleId);
            Audit(http, $"changed the blocked senders of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/appsessions", (long id, MailStore store) => Results.Json(store.AppSessions(id).Select(s => new
        {
            s.Id, s.Label, created = new DateTime(s.Created, DateTimeKind.Utc), used = new DateTime(s.Used, DateTimeKind.Utc)
        })));
        api.MapDelete("/users/{id:long}/appsessions/{sessionId:long}", (long id, long sessionId, HttpContext http, MailStore store) =>
        {
            store.DeleteAppSession(id, sessionId);
            // Which browser was which is not known, so all stop being notified; those still signed in subscribe again.
            store.DeletePush(id);
            Audit(http, $"signed out an installed app of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
    }
}
