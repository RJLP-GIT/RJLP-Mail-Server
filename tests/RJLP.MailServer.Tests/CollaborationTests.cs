using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using static MailServerTests.Phone;

namespace MailServerTests;

/// <summary>Contacts, calendars, shared mailboxes and distribution lists.</summary>
public sealed class CollaborationTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private Phone _phone = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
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
    private static string Key(WbxmlNode c) => c.Str("AirSync:SyncKey")!;
    private static WbxmlNode Data(WbxmlNode command) => command.Child("AirSync:ApplicationData")!;

    private async Task<WbxmlNode> StartAsync(long folder, params string[]? supported)
    {
        var request = SyncRequest("0", folder);
        if (supported is not null)
            request.Child("AirSync:Collections")!.Child("AirSync:Collection")!
                .Add(N("AirSync:Supported", supported.Select(s => N(s)).ToList()));
        var first = (await _phone.CallAsync(request))!.Child("AirSync:Collections")!.Child("AirSync:Collection")!;
        return (await _phone.SyncAsync(Key(first), folder))!;
    }

    private static WbxmlNode AddContact(string clientId, params WbxmlNode[] fields) => N("AirSync:Commands",
        N("AirSync:Add", N("AirSync:ClientId", clientId), N("AirSync:ApplicationData", fields.ToList())));

    [Fact]
    public async Task SyncsContactsBothWaysWithoutDuplicatingRetries()
    {
        var folder = _server.Folder("alice", FolderType.Contacts);
        var synced = await StartAsync(folder);
        var add = AddContact("7", N("Contacts:FirstName", "Grace"), N("Contacts:LastName", "Hopper"), N("Contacts:Email1Address", "grace@navy.test"));
        var added = (await _phone.SyncAsync(Key(synced), folder, add))!;
        var serverId = added.Child("AirSync:Responses")!.Child("AirSync:Add")!.Str("AirSync:ServerId")!;

        // The response was lost: the phone sends the same request again and must get the same item.
        var again = (await _phone.SyncAsync(Key(synced), folder,
            AddContact("7", N("Contacts:FirstName", "Grace"), N("Contacts:LastName", "Hopper"))))!;
        Assert.Equal(serverId, again.Child("AirSync:Responses")!.Child("AirSync:Add")!.Str("AirSync:ServerId"));
        var item = Assert.Single(_server.Store.Items(Alice, folder));
        Assert.Empty(Commands(again, "AirSync:Add"));

        // An edit made in the web interface reaches the phone.
        var form = PimForms.ReadContact(PimData.Parse(item.Data)) with { Mobile = "555-0100" };
        _server.Store.UpdateItem(Alice, item.Id, PimData.Serialize(PimForms.WriteContact(form, PimData.Parse(item.Data))));
        var update = (await _phone.SyncAsync(Key(again), folder))!;
        Assert.Equal("555-0100", Data(Commands(update, "AirSync:Change").Single()).Str("Contacts:MobilePhoneNumber"));

        await _phone.SyncAsync(Key(update), folder, N("AirSync:Commands", N("AirSync:Delete", N("AirSync:ServerId", serverId))));
        Assert.Empty(_server.Store.Items(Alice, folder));
    }

    [Theory]
    [InlineData(null, false)]                          // no Supported list: omitted fields are deleted
    [InlineData("", true)]                             // empty list: omitted fields are kept
    [InlineData("Contacts:JobTitle", false)]           // listed field: deleted when omitted
    [InlineData("Contacts:FirstName", true)]           // unlisted field: kept
    public async Task AppliesGhostingRules(string? supported, bool jobKept)
    {
        var folder = _server.Folder("alice", FolderType.Contacts);
        var synced = await StartAsync(folder, supported is null ? null : supported.Length == 0 ? [] : [supported]);
        var added = (await _phone.SyncAsync(Key(synced), folder,
            AddContact("1", N("Contacts:FirstName", "Ada"), N("Contacts:JobTitle", "Analyst"))))!;
        var serverId = added.Child("AirSync:Responses")!.Child("AirSync:Add")!.Str("AirSync:ServerId")!;

        await _phone.SyncAsync(Key(added), folder, N("AirSync:Commands", N("AirSync:Change", N("AirSync:ServerId", serverId),
            N("AirSync:ApplicationData", N("Contacts:FirstName", "Augusta")))));
        var fields = PimData.Parse(_server.Store.Items(Alice, folder).Single().Data);
        Assert.Equal("Augusta", PimForms.ReadContact(fields).FirstName);
        Assert.Equal(jobKept, PimForms.ReadContact(fields).JobTitle == "Analyst");
    }

    [Fact]
    public async Task DeliversWebEventsWithTimeZoneAndRecurrence()
    {
        var folder = _server.Folder("alice", FolderType.Calendar);
        var form = new EventForm("Standup", "Room 1", new DateTime(2027, 3, 1, 14, 0, 0, DateTimeKind.Utc),
            new DateTime(2027, 3, 1, 14, 30, 0, DateTimeKind.Utc), false, "America/New_York", 10, "weekly", "Bring notes");
        _server.Store.AddItem(Alice, folder, PimData.Serialize(PimForms.WriteEvent(form, [])));

        var synced = await StartAsync(folder);
        var data = Data(Commands(synced, "AirSync:Add").Single());
        Assert.Equal("Standup", data.Str("Calendar:Subject"));
        Assert.Equal("20270301T140000Z", data.Str("Calendar:StartTime"));
        Assert.Equal("2", data.Child("Calendar:Recurrence")!.Str("Calendar:DayOfWeek")); // Monday
        Assert.Equal("Bring notes", data.Child("AirSyncBase:Body")!.Str("AirSyncBase:Data"));

        // New York: UTC-5, daylight time from the second Sunday of March to the first Sunday of November.
        var zone = Convert.FromBase64String(data.Str("Calendar:Timezone")!);
        Assert.Equal(172, zone.Length);
        Assert.Equal(300, BitConverter.ToInt32(zone, 0));
        Assert.Equal((11, 1, 2), (BitConverter.ToUInt16(zone, 70), BitConverter.ToUInt16(zone, 74), BitConverter.ToUInt16(zone, 76)));
        Assert.Equal((3, 2, 2), (BitConverter.ToUInt16(zone, 154), BitConverter.ToUInt16(zone, 158), BitConverter.ToUInt16(zone, 160)));
        Assert.Equal(-60, BitConverter.ToInt32(zone, 168));
    }

    [Fact]
    public void WebEditsKeepWhatTheFormDoesNotShow()
    {
        List<WbxmlNode> fromPhone =
        [
            new("Calendar:Subject", "Review"), new("Calendar:StartTime", "20270105T100000Z"), new("Calendar:EndTime", "20270105T110000Z"),
            new("Calendar:UID", "PHONE-UID"),
            new("Calendar:Attendees", new WbxmlNode("Calendar:Attendee", new WbxmlNode("Calendar:Email", "x@example.test"))),
            new("Calendar:Recurrence", new WbxmlNode("Calendar:Type", "1"), new WbxmlNode("Calendar:Interval", "2"),
                new WbxmlNode("Calendar:DayOfWeek", "42"))
        ];
        var form = PimForms.ReadEvent(fromPhone);
        Assert.Equal("custom", form.Repeat);
        var saved = PimForms.WriteEvent(form with { Subject = "Renamed" }, fromPhone);
        Assert.Equal("PHONE-UID", saved.Single(n => n.Name == "Calendar:UID").Value);
        Assert.Single(saved, n => n.Name == "Calendar:Attendees");
        Assert.Equal("42", saved.Single(n => n.Name == "Calendar:Recurrence").Str("Calendar:DayOfWeek"));
    }

    [Fact]
    public async Task SharesMailboxReadOnlyThenReadWrite()
    {
        _server.Deliver("bob", TestServer.Message("For the team", to: "bob@example.test"));
        var bobInbox = _server.Folder("bob", FolderType.Inbox);
        _server.Store.SaveShare(Bob, Alice, null, Access.Read, Access.None, Access.None, false);

        var hierarchy = await _phone.FolderSyncAsync("0");
        var shared = hierarchy.Child("FolderHierarchy:Changes")!.All("FolderHierarchy:Add")
            .Single(f => f.Str("FolderHierarchy:ServerId") == bobInbox.ToString());
        Assert.Equal("Inbox (bob)", shared.Str("FolderHierarchy:DisplayName"));
        Assert.Equal("12", shared.Str("FolderHierarchy:Type"));

        var synced = await StartAsync(bobInbox);
        var serverId = Commands(synced, "AirSync:Add").Single().Str("AirSync:ServerId")!;

        // Read only: the deletion is refused and the message comes back.
        var refused = (await _phone.SyncAsync(Key(synced), bobInbox,
            N("AirSync:Commands", N("AirSync:Delete", N("AirSync:ServerId", serverId)))))!;
        Assert.Equal("7", refused.Child("AirSync:Responses")!.Child("AirSync:Delete")!.Str("AirSync:Status"));
        Assert.Equal(serverId, Commands(refused, "AirSync:Add").Single().Str("AirSync:ServerId"));
        Assert.Single(_server.Store.Messages(Bob, bobInbox));

        _server.Store.SaveShare(Bob, Alice, null, Access.Write, Access.None, Access.None, false);
        await _phone.SyncAsync(Key(refused), bobInbox, N("AirSync:Commands", N("AirSync:Delete", N("AirSync:ServerId", serverId))));
        Assert.Empty(_server.Store.Messages(Bob, bobInbox));
        Assert.Single(_server.Store.Messages(Bob, _server.Folder("bob", FolderType.Deleted))); // goes to the owner's bin

        // Revoked: the folder is gone.
        _server.Store.SaveShare(Bob, Alice, null, Access.None, Access.None, Access.None, false);
        Assert.Equal("8", (await _phone.SyncAsync("0", bobInbox))!.Str("AirSync:Status"));
    }

    [Fact]
    public async Task SendAsNeedsPermission()
    {
        async Task<string> SendAsBob(string clientId)
        {
            var mime = TestServer.Message(clientId, from: "bob@example.test", to: "bob@example.test");
            await _phone.CallAsync(N("ComposeMail:SendMail", N("ComposeMail:ClientId", clientId), N("ComposeMail:Mime", mime)));
            return _server.Store.Messages(Bob, _server.Folder("bob", FolderType.Inbox)).Single(m => m.Subject == clientId).From;
        }
        Assert.Contains("alice@", await SendAsBob("without"));
        _server.Store.SaveShare(Bob, Alice, null, Access.None, Access.None, Access.None, true);
        Assert.Contains("bob@", await SendAsBob("with"));
    }

    [Fact]
    public void GroupSharingFollowsMembership()
    {
        var group = _server.Store.SaveGroup(0, "Team", null, PostPolicy.SignedIn, ["alice@example.test"]);
        _server.Store.SaveShare(Bob, null, group, Access.None, Access.Write, Access.None, false);
        var calendar = _server.Folder("bob", FolderType.Calendar);
        Assert.True(_server.Store.FindFolder(Alice, calendar)!.CanWrite);
        Assert.Null(_server.Store.FindFolder(Alice, _server.Folder("bob", FolderType.Inbox)));
        _server.Store.SaveGroup(group, "Team", null, PostPolicy.SignedIn, []);
        Assert.Null(_server.Store.FindFolder(Alice, calendar));
    }

    private async Task SendAsync(string to, bool signedIn, string from = "carol@remote.test")
    {
        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", signedIn ? _server.Smtp.SubmissionPort : _server.Smtp.Port, SecureSocketOptions.StartTls);
        if (signedIn) await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        await client.SendAsync(MimeMessage.Load(new MemoryStream(TestServer.Message("List", from: signedIn ? "alice@example.test" : from, to: to))));
    }

    private int Inbox(string user) => _server.Store.Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox)).Count;

    [Fact]
    public async Task ExpandsNestedDistributionListsOnce()
    {
        _server.Store.SaveGroup(0, "Inner", "inner@example.test", PostPolicy.Anyone, ["bob@example.test", "outer@example.test"]);
        _server.Store.SaveGroup(0, "Outer", "outer@example.test", PostPolicy.Anyone,
            ["alice@example.test", "bob@example.test", "inner@example.test", "friend@elsewhere.test"]);
        await SendAsync("outer@example.test", signedIn: false);
        Assert.Equal(1, Inbox("alice"));
        Assert.Equal(1, Inbox("bob"));
        var queued = Assert.Single(_server.Store.QueueSummary());
        Assert.Equal(("postmaster@example.test", "friend@elsewhere.test"), (queued.Sender, queued.Recipient));

        // The outside member forwards it straight back: the loop marker stops it.
        var raw = _server.Store.DueQueue(1).Single().Raw;
        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", _server.Smtp.Port, SecureSocketOptions.StartTls);
        await client.SendAsync(MimeMessage.Load(new MemoryStream(raw)), new MailboxAddress("", "friend@elsewhere.test"),
            [new MailboxAddress("", "outer@example.test")]);
        Assert.Equal(1, Inbox("alice"));
    }

    [Fact]
    public async Task RestrictedListsRejectUnauthenticatedSendersEvenWithAForgedAddress()
    {
        _server.Store.SaveGroup(0, "Staff", "staff@example.test", PostPolicy.Members, ["alice@example.test", "bob@example.test"]);
        await Assert.ThrowsAsync<SmtpCommandException>(() => SendAsync("staff@example.test", false, from: "alice@example.test"));
        await SendAsync("staff@example.test", signedIn: true);
        Assert.Equal(1, Inbox("bob"));
    }

    [Fact]
    public void AddressesAreUniqueAcrossMailboxesAndLists()
    {
        _server.Store.SaveGroup(0, "Sales", "sales@example.test", PostPolicy.Anyone, []);
        Assert.Throws<ArgumentException>(() => _server.Store.AddAlias("sales@example.test", Alice));
        Assert.Throws<ArgumentException>(() => _server.Store.SaveGroup(0, "Other", "bob@example.test", PostPolicy.Anyone, []));
    }
}
