using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

public sealed partial class MapiTests
{
    [Fact]
    public async Task AcceptingAnInvitationInOutlookDoesNotAddItTwice()
    {
        await using var server = await StartAsync();
        var alice = server.User("alice");
        var calendar = server.Store.FolderOfType(alice.Id, FolderType.Calendar);
        var at = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        const string uid = "review-2027@example.test";
        var invite = new Invite
        {
            Method = "REQUEST", Uid = uid, Subject = "Review", Start = at, End = at.AddHours(1), Organizer = "bob@example.test",
            Attendees = [new Attendee("alice@example.test", "Alice", "NEEDS-ACTION", true)]
        };
        server.App.Services.GetRequiredService<Delivery>().Route("bob@example.test", ["alice@example.test"],
            Meetings.Compose(server.User("bob"), ["alice@example.test"], "Review", "Come", invite), server.User("bob"));
        Assert.Single(server.Store.Items(alice.Id, calendar.Id));

        // Outlook writes the accepted appointment, with the identifier it took from the request.
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var meeting = new Guid("6ed8da90-450b-101b-98da-00aa003f1305");
        var (n, _) = await outlook.RunAsync(new MapiWriter().U8(0x56).U8(0).U8(0).U8(2).U16(1).U8(0).Guid(meeting).U32(0x23).ToArray(), logon);
        Answer(n, 0x56, 0);
        Assert.Equal(1, n.U16());
        var identifier = n.U16();
        var id = MeetingCalendar.GlobalObjectId(uid);
        var values = new MapiWriter().U16(2).U32((uint)(identifier << 16 | 0x0102)).U16(id.Length).Bytes(id)
            .U32(SubjectTag).Unicode("Review");
        await SaveNewAsync(outlook, logon, calendar.Id, values);

        var item = Assert.Single(server.Store.Items(alice.Id, calendar.Id));
        var stored = PimData.Parse(item.Data);
        Assert.Equal(uid, stored.Single(f => f.Name == "Calendar:UID").Value);
        Assert.Equal("bob@example.test", stored.Single(f => f.Name == "Calendar:OrganizerEmail").Value);
    }

    [Fact]
    public async Task OutlooksSynchronisationLogsAreNotKept()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var alice = server.User("alice").Id;
        var deleted = server.Store.FolderOfType(alice, FolderType.Deleted);
        var values = new MapiWriter().U16(2).U32(SubjectTag).Unicode("Synchronization Log:")
            .U32(0x1000001F).Unicode("Error synchronizing folder");
        await SaveNewAsync(outlook, logon, deleted.Id, values);
        Assert.Empty(server.Store.Messages(alice, deleted.Id));
        await SaveNewAsync(outlook, logon, deleted.Id, new MapiWriter().U16(1).U32(SubjectTag).Unicode("Lunch"));
        Assert.Single(server.Store.Messages(alice, deleted.Id));
    }

    // CreateMessage, SetProperties and SaveChangesMessage in a folder.
    private static async Task SaveNewAsync(Outlook outlook, uint logon, long folderId, MapiWriter values)
    {
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(MapiMailbox.FolderId(folderId)).U8(0)
            .U8(0x0A).U8(0).U8(1).U16(values.Length).Bytes(values.ToArray())
            .U8(0x0C).U8(0).U8(1).U8(1).U8(0)
            .ToArray(), logon, None);
        Answer(r, 0x06, 1);
        r.U8();
        Answer(r, 0x0A, 1);
        r.U16();
        Answer(r, 0x0C, 1);
    }
}
