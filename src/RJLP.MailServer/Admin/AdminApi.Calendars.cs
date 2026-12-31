using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A calendar to follow.</summary>
public sealed record NewSubscription(string? Name, string? Url);
/// <summary>Whether a shared link shows only when the owner is busy.</summary>
public sealed record PublishRequest(bool BusyOnly);

/// <summary>Following calendars by web address, sharing one by link and the booking page. In webmail, for the owner only.</summary>
public static partial class AdminApi
{
    // Empty, or a zone this computer knows.
    private static bool KnownZone(string zone) => zone.Length == 0 || zone.Length <= 64 && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _);
    private static void MapCalendars(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/booking", (long id, MailStore store) =>
            Results.Json(new { page = store.BookingOf(id), zone = store.ChosenTimeZone(id) }));

        api.MapPut("/users/{id:long}/booking", (long id, BookingPage page, MailStore store) =>
        {
            var slug = page.Slug?.Trim().ToLowerInvariant() ?? "";
            var title = page.Title?.Trim() ?? "";
            if (slug.Length is < 3 or > 60 || !slug.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                return Fail("The address needs 3 to 60 letters, digits or hyphens.");
            if (store.BookingAt(slug) is { } taken && taken.UserId != id) return Fail("That address is taken.");
            if (title.Length is 0 or > 100 || title.Any(char.IsControl)) return Fail("Enter what is being booked.");
            if (page.Days is < 1 or > 127 || page.From < 0 || page.To > 1440 || page.Minutes is < 10 or > 480 || page.From + page.Minutes > page.To)
                return Fail("Choose days, and hours long enough for one appointment.");
            if (page.Ahead is < 1 or > 90) return Fail("Offer between 1 and 90 days ahead.");
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(page.TimeZone ?? "", out _)) return Fail("Unknown time zone.");
            store.SaveBooking(id, page with { Slug = slug, Title = title });
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/calendars", (long id, MailStore store) => Results.Json(new
        {
            subscriptions = store.Subscriptions(id).Select(s => new
            {
                s.FolderId, s.Url, s.Error, refreshed = s.Refreshed == 0 ? (DateTime?)null : new DateTime(s.Refreshed, DateTimeKind.Utc)
            }),
            publications = store.Publications(id).Select(p => new { p.FolderId, p.BusyOnly, path = $"/calendars/{p.Token}.ics" })
        }));

        api.MapPost("/users/{id:long}/calendars", async (long id, NewSubscription request, MailStore store, CalendarFeeds feeds,
            CancellationToken ct) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            try
            {
                var made = await feeds.SubscribeAsync(user, request.Name, request.Url, ct);
                return Results.Json(new { made.FolderId, made.Error });
            }
            catch (ArgumentException ex) { return Fail(ex.Message); }
        });

        api.MapPost("/users/{id:long}/calendars/{folderId:long}/refresh", async (long id, long folderId, MailStore store,
            CalendarFeeds feeds, CancellationToken ct) =>
        {
            if (store.Subscriptions(id).FirstOrDefault(s => s.FolderId == folderId) is not { } subscription)
                return Fail("No such calendar.", 404);
            await feeds.RefreshAsync(subscription, ct);
            return Results.Json(new { error = store.Subscriptions(id).First(s => s.FolderId == folderId).Error });
        });

        api.MapPost("/users/{id:long}/calendars/{folderId:long}/publish", (long id, long folderId, PublishRequest request, MailStore store) =>
        {
            if (store.GetFolder(id, folderId) is not { } folder || FolderType.KindOf(folder.Type) != FolderKind.Calendar)
                return Fail("No such calendar.", 404);
            store.Publish(id, folderId, CalendarFeeds.NewToken(), request.BusyOnly);
            return Results.Json(Done);
        });

        api.MapDelete("/users/{id:long}/calendars/{folderId:long}/publish", (long id, long folderId, MailStore store) =>
        {
            store.Unpublish(id, folderId);
            return Results.Json(Done);
        });
    }
}
