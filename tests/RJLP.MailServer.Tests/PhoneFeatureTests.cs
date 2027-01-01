using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RJLP.MailServer;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using static MailServerTests.Phone;

namespace MailServerTests;

/// <summary>Meetings, tasks and notes, automatic replies, certificates, ActiveSync 16 and database upgrades.</summary>
public sealed class PhoneFeatureTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private Phone _phone = null!;

    public async Task InitializeAsync() => await StartAsync();

    private async Task StartAsync(Action<ServerOptions>? configure = null)
    {
        _server = await TestServer.StartAsync(configure);
        _phone = new Phone(_server);
        await _phone.ProvisionAsync();
    }

    public async Task DisposeAsync()
    {
        _phone.Dispose();
        await _server.DisposeAsync();
    }

    private long Alice => _server.User("alice").Id;
    private long Bob => _server.User("bob").Id;
    private Delivery Delivery => _server.App.Services.GetRequiredService<Delivery>();
    private static string Stamp(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss'Z'");

    private static byte[] Invitation(string organizer, string uid)
    {
        var invite = new Invite
        {
            Method = "REQUEST", Uid = uid, Subject = "Planning", Organizer = organizer, OrganizerName = "Carol",
            Start = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc), End = new DateTime(2027, 3, 1, 11, 0, 0, DateTimeKind.Utc),
            Attendees = [new Attendee("alice@example.test", "alice", "NEEDS-ACTION")]
        };
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(organizer));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        message.Subject = "Planning";
        var calendar = new TextPart("calendar") { Text = ICalendar.Write(invite) };
        calendar.ContentType.Parameters["method"] = "REQUEST";
        message.Body = new Multipart("alternative") { new TextPart("plain") { Text = "Join us" }, calendar };
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task InvitationsReachTheCalendarAndCanBeAnswered()
    {
        Delivery.Route("carol@remote.test", ["alice@example.test"], Invitation("carol@remote.test", "meet-1"));
        var (item, _) = MeetingCalendar.Find(_server.Store, Alice, "meet-1")!.Value;

        var inbox = _server.Folder("alice", FolderType.Inbox);
        var key = (await _phone.SyncAsync("0", inbox))!.Str("AirSync:SyncKey")!;
        var mail = Commands((await _phone.SyncAsync(key, inbox))!, "AirSync:Add").Single();
        Assert.True(mail.Child("AirSync:ApplicationData")!.Has("Email:MeetingRequest"));

        var response = (await _phone.CallAsync(N("MeetingResponse:MeetingResponse", N("MeetingResponse:Request",
            N("MeetingResponse:UserResponse", 1), N("MeetingResponse:CollectionId", inbox),
            N("MeetingResponse:RequestId", mail.Str("AirSync:ServerId"))))))!;
        var result = response.Child("MeetingResponse:Result")!;
        Assert.Equal("1", result.Str("MeetingResponse:Status"));
        Assert.NotNull(result.Str("MeetingResponse:CalendarId"));
        var accepted = MeetingCalendar.Find(_server.Store, Alice, "meet-1")!.Value;
        Assert.Equal(item.Id, accepted.Item.Id);
        Assert.Equal("2", accepted.Fields.Single(f => f.Name == "Calendar:BusyStatus").Value);
    }

    [Fact]
    public void OnlyTheOrganizerCanCancelAMeeting()
    {
        Delivery.Route("carol@remote.test", ["alice@example.test"], Invitation("carol@remote.test", "meet-2"));
        var forged = System.Text.Encoding.UTF8.GetString(Invitation("mallory@remote.test", "meet-2"))
            .Replace("METHOD:REQUEST", "METHOD:CANCEL");
        Delivery.Route("mallory@remote.test", ["alice@example.test"], System.Text.Encoding.UTF8.GetBytes(forged));
        Assert.NotNull(MeetingCalendar.Find(_server.Store, Alice, "meet-2"));
    }

    [Fact]
    public async Task SyncsTasksAndNotes()
    {
        foreach (var (type, element, value) in new[]
                 {
                     (FolderType.Tasks, "Tasks:Subject", "Water plants"), (FolderType.Notes, "Notes:Subject", "Ideas")
                 })
        {
            var folder = _server.Folder("alice", type);
            var key = (await _phone.SyncAsync("0", folder))!.Str("AirSync:SyncKey")!;
            var added = (await _phone.SyncAsync(key, folder, N("AirSync:Commands", N("AirSync:Add",
                N("AirSync:ClientId", "n1"), N("AirSync:ApplicationData", N(element, value))))))!;
            Assert.Equal("1", added.Child("AirSync:Responses")!.Child("AirSync:Add")!.Str("AirSync:Status"));
            var stored = PimData(_server.Store.Items(Alice, folder).Single());
            Assert.Contains(stored, f => f.Name == element && f.Value == value);
        }
    }

    private static List<WbxmlNode> PimData(PimItem item) => RJLP.MailServer.Eas.PimData.Parse(item.Data);

    [Fact]
    public async Task HidesNotesFromVersion12()
    {
        _phone.Version = "12.1";
        var changes = (await _phone.FolderSyncAsync("0")).Child("FolderHierarchy:Changes")!.All("FolderHierarchy:Add").ToList();
        Assert.DoesNotContain(changes, f => f.Str("FolderHierarchy:DisplayName") == "Notes");
        Assert.Contains(changes, f => f.Str("FolderHierarchy:DisplayName") == "Tasks");
    }

    [Fact]
    public async Task RepliesAutomaticallyOnceWhileAway()
    {
        var set = (await _phone.CallAsync(N("Settings:Settings", N("Settings:Oof", N("Settings:Set", N("Settings:OofState", 1),
            N("Settings:OofMessage", N("Settings:AppliesToInternal"), N("Settings:Enabled", "1"),
                N("Settings:ReplyMessage", "Back on Monday"), N("Settings:BodyType", "Text")))))))!;
        Assert.Equal("1", set.Child("Settings:Oof")!.Str("Settings:Status"));

        var mail = TestServer.Message("Question", from: "bob@example.test");
        for (var i = 0; i < 2; i++) Delivery.Route("bob@example.test", ["alice@example.test"], mail, _server.User("bob"));
        var reply = _server.Store.Messages(Bob, _server.Folder("bob", FolderType.Inbox)).Single();
        Assert.StartsWith("Automatic reply:", reply.Subject);

        // People elsewhere are not told unless that is switched on.
        Delivery.Route("carol@remote.test", ["alice@example.test"], TestServer.Message("Hello"));
        Assert.Empty(_server.Store.QueueSummary());
    }

    [Fact]
    public async Task ResolvesAvailabilityAndCertificates()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=bob", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _server.Store.SetCertificate(Bob, certificate.RawData);
        var start = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        _server.Store.AddItem(Bob, _server.Folder("bob", FolderType.Calendar), RJLP.MailServer.Eas.PimData.Serialize(
        [
            new("Calendar:StartTime", Stamp(start)), new("Calendar:EndTime", Stamp(start.AddMinutes(30))),
            new("Calendar:BusyStatus", "2"), new("Calendar:Subject", "Private")
        ]));

        var response = (await _phone.CallAsync(N("ResolveRecipients:ResolveRecipients", N("ResolveRecipients:To", "bob@example.test"),
            N("ResolveRecipients:Options", N("ResolveRecipients:CertificateRetrieval", 2), N("ResolveRecipients:Availability",
                N("ResolveRecipients:StartTime", "2027-03-01T09:30:00.000Z"),
                N("ResolveRecipients:EndTime", "2027-03-01T11:00:00.000Z"))))))!;
        var recipient = response.Child("ResolveRecipients:Response")!.Child("ResolveRecipients:Recipient")!;
        Assert.Equal("020", recipient.Child("ResolveRecipients:Availability")!.Str("ResolveRecipients:MergedFreeBusy"));
        Assert.Equal(Convert.ToBase64String(certificate.RawData),
            recipient.Child("ResolveRecipients:Certificates")!.Str("ResolveRecipients:Certificate"));
    }

    [Fact]
    public async Task Version16IsNotOfferedOnceSwitchedOff()
    {
        await DisposeAsync();
        await StartAsync(o => o.Eas.Version16 = false);
        _phone.Version = "16.1";
        var folderSync = N("FolderHierarchy:FolderSync", N("FolderHierarchy:SyncKey", "0"));
        Assert.False((await _phone.RawAsync("FolderSync", Wbxml(folderSync))).IsSuccessStatusCode);

        await DisposeAsync();
        await StartAsync(o => o.Eas.Version16 = true);
        _phone.Version = "16.1";
        await _phone.ProvisionAsync();

        // An event with a guest: the server, not the phone, sends the invitation.
        var calendar = _server.Folder("alice", FolderType.Calendar);
        var key = (await _phone.SyncAsync("0", calendar))!.Str("AirSync:SyncKey")!;
        var added = (await _phone.SyncAsync(key, calendar, N("AirSync:Commands", N("AirSync:Add", N("AirSync:ClientId", "e1"),
            N("AirSync:ApplicationData", N("Calendar:StartTime", "20270301T100000Z"), N("Calendar:EndTime", "20270301T110000Z"),
                N("Calendar:Subject", "Lunch"), N("AirSyncBase:Location", N("AirSyncBase:DisplayName", "Cafe")),
                N("Calendar:Attendees", N("Calendar:Attendee", N("Calendar:Email", "bob@example.test"),
                    N("Calendar:Name", "bob"), N("Calendar:AttendeeType", 1))))))))!;
        Assert.Equal("1", added.Child("AirSync:Responses")!.Child("AirSync:Add")!.Str("AirSync:Status"));
        Assert.Contains(PimData(_server.Store.Items(Alice, calendar).Single()), f => f.Name == "Calendar:Location" && f.Value == "Cafe");
        var invitation = _server.Store.Messages(Bob, _server.Folder("bob", FolderType.Inbox)).Single();
        Assert.Equal("Lunch", invitation.Subject);
        Assert.Single(_server.Store.Items(Bob, _server.Folder("bob", FolderType.Calendar)));

        // A draft composed on the phone and sent through Sync.
        var drafts = _server.Folder("alice", FolderType.Drafts);
        key = (await _phone.SyncAsync("0", drafts))!.Str("AirSync:SyncKey")!;
        var send = N("AirSync:ApplicationData", N("Email:To", "bob@example.test"), N("Email:Subject", "From a draft"),
            N("AirSyncBase:Body", N("AirSyncBase:Type", 1), N("AirSyncBase:Data", "Hi")), N("Email2:Send"));
        await _phone.SyncAsync(key, drafts, N("AirSync:Commands", N("AirSync:Add", N("AirSync:ClientId", "d1"), send)));
        Assert.Empty(_server.Store.Messages(Alice, drafts));
        Assert.Contains(_server.Store.Messages(Bob, _server.Folder("bob", FolderType.Inbox)), m => m.Subject == "From a draft");
    }

    [Fact]
    public void UpgradesAnOlderDatabase()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("eas-upgrade-").FullName, "mail.db");
        try
        {
            long user, inbox, first;
            using (var store = new MailStore(file))
            {
                user = store.CreateUser("old@example.test", "old", "x").Id;
                inbox = store.FolderOfType(user, FolderType.Inbox).Id;
                first = store.AddMessage(user, inbox, TestServer.Message("Kept"));
            }
            using (var db = new SqliteDb(file))
                db.Script("""
                    DROP TRIGGER messages_uid_new; DROP TRIGGER messages_uid_moved; DROP TRIGGER messages_modseq_changed;
                    ALTER TABLE messages DROP COLUMN uid; ALTER TABLE folders DROP COLUMN uidnext;
                    ALTER TABLE users DROP COLUMN web_secret;
                    """);
            using (var store = new MailStore(file))
            {
                store.AddMessage(user, inbox, TestServer.Message("New"));
                Assert.Equal([first, first + 1], store.ImapMessages(user, inbox).Select(m => m.Uid));
                Assert.Equal(first + 2, store.UidNext(inbox));
            }
        }
        finally { Directory.Delete(Path.GetDirectoryName(file)!, recursive: true); }
    }
}
