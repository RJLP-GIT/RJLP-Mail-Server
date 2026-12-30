using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Meeting messages that arrived by mail, described the way Outlook expects (MS-OXOCAL 2.2.5 to 2.2.8), so that
/// an invitation has Accept and Decline and an answer is tallied.
/// </summary>
public static class MapiMeeting
{
    public static void Apply(PropertyBag bag, MapiMailbox mailbox, MimeMessage mime, Invite invite)
    {
        var from = mime.From.Mailboxes.FirstOrDefault()?.Address ?? "";
        var answer = invite.Attendees.FirstOrDefault(a => a.Email.Equals(from, StringComparison.OrdinalIgnoreCase))?.Status;
        var type = invite.Method switch
        {
            "REQUEST" => "IPM.Schedule.Meeting.Request",
            "CANCEL" => "IPM.Schedule.Meeting.Canceled",
            "REPLY" => answer switch
            {
                "ACCEPTED" => "IPM.Schedule.Meeting.Resp.Pos",
                "DECLINED" => "IPM.Schedule.Meeting.Resp.Neg",
                "TENTATIVE" => "IPM.Schedule.Meeting.Resp.Tent",
                _ => null
            },
            _ => null
        };
        if (type is null || invite.Uid.Length == 0) return;

        // The appointment the message is about, in the properties an appointment would have.
        var appointment = new PropertyBag();
        var item = new PimItem(0, mailbox.User.Id, 0, PimData.Serialize(MeetingCalendar.Fields(invite)), 1);
        MapiItem.Fill(appointment, mailbox, FolderKind.Calendar, item, []);
        foreach (var id in appointment.Ids)
            if (id >= 0x8000 || id is 0x0060 or 0x0061) bag[id] = appointment.Get(id);
        void Named(Guid set, uint lid, object value) => bag[mailbox.Named(set, lid)] = value;

        // What the calendar already says about it: the server adds an invitation when it arrives.
        var existing = MeetingCalendar.Find(mailbox.Store, mailbox.User.Id, invite.Uid);
        var response = existing?.Fields.FirstOrDefault(f => f.Name == "Calendar:ResponseType")?.Value;
        Named(PropSet.Appointment, 0x8218, response switch { "3" => 3, "2" => 2, "4" => 4, _ => 5 });
        Named(PropSet.Appointment, 0x8217, invite.Method == "CANCEL" ? 7 : 3); // a meeting, received, perhaps cancelled
        Named(PropSet.Appointment, 0x8205, invite.Method == "CANCEL" ? 0 : 1);
        Named(PropSet.Appointment, 0x8224, 2); // the organizer is busy then
        Named(PropSet.Meeting, 0x0024, "IPM.Appointment");
        Named(PropSet.Meeting, 0x0026, 1); // the first request
        Named(PropSet.Meeting, 0x001A, mime.Date == default ? DateTime.UtcNow : mime.Date.UtcDateTime);

        bag[Pid.MessageClass] = type;
        if (invite.Method == "REQUEST")
        {
            bag[0x0063] = true; // an answer is wanted
            bag[0x0C17] = true;
        }
        var name = invite.OrganizerName.Length > 0 ? invite.OrganizerName : invite.Organizer;
        if (invite.Method != "REPLY" && invite.Organizer.Length > 0)
        {
            bag[Pid.SentRepresentingName] = name;
            bag[Pid.SentRepresentingEmail] = invite.Organizer;
            bag[Pid.SentRepresentingSmtp] = invite.Organizer;
        }
    }
}
