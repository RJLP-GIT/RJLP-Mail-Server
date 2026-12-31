using System.Globalization;
using System.Text;
using RJLP.MailServer.Calendaring;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer;

/// <summary>The public booking page: plain HTML, a month to pick a day from and that day's times.</summary>
internal static class BookingSite
{
    public static void Map(WebApplication app)
    {
        // The button in the owner's notice. Opening it only asks: mail programs and scanners follow links by themselves.
        app.MapGet("/book-invite/{code}", (string code, HttpContext http, Bookings bookings, MailStore store) =>
        {
            var brand = PublicPage.BrandOf(store);
            if (bookings.Booked(code) is not var (request, owner, fields, onCalendar))
                return PublicPage.Card(http, brand, "Not found", "<p>That booking is not known.</p>", 404);
            var invite = MeetingCalendar.FromFields(fields, "REQUEST");
            return PublicPage.Card(http, brand, "Send calendar invite",
                $"<dl><dt>To</dt><dd>{PublicPage.E(request.Guest)}</dd><dt>What</dt><dd>{PublicPage.E(request.Title)}</dd>" +
                $"<dt>When</dt><dd>{PublicPage.E(store.LocalTime(owner.Id, invite.Start))}</dd></dl>" +
                (onCalendar ? "" : "<p>It is no longer on your calendar, and will be put back.</p>") +
                "<form method=\"post\"><button>Send invite</button></form>");
        });
        app.MapPost("/book-invite/{code}", (string code, HttpContext http, Bookings bookings, MailStore store) =>
        {
            var (done, message) = bookings.SendInvite(code);
            return PublicPage.Card(http, PublicPage.BrandOf(store), done ? "Invitation sent" : "Not sent",
                $"<p>{PublicPage.E(message)}</p>", done ? 200 : 400);
        });

        app.MapGet("/book/{slug}", (string slug, string? day, HttpContext http, Bookings bookings, MailStore store) =>
            Page(http, bookings, store, slug, day, null));

        app.MapPost("/book/{slug}", async (string slug, HttpContext http, Bookings bookings, MailStore store) =>
        {
            if (bookings.Find(slug) is not { } found) return Gone(http, store);
            var brand = PublicPage.BrandOf(store);
            if (!http.Request.HasFormContentType || http.Request.ContentLength is null or > 16_384)
                return PublicPage.Card(http, brand, "Not booked", "<p>That did not arrive properly.</p>", 400);
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (!long.TryParse(form["start"], out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
                return Page(http, bookings, store, slug, null, "Choose a time.", form);
            var start = new DateTime(ticks, DateTimeKind.Utc);
            var error = bookings.Book(found.Owner, found.Page, start, form["name"], form["email"], form["note"],
                http.Connection.RemoteIpAddress?.ToString() ?? "");
            return error is null
                ? PublicPage.Card(http, brand, "You're booked",
                    $"<p>Your time with {PublicPage.E(found.Owner.DisplayName)} is booked. An invitation is on its way to your email address.</p>")
                : Page(http, bookings, store, slug, null, error, form);
        });
    }

    private static IResult Gone(HttpContext http, MailStore store) =>
        PublicPage.Card(http, PublicPage.BrandOf(store), "Not found", "<p>There is no booking page here.</p>", 404);

    private static IResult Page(HttpContext http, Bookings bookings, MailStore store, string slug, string? day, string? error,
        IFormCollection? typed = null)
    {
        if (bookings.Find(slug) is not { } found) return Gone(http, store);
        var (owner, page) = found;
        var days = bookings.Free(owner, page).GroupBy(f => f.Local.Date).ToList();
        var html = new StringBuilder($"<p class=\"muted\">{page.Minutes} minutes · Times are in {PublicPage.E(page.TimeZone)}</p>");
        if (error is not null) html.Append($"<p class=\"error\">{PublicPage.E(error)}</p>");
        if (days.Count == 0) html.Append("<p>No times are free at the moment.</p>");
        else
        {
            var chosen = days.FirstOrDefault(d => Key(d.Key) == day) ?? days[0];
            html.Append("<div class=\"columns\"><section aria-label=\"Day\">");
            Month(html, days.Select(d => d.Key).ToList(), chosen.Key);
            html.Append($"</section><form method=\"post\"><h2>{chosen.Key.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}</h2>" +
                        "<fieldset class=\"slots\" aria-label=\"Time\">");
            foreach (var (utc, local) in chosen)
                html.Append($"<label><input type=\"radio\" name=\"start\" value=\"{utc.Ticks}\" required>" +
                            $"<span>{local.ToString("HH:mm", CultureInfo.InvariantCulture)}</span></label>");
            string Typed(string name) => PublicPage.E(typed?[name].ToString() ?? "");
            html.Append("</fieldset>" +
                        $"<label>Your name<input name=\"name\" required maxlength=\"100\" autocomplete=\"name\" value=\"{Typed("name")}\"></label>" +
                        $"<label>Your email address<input name=\"email\" type=\"email\" required maxlength=\"254\" autocomplete=\"email\" value=\"{Typed("email")}\"></label>" +
                        $"<label>Anything to add<textarea name=\"note\" rows=\"3\" maxlength=\"1000\">{Typed("note")}</textarea></label>" +
                        "<button>Book</button></form></div>");
        }
        return PublicPage.Card(http, PublicPage.BrandOf(store), $"{page.Title} with {owner.DisplayName}", html.ToString(), wide: days.Count > 0);
    }

    private static string Key(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The month of the chosen day, Monday first; the arrows go to the first free day of a neighbouring month.
    private static void Month(StringBuilder html, List<DateTime> free, DateTime chosen)
    {
        var first = new DateTime(chosen.Year, chosen.Month, 1);
        static string Arrow(DateTime? to, string sign, string label) => to is { } date
            ? $"<a href=\"?day={Key(date)}\" aria-label=\"{label}\">{sign}</a>" : $"<i>{sign}</i>";
        DateTime? earlier = free.Where(d => d < first).Select(d => (DateTime?)d).LastOrDefault();
        if (earlier is { } last) earlier = free.First(d => d.Year == last.Year && d.Month == last.Month);
        var later = free.Where(d => d >= first.AddMonths(1)).Select(d => (DateTime?)d).FirstOrDefault();
        html.Append($"<div class=\"month\">{Arrow(earlier, "‹", "Earlier month")}<strong>{first.ToString("MMMM yyyy", CultureInfo.InvariantCulture)}</strong>" +
                    $"{Arrow(later, "›", "Later month")}</div><div class=\"days\"><b>Mo</b><b>Tu</b><b>We</b><b>Th</b><b>Fr</b><b>Sa</b><b>Su</b>");
        for (var blank = ((int)first.DayOfWeek + 6) % 7; blank > 0; blank--) html.Append("<i></i>");
        for (var date = first; date.Month == first.Month; date = date.AddDays(1))
            html.Append(free.Contains(date)
                ? $"<a href=\"?day={Key(date)}\"{(date == chosen ? " aria-current=\"date\"" : "")}>{date.Day}</a>"
                : $"<span>{date.Day}</span>");
        html.Append("</div>");
    }
}
