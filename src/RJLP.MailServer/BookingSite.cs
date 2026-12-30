using System.Globalization;
using System.Text;
using RJLP.MailServer.Calendaring;

namespace RJLP.MailServer;

/// <summary>The public booking page: plain HTML, a day at a time.</summary>
internal static class BookingSite
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/book/{slug}", (string slug, string? day, HttpContext http, Bookings bookings) => Page(http, bookings, slug, day, null));

        app.MapPost("/book/{slug}", async (string slug, HttpContext http, Bookings bookings) =>
        {
            if (bookings.Find(slug) is not { } found) return Gone(http);
            if (!http.Request.HasFormContentType || http.Request.ContentLength is null or > 16_384)
                return PublicPage.Show(http, "Not booked", "<p>That did not arrive properly.</p>", 400);
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (!long.TryParse(form["start"], out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
                return Page(http, bookings, slug, null, "Choose a time.");
            var start = new DateTime(ticks, DateTimeKind.Utc);
            var error = bookings.Book(found.Owner, found.Page, start, form["name"], form["email"], form["note"],
                http.Connection.RemoteIpAddress?.ToString() ?? "");
            return error is null
                ? PublicPage.Show(http, "Booked", "<p>Your time is booked. An invitation is on its way to your email address.</p>")
                : Page(http, bookings, slug, null, error);
        });
    }

    private static IResult Gone(HttpContext http) => PublicPage.Show(http, "Not found", "<p>There is no booking page here.</p>", 404);

    private static IResult Page(HttpContext http, Bookings bookings, string slug, string? day, string? error)
    {
        if (bookings.Find(slug) is not { } found) return Gone(http);
        var (owner, page) = found;
        var days = bookings.Free(owner, page).GroupBy(f => f.Local.Date).ToList();
        var html = new StringBuilder();
        if (error is not null) html.Append($"<p><strong>{PublicPage.E(error)}</strong></p>");
        if (days.Count == 0) html.Append("<p>No times are free at the moment.</p>");
        else
        {
            var chosen = days.FirstOrDefault(d => d.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == day) ?? days[0];
            html.Append("<form method=\"get\"><label>Day <select name=\"day\">");
            foreach (var d in days)
                html.Append($"<option value=\"{d.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}\"{(d.Key == chosen.Key ? " selected" : "")}>" +
                            $"{d.Key.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}</option>");
            html.Append("</select> <button>Show</button></label></form>");
            html.Append($"<form method=\"post\"><p>{page.Minutes} minutes. Times are in {PublicPage.E(page.TimeZone)}.</p><label>Time <select name=\"start\">");
            foreach (var (utc, local) in chosen)
                html.Append($"<option value=\"{utc.Ticks}\">{local.ToString("HH:mm", CultureInfo.InvariantCulture)}</option>");
            html.Append("</select></label><label>Your name<br><input name=\"name\" required maxlength=\"100\"></label>" +
                        "<label>Your email address<br><input name=\"email\" type=\"email\" required maxlength=\"254\"></label>" +
                        "<label>Anything to add<br><textarea name=\"note\" rows=\"3\" maxlength=\"1000\"></textarea></label>" +
                        "<button>Book</button></form>");
        }
        return PublicPage.Show(http, $"{page.Title} with {owner.DisplayName}", html.ToString());
    }
}
