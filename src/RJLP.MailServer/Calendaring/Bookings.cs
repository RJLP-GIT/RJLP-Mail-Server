using RJLP.MailServer.Mail;
using System.Globalization;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Calendaring;

/// <summary>A page where people outside pick a free time, which becomes an appointment with them invited.</summary>
public sealed class Bookings(MailStore store, Meetings meetings)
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
            PimForms.SetAttendees(fields, [email], owner);
            // The invitation carries only the owner's words: what a stranger types is never sent on to the address given.
            meetings.Invite(owner, fields);

            fields.RemoveAll(f => f.Name is "Calendar:Subject" or "AirSyncBase:Body");
            fields.Add(new WbxmlNode("Calendar:Subject", $"{page.Title}: {name}"));
            var details = $"Booked by {name} <{email}> from your booking page." + (note.Length > 0 ? "\r\n\r\n" + note : "");
            fields.Add(PimData.Body(details));
            store.AddItem(owner.Id, store.FolderOfType(owner.Id, FolderType.Calendar).Id, PimData.Serialize(fields));
            Tell(owner, page, start, name, details);
            Count("from " + visitor);
            Count("for " + owner.Id);
            return null;
        }
    }

    private void Tell(User owner, BookingPage page, DateTime start, string name, string details)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(start, Zone(page));
        var mail = new MimeMessage { Subject = $"New booking: {name}, {local.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)}" };
        mail.From.Add(new MailboxAddress("Booking page", owner.Email));
        mail.To.Add(new MailboxAddress(owner.DisplayName, owner.Email));
        mail.Body = new TextPart("plain") { Text = details };
        using var raw = new MemoryStream();
        mail.WriteCrlf(raw);
        store.AddMessage(owner.Id, store.FolderOfType(owner.Id, FolderType.Inbox).Id, raw.ToArray());
    }
}
