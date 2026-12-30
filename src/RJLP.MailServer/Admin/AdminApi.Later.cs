using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>"snooze" or "follow", and when.</summary>
public sealed record LaterRequest(string? Kind, DateTime Until);

/// <summary>Snoozing messages and asking to be reminded of them. For the mailbox's owner only.</summary>
public static partial class AdminApi
{
    private static void MapLater(RouteGroupBuilder api)
    {
        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}/later",
            (long id, long messageId, LaterRequest request, MailStore store, FollowUps followUps) =>
        {
            var until = request.Until.ToUniversalTime();
            if (until < DateTime.UtcNow || until > DateTime.UtcNow.AddYears(2)) return Fail("Choose a time in the future.");
            if (store.GetMessage(id, messageId) is null) return Fail("No such message.", 404);
            if (request.Kind == "snooze") followUps.Snooze(id, messageId, until);
            else if (request.Kind == "follow") store.SetLater(id, messageId, "follow", until, 0);
            else return Fail("Unknown choice.");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/mail/later", (long id, MailStore store) =>
            Results.Json(store.LaterFor(id).Select(l => new { l.Id, l.MessageId, l.Kind, due = new DateTime(l.Due, DateTimeKind.Utc) })));
    }
}
