using System.Net;
using System.Text;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using static MailServerTests.Phone;

namespace MailServerTests;

public sealed class EasTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private Phone _phone = null!;
    private long Inbox => _server.Folder("alice", FolderType.Inbox);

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

    private static string Subject(WbxmlNode add) => add.Child("AirSync:ApplicationData")!.Str("Email:Subject")!;
    private static string Id(WbxmlNode command) => command.Str("AirSync:ServerId")!;
    private static string Key(WbxmlNode collection) => collection.Str("AirSync:SyncKey")!;

    /// <summary>Does the initial sync and downloads everything in the folder.</summary>
    private async Task<WbxmlNode> InitialSyncAsync(long folder)
    {
        var first = (await _phone.SyncAsync("0", folder))!;
        Assert.Equal("1", first.Str("AirSync:Status"));
        return (await _phone.SyncAsync(Key(first), folder))!;
    }

    [Fact]
    public async Task OptionsAdvertisesVersions()
    {
        var response = await _phone.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/Microsoft-Server-ActiveSync"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("12.1,14.0,14.1,16.0,16.1", response.Headers.GetValues("MS-ASProtocolVersions").Single());
    }

    [Fact]
    public async Task RejectsWrongPasswordAndThenLocksOut()
    {
        using var intruder = new Phone(_server, password: "wrong password");
        HttpStatusCode status = default;
        for (var i = 0; i < _server.Options.Security.MaxAuthFailures + 1; i++)
            status = (await intruder.RawAsync("FolderSync", null)).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, status);
    }

    [Fact]
    public async Task RequiresProvisioning()
    {
        using var other = new Phone(_server, deviceId: "PHONE2");
        var response = await other.RawAsync("FolderSync",
            Wbxml(N("FolderHierarchy:FolderSync", N("FolderHierarchy:SyncKey", "0"))));
        Assert.Equal(449, (int)response.StatusCode);
    }

    [Fact]
    public async Task RemoteWipeBlocksTheDevice()
    {
        _server.Store.SetWipe(_server.User("alice").Id, _phone.DeviceId, true);
        Assert.Equal(449, (int)(await _phone.RawAsync("Sync", null)).StatusCode);
        var response = (await _phone.CallAsync(N("Provision:Provision")))!;
        Assert.True(response.Has("Provision:RemoteWipe"));
        await _phone.CallAsync(N("Provision:Provision", N("Provision:RemoteWipe", N("Provision:Status", "1"))));
        Assert.Equal(449, (int)(await _phone.RawAsync("Sync", null)).StatusCode);
    }

    [Fact]
    public async Task SyncsFolderHierarchyAndItsChanges()
    {
        var first = await _phone.FolderSyncAsync("0");
        var added = first.Child("FolderHierarchy:Changes")!.All("FolderHierarchy:Add").ToList();
        Assert.Contains(added, f => f.Str("FolderHierarchy:DisplayName") == "Inbox" && f.Str("FolderHierarchy:Type") == "2");
        Assert.Equal(10, added.Count); // with Tasks and Notes

        var created = (await _phone.CallAsync(N("FolderHierarchy:FolderCreate",
            N("FolderHierarchy:SyncKey", "1"), N("FolderHierarchy:ParentId", "0"),
            N("FolderHierarchy:DisplayName", "Projects"), N("FolderHierarchy:Type", "12"))))!;
        Assert.Equal("1", created.Str("FolderHierarchy:Status"));
        var id = long.Parse(created.Str("FolderHierarchy:ServerId")!);

        // The phone's own change is not echoed, but another one is reported.
        var unchanged = await _phone.FolderSyncAsync("2");
        Assert.Equal("0", unchanged.Child("FolderHierarchy:Changes")!.Str("FolderHierarchy:Count"));
        _server.Store.UpdateFolder(_server.User("alice").Id, id, 0, "Renamed");
        var renamed = await _phone.FolderSyncAsync("2");
        Assert.Equal("Renamed", renamed.Child("FolderHierarchy:Changes")!.Child("FolderHierarchy:Update")!.Str("FolderHierarchy:DisplayName"));

        var system = (await _phone.CallAsync(N("FolderHierarchy:FolderDelete",
            N("FolderHierarchy:SyncKey", "3"), N("FolderHierarchy:ServerId", Inbox))))!;
        Assert.Equal("3", system.Str("FolderHierarchy:Status"));
    }

    [Fact]
    public async Task DownloadsNewMailInWindows()
    {
        foreach (var i in Enumerable.Range(1, 5)) _server.Deliver("alice", TestServer.Message($"Message {i}"));
        var first = (await _phone.SyncAsync("0", Inbox))!;
        var seen = new List<string>();
        var key = Key(first);
        WbxmlNode batch;
        do
        {
            batch = (await _phone.SyncAsync(key, Inbox, window: 2))!;
            seen.AddRange(Commands(batch, "AirSync:Add").Select(Subject));
            key = Key(batch);
        } while (batch.Has("AirSync:MoreAvailable"));
        Assert.Equal(5, seen.Distinct().Count());
    }

    [Fact]
    public async Task ResendingASyncKeyRepeatsTheResponseAndUnknownKeysAreRejected()
    {
        _server.Deliver("alice", TestServer.Message("Once"));
        var first = (await _phone.SyncAsync("0", Inbox))!;
        var lost = (await _phone.SyncAsync("1", Inbox))!;
        var retry = (await _phone.SyncAsync("1", Inbox))!;
        Assert.Equal(Id(Commands(lost, "AirSync:Add").Single()), Id(Commands(retry, "AirSync:Add").Single()));
        Assert.Equal("3", (await _phone.SyncAsync("99", Inbox))!.Str("AirSync:Status"));
    }

    [Fact]
    public async Task AppliesPhoneChangesWithoutEchoingThem()
    {
        _server.Deliver("alice", TestServer.Message("Read me"));
        var synced = await InitialSyncAsync(Inbox);
        var serverId = Id(Commands(synced, "AirSync:Add").Single());

        var changed = (await _phone.SyncAsync(Key(synced), Inbox, N("AirSync:Commands",
            N("AirSync:Change", N("AirSync:ServerId", serverId), N("AirSync:ApplicationData", N("Email:Read", "1"))))))!;
        Assert.Empty(Commands(changed, "AirSync:Change"));
        var message = _server.Store.Messages(_server.User("alice").Id, Inbox).Single();
        Assert.True(message.Read);

        _server.Store.SetRead(_server.User("alice").Id, message.Id, false);
        var update = (await _phone.SyncAsync(Key(changed), Inbox))!;
        Assert.Equal("0", Commands(update, "AirSync:Change").Single().Child("AirSync:ApplicationData")!.Str("Email:Read"));

        await _phone.SyncAsync(Key(update), Inbox, N("AirSync:Commands", N("AirSync:Delete", N("AirSync:ServerId", serverId))));
        Assert.Empty(_server.Store.Messages(_server.User("alice").Id, Inbox));
        Assert.Single(_server.Store.Messages(_server.User("alice").Id, _server.Folder("alice", FolderType.Deleted)));
    }

    [Fact]
    public async Task CannotReachAnotherUsersMail()
    {
        _server.Deliver("bob", TestServer.Message("Private", to: "bob@example.test", attachment: [1, 2, 3]));
        var bobInbox = _server.Folder("bob", FolderType.Inbox);
        var message = _server.Store.Messages(_server.User("bob").Id, bobInbox).Single();

        Assert.Equal("8", (await _phone.SyncAsync("0", bobInbox))!.Str("AirSync:Status"));
        var fetch = (await _phone.CallAsync(N("ItemOperations:ItemOperations",
            N("ItemOperations:Fetch", N("ItemOperations:Store", "Mailbox"),
                N("AirSyncBase:FileReference", $"{message.Id}:0")))))!;
        Assert.NotEqual("1", fetch.Child("ItemOperations:Response")!.Child("ItemOperations:Fetch")!.Str("ItemOperations:Status"));
        var move = (await _phone.CallAsync(N("Move:MoveItems", N("Move:Move",
            N("Move:SrcMsgId", $"{bobInbox}:{message.Id}"), N("Move:SrcFldId", bobInbox), N("Move:DstFldId", Inbox)))))!;
        Assert.Equal("1", move.Child("Move:Response")!.Str("Move:Status"));
    }

    [Fact]
    public async Task TruncatesBodiesAndServesAttachments()
    {
        byte[] attachment = [0, 1, 2, 3, 254, 255];
        _server.Deliver("alice", TestServer.Message("Files", new string('é', 100), attachment: attachment));
        var first = (await _phone.SyncAsync("0", Inbox))!;
        var synced = (await _phone.SyncAsync(Key(first), Inbox, truncate: 11))!;
        var data = Commands(synced, "AirSync:Add").Single().Child("AirSync:ApplicationData")!;
        var body = data.Child("AirSyncBase:Body")!;
        Assert.Equal("1", body.Str("AirSyncBase:Truncated"));
        Assert.Equal(new string('é', 5), body.Str("AirSyncBase:Data"));

        var reference = data.Child("AirSyncBase:Attachments")!.Child("AirSyncBase:Attachment")!.Str("AirSyncBase:FileReference");
        var fetched = (await _phone.CallAsync(N("ItemOperations:ItemOperations",
            N("ItemOperations:Fetch", N("ItemOperations:Store", "Mailbox"), N("AirSyncBase:FileReference", reference)))))!;
        var properties = fetched.Child("ItemOperations:Response")!.Child("ItemOperations:Fetch")!.Child("ItemOperations:Properties")!;
        Assert.Equal(attachment, Convert.FromBase64String(properties.Str("ItemOperations:Data")!));
    }

    [Fact]
    public async Task MovesMessagesAndReportsEstimates()
    {
        _server.Deliver("alice", TestServer.Message("Move me"));
        var first = (await _phone.SyncAsync("0", Inbox))!;
        var estimate = (await _phone.CallAsync(N("GetItemEstimate:GetItemEstimate", N("GetItemEstimate:Collections",
            N("GetItemEstimate:Collection", N("AirSync:SyncKey", "1"), N("GetItemEstimate:CollectionId", Inbox))))))!;
        Assert.Equal("1", estimate.Child("GetItemEstimate:Response")!.Child("GetItemEstimate:Collection")!.Str("GetItemEstimate:Estimate"));

        var synced = (await _phone.SyncAsync(Key(first), Inbox))!;
        var junk = _server.Store.Folders(_server.User("alice").Id).Single(f => f.Name == "Junk Email").Id;
        var move = (await _phone.CallAsync(N("Move:MoveItems", N("Move:Move",
            N("Move:SrcMsgId", Id(Commands(synced, "AirSync:Add").Single())), N("Move:SrcFldId", Inbox), N("Move:DstFldId", junk)))))!;
        Assert.Equal("3", move.Child("Move:Response")!.Str("Move:Status"));
        var after = (await _phone.SyncAsync(Key(synced), Inbox))!;
        Assert.Single(Commands(after, "AirSync:Delete"));
    }

    [Fact]
    public async Task SendsRepliesAndForwards()
    {
        var mime = TestServer.Message("Hi Bob", from: "mallory@evil.test", to: "bob@example.test");
        var send = await _phone.CallAsync(N("ComposeMail:SendMail", N("ComposeMail:ClientId", "c1"),
            N("ComposeMail:SaveInSentItems"), N("ComposeMail:Mime", mime)));
        Assert.Null(send);
        var bob = _server.User("bob").Id;
        var received = _server.Store.Messages(bob, _server.Folder("bob", FolderType.Inbox)).Single();
        Assert.Contains("alice@example.test", received.From); // spoofed From is replaced
        Assert.DoesNotContain("mallory", received.From);
        Assert.Single(_server.Store.Messages(_server.User("alice").Id, _server.Folder("alice", FolderType.Sent)));

        _server.Deliver("alice", TestServer.Message("With file", "original text", attachment: [9, 9, 9]));
        var original = _server.Store.Messages(_server.User("alice").Id, Inbox).Single();
        await _phone.CallAsync(N("ComposeMail:SmartForward", N("ComposeMail:ClientId", "c2"),
            N("ComposeMail:Source", N("ComposeMail:FolderId", Inbox), N("ComposeMail:ItemId", $"{Inbox}:{original.Id}")),
            N("ComposeMail:Mime", TestServer.Message("Fwd", "see below", to: "bob@example.test"))));
        var forwarded = _server.Store.Messages(bob, _server.Folder("bob", FolderType.Inbox)).Single(m => m.Subject == "Fwd");
        var text = Encoding.UTF8.GetString(_server.Store.GetRaw(bob, forwarded.Id)!);
        Assert.Contains("original text", text);
        Assert.Contains("data.bin", text);
    }

    [Fact]
    public async Task SendsMailFromProtocol121Clients()
    {
        _phone.Version = "12.1";
        var content = new ByteArrayContent(TestServer.Message("Old phone", to: "bob@example.test"));
        content.Headers.ContentType = new("message/rfc822");
        var response = await _phone.RawAsync("SendMail", content, "&SaveInSent=T");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(_server.Store.Messages(_server.User("bob").Id, _server.Folder("bob", FolderType.Inbox)));
    }

    [Fact]
    public async Task PingReturnsWhenMailArrives()
    {
        await _phone.FolderSyncAsync("0");
        await InitialSyncAsync(Inbox);
        var ping = _phone.CallAsync(N("Ping:Ping", N("Ping:HeartbeatInterval", "60"),
            N("Ping:Folders", N("Ping:Folder", N("Ping:Id", Inbox), N("Ping:Class", "Email")))));
        await Task.Delay(500);
        Assert.False(ping.IsCompleted);
        _server.Deliver("alice", TestServer.Message("Push"));
        var result = (await ping.WaitAsync(TimeSpan.FromSeconds(5)))!;
        Assert.Equal("2", result.Str("Ping:Status"));
        Assert.Equal(Inbox.ToString(), result.Child("Ping:Folders")!.Str("Ping:Folder"));
    }

    [Fact]
    public async Task HangingSyncReturnsWhenMailArrives()
    {
        var synced = (await _phone.SyncAsync("0", Inbox))!;
        var request = SyncRequest(Key(synced), Inbox);
        request.Add(N("AirSync:HeartbeatInterval", "60"));
        var hanging = _phone.CallAsync(request);
        await Task.Delay(500);
        Assert.False(hanging.IsCompleted);
        _server.Deliver("alice", TestServer.Message("Pushed"));
        var result = (await hanging.WaitAsync(TimeSpan.FromSeconds(5)))!;
        var collection = result.Child("AirSync:Collections")!.Child("AirSync:Collection")!;
        Assert.Equal("Pushed", Subject(Commands(collection, "AirSync:Add").Single()));
    }

    [Fact]
    public async Task SearchesMailboxAndDirectory()
    {
        _server.Deliver("alice", TestServer.Message("Quarterly numbers", "the 100% figure"));
        _server.Deliver("alice", TestServer.Message("Lunch"));
        var mailbox = (await _phone.CallAsync(N("Search:Search", N("Search:Store", N("Search:Name", "Mailbox"),
            N("Search:Query", N("Search:And", N("AirSync:Class", "Email"), N("Search:FreeText", "100%")))))))!;
        var store = mailbox.Child("Search:Response")!.Child("Search:Store")!;
        Assert.Equal("Quarterly numbers", store.All("Search:Result").Single().Child("Search:Properties")!.Str("Email:Subject"));

        var gal = (await _phone.CallAsync(N("Search:Search", N("Search:Store", N("Search:Name", "GAL"), N("Search:Query", "bo")))))!;
        var entry = gal.Child("Search:Response")!.Child("Search:Store")!.Child("Search:Result")!.Child("Search:Properties")!;
        Assert.Equal("bob@example.test", entry.Str("GAL:EmailAddress"));
    }

    [Fact]
    public async Task AnswersSettingsAndAutodiscover()
    {
        var settings = (await _phone.CallAsync(N("Settings:Settings", N("Settings:UserInformation", N("Settings:Get")))))!;
        Assert.Equal("1", settings.Str("Settings:Status"));

        var request = new HttpRequestMessage(HttpMethod.Post, "/autodiscover/autodiscover.xml")
        {
            Content = new StringContent("<Autodiscover><Request><EMailAddress>alice@example.test</EMailAddress></Request></Autodiscover>",
                Encoding.UTF8, "text/xml")
        };
        var xml = await (await _phone.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.Contains("/Microsoft-Server-ActiveSync</Url>", xml);
    }
}
