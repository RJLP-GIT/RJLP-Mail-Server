using RJLP.MailServer.Mail;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Calendaring;

/// <summary>A page where people outside pick a free time, which becomes an appointment with them invited.</summary>
public sealed class Bookings(MailStore store, Meetings meetings, ServerOptions options)
{
    private const int PerVisitor = 5, PerMailbox = 20;
    private readonly Lock _gate = new(); // two people must not both get one time
    private readonly Dictionary<string, List<DateTime>> _recent = [];

    /// <summary>The page and its owner, if the address is one that is taking bookings.</summary>
    public (User Owner, BookingPage Page)? Find(string slug) =>
        store.BookingAt(slug.ToLowerInvariant()) is { } found && found.Page.Enabled && store.GetUser(found.UserId) is { Enabled: true } owner
            ? (owner, store.ChosenTimeZone(owner.Id) is { Length: > 0 } zone ? found.Page with { TimeZone = zone } : found.Page) : null;

    private static TimeZoneInfo Zone(BookingPage page) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(page.TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>The free times, as UTC starts with the owner's local time of each.</summary>
    public List<(DateTime Utc, DateTime Local)> Free(User owner, BookingPage page)
    {
        var zone = Zone(page);
        var now = DateTime.UtcNow;
        var today = TimeZoneInfo.ConvertTimeFromUtc(now, zone).Date;
        var from = now.AddDays(-1);
        var to = now.AddDays(page.Ahead + 2);
        var busy = store.Folders(owner.Id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Calendar)
            .SelectMany(f => store.Items(owner.Id, f.Id))
            .SelectMany(i => Recurrence.Occurrences(PimData.Parse(i.Data), from, to)).Where(o => o.Busy != 0).ToList();
        var free = new List<(DateTime, DateTime)>();
        for (var day = 0; day <= page.Ahead; day++)
        {
            var date = today.AddDays(day);
            if ((page.Days & 1 << (int)date.DayOfWeek) == 0) continue;
            for (var minute = page.From; minute + page.Minutes <= page.To; minute += page.Minutes)
            {
                var local = DateTime.SpecifyKind(date.AddMinutes(minute), DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(local)) continue; // the hour skipped when the clocks go forward
                var start = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                var end = start.AddMinutes(page.Minutes);
                // An hour's notice at the least.
                if (start > now.AddHours(1) && !busy.Any(b => start < b.End && b.Start < end)) free.Add((start, local));
            }
        }
        return free;
    }

    // Anyone can reach the page and it sends mail, so it is limited for each visitor and each mailbox.
    private bool TooMany(string key, int most)
    {
        var since = DateTime.UtcNow.AddHours(-24);
        foreach (var old in _recent.Where(r => r.Value.All(t => t < since)).Select(r => r.Key).ToList()) _recent.Remove(old);
        return _recent.TryGetValue(key, out var times) && times.Count(t => t >= since) >= most;
    }

    private void Count(string key)
    {
        if (!_recent.TryGetValue(key, out var times)) _recent[key] = times = [];
        times.Add(DateTime.UtcNow);
    }

    /// <summary>Takes a time. Returns what to tell the visitor if it cannot be done, otherwise null.</summary>
    public string? Book(User owner, BookingPage page, DateTime start, string? name, string? email, string? note, string visitor)
    {
        name = name?.Trim() ?? "";
        email = email?.Trim() ?? "";
        note = note?.Trim() ?? "";
        if (name.Length is 0 or > 100 || name.Any(char.IsControl)) return "Enter your name.";
        if (email.Length > 254 || !MailboxAddress.TryParse(email, out var parsed) || parsed.Address != email || !email.Contains('@'))
            return "Enter your email address.";
        if (email.Equals(owner.Email, StringComparison.OrdinalIgnoreCase)) return "That is the address of the person you are booking.";
        if (note.Length > 1000) return "The note is too long.";
        lock (_gate)
        {
            if (TooMany("from " + visitor, PerVisitor) || TooMany("for " + owner.Id, PerMailbox))
                return "Too many bookings have been made. Try again tomorrow.";
            if (!Free(owner, page).Any(f => f.Utc == start)) return "That time has just been taken. Choose another.";
            var end = start.AddMinutes(page.Minutes);
            var title = $"{page.Title} with {owner.DisplayName}";
            var fields = PimForms.WriteEvent(new EventForm(title, null, start, end, false, page.TimeZone, 15, "none", null), []);
            var uid = fields.First(f => f.Name == "Calendar:UID").Value!;
            PimForms.SetAttendees(fields, [email], owner);
            // The invitation carries only the owner's words: what a stranger types is never sent on to the address given.
            meetings.Invite(owner, fields);

            fields.RemoveAll(f => f.Name is "Calendar:Subject" or "AirSyncBase:Body");
            fields.Add(new WbxmlNode("Calendar:Subject", $"{page.Title}: {name}"));
            var details = $"Booked by {name} <{email}> from your booking page." + (note.Length > 0 ? "\r\n\r\n" + note : "");
            fields.Add(PimData.Body(details));
            var data = PimData.Serialize(fields);
            store.AddItem(owner.Id, store.FolderOfType(owner.Id, FolderType.Calendar).Id, data);
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            store.AddBookingRequest(Hash(code), owner.Id, uid, email, title, data);
            Tell(owner, page, start, name, email, details, code);
            Count("from " + visitor);
            Count("for " + owner.Id);
            return null;
        }
    }

    private static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    /// <summary>A booking by the code in its link, with the appointment as it stands now.</summary>
    public (BookingRequest Request, User Owner, List<WbxmlNode> Fields, bool OnCalendar)? Booked(string code)
    {
        if (code.Length != 48 || store.BookingRequest(Hash(code)) is not { } request ||
            store.GetUser(request.UserId) is not { Enabled: true } owner) return null;
        var current = MeetingCalendar.Find(store, owner.Id, request.Uid)?.Fields;
        return (request, owner, current ?? PimData.Parse(request.Data), current is not null);
    }

    /// <summary>
    /// Sends the person who booked their invitation, first putting the appointment back on the calendar if it is
    /// no longer there. Returns what to tell the owner, and whether it was done.
    /// </summary>
    public (bool Done, string Message) SendInvite(string code)
    {
        lock (_gate)
        {
            if (Booked(code) is not var (request, owner, fields, onCalendar)) return (false, "That booking is not known.");
            if (MeetingCalendar.FromFields(fields, "REQUEST").End < DateTime.UtcNow) return (false, "That appointment is over.");
            if (DateTime.UtcNow.Ticks - request.Sent < TimeSpan.TicksPerMinute) return (false, "The invitation was sent a moment ago.");
            if (!onCalendar) store.AddItem(owner.Id, store.FolderOfType(owner.Id, FolderType.Calendar).Id, request.Data);

            // As when it was booked: nothing a stranger typed is sent back to the address they gave.
            var invite = fields.Where(f => f.Name is not ("Calendar:Subject" or "AirSyncBase:Body")).ToList();
            invite.Add(new WbxmlNode("Calendar:Subject", request.Title));
            PimForms.SetAttendees(invite, [request.Guest], owner);
            if (!meetings.Invite(owner, invite)) return (false, "The invitation could not be sent. The appointment is on your calendar.");
            store.BookingSent(Hash(code));
            return (true, $"An invitation is on its way to {request.Guest}. " +
                          (onCalendar ? "The appointment is on your calendar." : "The appointment was put back on your calendar."));
        }
    }

    private void Tell(User owner, BookingPage page, DateTime start, string name, string guest, string details, string code)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(start, Zone(page));
        var mail = new MimeMessage { Subject = $"New booking: {name}, {local.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)}" };
        mail.From.Add(new MailboxAddress("Booking page", owner.Email));
        mail.To.Add(new MailboxAddress(owner.DisplayName, owner.Email));
        var link = $"{DeviceSetup.BaseUrl(options)}/book-invite/{code}";
        mail.Headers.Add("X-RJLP-Booking", code);
        var html = $"<div style=\"font-family:Segoe UI,Arial,sans-serif\"><p>{PublicPage.E(details).Replace("\r\n", "<br>")}</p>" +
                   $"<p><a href=\"{PublicPage.E(link)}\" style=\"display:inline-block;background:#0f6cbd;color:#ffffff;padding:10px 18px;border-radius:6px;text-decoration:none;font-weight:600\">" +
                   $"Send calendar invite</a></p><p style=\"color:#666666;font-size:13px\">Emails {PublicPage.E(guest)} the invitation and makes sure the appointment is on your calendar.</p></div>";
        mail.Body = new Multipart("alternative")
        {
            new TextPart("plain") { Text = $"{details}\r\n\r\nSend the calendar invite to {guest}: {link}" },
            new TextPart("html") { Text = html }
        };
        using var raw = new MemoryStream();
        mail.WriteCrlf(raw);
        store.AddMessage(owner.Id, store.FolderOfType(owner.Id, FolderType.Inbox).Id, raw.ToArray());
    }
}
