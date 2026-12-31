using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Calendaring;

/// <summary>A room's or piece of equipment's answer to an invitation: the organizer and whether it was booked.</summary>
public sealed record Booking(string Organizer, byte[] Reply, bool Accepted);

/// <summary>
/// A mailbox marked as a room or equipment books itself. It accepts an invitation from someone signed in to this
/// server if it is free, and declines it otherwise. Mail from outside is never trusted to book anything.
/// </summary>
public static class ResourceBooking
{
    private static readonly Lock Gate = new(); // two invitations for one time must not both find the room free

    /// <summary>Applies an invitation or cancellation. Returns the reply to send, if one is due.</summary>
    public static Booking? Handle(MailStore store, User resource, MimeMessage mime, User? authenticated)
    {
        if (MeetingCalendar.Read(mime) is not { } invite || invite.Method is not ("REQUEST" or "CANCEL")) return null;
        var from = mime.From.Mailboxes.FirstOrDefault()?.Address ?? "";
        var organizer = store.FindRecipient(invite.Organizer);
        // The organizer must be a mailbox here, and the one writing.
        var trusted = authenticated is not null && organizer is not null && organizer.Id != resource.Id &&
                      store.FindRecipient(from)?.Id == organizer.Id;
        lock (Gate)
        {
            var existing = MeetingCalendar.Find(store, resource.Id, invite.Uid);
            var theirs = existing is { } found && trusted &&
                         store.FindRecipient(found.Fields.FirstOrDefault(f => f.Name == "Calendar:OrganizerEmail")?.Value ?? "")?.Id == organizer!.Id;
            if (invite.Method == "CANCEL")
            {
                if (theirs) store.DeleteItem(resource.Id, existing!.Value.Item.Id);
                return null;
            }
            // Someone else's booking is never touched.
            if (existing is not null && !theirs) return trusted ? Answer(resource, invite, organizer!.Email, false, "That meeting is already booked by someone else.") : null;
            if (!trusted)
                return organizer is not null ? null // a claim to be a colleague that cannot be proved gets no answer
                    : invite.Organizer.Contains('@') && invite.Organizer.Equals(from, StringComparison.OrdinalIgnoreCase)
                        ? Answer(resource, invite, invite.Organizer, false, "Only people with a mailbox on this server can book it.") : null;

            var fields = MeetingCalendar.Fields(invite);
            var clash = Conflict(store, resource.Id, fields, existing?.Item.Id);
            if (clash is { } busy)
            {
                // A booking moved onto a taken time gives up its old one, which the organizer no longer wants.
                if (existing is { } old) store.DeleteItem(resource.Id, old.Item.Id);
                return Answer(resource, invite, organizer!.Email, false, $"It is already booked from {store.LocalTime(organizer.Id, busy)}.");
            }
            fields.RemoveAll(f => f.Name is "Calendar:BusyStatus" or "Calendar:ResponseType" or "Calendar:Reminder");
            fields.Add(new WbxmlNode("Calendar:BusyStatus", 2));
            fields.Add(new WbxmlNode("Calendar:ResponseType", 3));
            var data = PimData.Serialize(fields);
            if (existing is { } booked) store.UpdateItem(resource.Id, booked.Item.Id, data);
            else store.AddItem(resource.Id, store.FolderOfType(resource.Id, FolderType.Calendar).Id, data);
            return Answer(resource, invite, organizer!.Email, true, "It is booked for you.");
        }
    }

    // The start of the first existing booking the new one would overlap, looking a year ahead.
    private static DateTime? Conflict(MailStore store, long resourceId, List<WbxmlNode> wanted, long? except)
    {
        var from = DateTime.UtcNow.AddDays(-1);
        var to = from.AddDays(366);
        var asked = Recurrence.Occurrences(wanted, from, to).ToList();
        if (asked.Count == 0) return null;
        var taken = store.Folders(resourceId).Where(f => FolderType.KindOf(f.Type) == FolderKind.Calendar)
            .SelectMany(f => store.Items(resourceId, f.Id)).Where(i => i.Id != except)
            .SelectMany(i => Recurrence.Occurrences(PimData.Parse(i.Data), from, to)).Where(o => o.Busy != 0)
            .OrderBy(o => o.Start).ToList();
        foreach (var booked in taken)
            if (asked.Any(a => a.Start < booked.End && booked.Start < a.End)) return booked.Start;
        return null;
    }

    private static Booking Answer(User resource, Invite invite, string organizer, bool accepted, string why)
    {
        var reply = invite with
        {
            Method = "REPLY", Attendees = [new Attendee(resource.Email, resource.DisplayName, accepted ? "ACCEPTED" : "DECLINED")]
        };
        var raw = Meetings.Compose(resource, [organizer], $"{(accepted ? "Accepted" : "Declined")}: {invite.Subject}",
            $"{resource.DisplayName}: {why}\r\n", reply);
        return new Booking(organizer, raw, accepted);
    }
}
