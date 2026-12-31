using System.Globalization;

namespace RJLP.MailServer.Storage;

/// <summary>
/// The time zone of each mailbox, and the one for those that have none. Booking pages, reminders and the times
/// written into mail from the server go by it. With neither set, things stay as they were: a booking page keeps
/// the zone it was made in and mail says UTC.
/// </summary>
public sealed partial class MailStore
{
    /// <summary>The zone for mailboxes without their own; empty when none is set.</summary>
    public string DefaultTimeZone() => GetMeta("timezone") ?? "";

    /// <summary>Sets the zone for mailboxes without their own; empty for none.</summary>
    public void SetDefaultTimeZone(string zone) => SetMeta("timezone", zone);

    /// <summary>A mailbox's own zone; empty when it follows the default.</summary>
    public string OwnTimeZone(long userId) =>
        _db.Query("SELECT time_zone FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() ?? "";

    /// <summary>Gives a mailbox its own zone; empty to follow the default.</summary>
    public void SetTimeZone(long userId, string zone) => _db.Execute("UPDATE users SET time_zone=? WHERE id=?", zone, userId);

    /// <summary>The zone chosen for a mailbox, by itself or by default; empty when neither was chosen.</summary>
    public string ChosenTimeZone(long userId) => OwnTimeZone(userId) is { Length: > 0 } own ? own : DefaultTimeZone();

    /// <summary>A moment (UTC) written out for a mailbox, with the zone it is in.</summary>
    public string LocalTime(long userId, DateTime utc)
    {
        const string form = "d MMMM yyyy 'at' HH:mm";
        var id = ChosenTimeZone(userId);
        return id.Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            ? $"{TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString(form, CultureInfo.InvariantCulture)} ({id})"
            : $"{utc.ToString(form, CultureInfo.InvariantCulture)} UTC";
    }
}
