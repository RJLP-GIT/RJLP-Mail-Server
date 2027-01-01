using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using RJLP.MailServer;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace MailServerTests;

public sealed partial class MapiTests
{
    private static WbxmlNode Cal(string name, object value) => new("Calendar:" + name, value);

    private static byte[] Raw(MimeEntity body, string subject, string from = "bob@example.test")
    {
        using var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress("Sender", from));
        mime.To.Add(new MailboxAddress("Alice", "alice@example.test"));
        mime.Subject = subject;
        mime.Body = body;
        var stream = new MemoryStream();
        mime.WriteTo(stream);
        return stream.ToArray();
    }

    // Bob (or anyone) signing in and opening alice's mailbox.
    private static async Task<(uint Logon, ulong[] Folders)?> OpenAliceAsync(Outlook outlook, string name)
    {
        var (_, connected) = await outlook.PostAsync("/mapi/emsmdb/", "Connect",
            new MapiWriter().Ascii(MapiMailbox.DnOf($"{name}@example.test")).U32(0).U32(1252).U32(1033).U32(1033).U32(0).ToArray());
        Assert.Equal(0u, connected.U32());
        Assert.Equal(0u, connected.U32());
        var dn = Encoding.ASCII.GetBytes(MapiMailbox.DnOf("alice@example.test") + "\0");
        var (r, handles) = await outlook.RunAsync(new MapiWriter().U8(0xFE).U8(0).U8(0).U8(1).U32(0x01000000).U32(0)
            .U16(dn.Length).Bytes(dn).ToArray(), None);
        Assert.Equal(0xFE, r.U8());
        r.U8();
        var error = r.U32();
        if (error != 0)
        {
            Assert.Equal(MapiError.UnknownUser, error);
            return null;
        }
        r.U8();
        return (handles[0], Enumerable.Range(0, 13).Select(_ => r.U64()).ToArray());
    }

    private static async Task<uint> OpenFolderAsync(Outlook outlook, uint logon, ulong folder)
    {
        var (r, handles) = await outlook.RunAsync(new MapiWriter().U8(0x02).U8(0).U8(0).U8(1).U64(folder).U8(0).ToArray(), logon, None);
        Answer(r, 0x02, 1);
        return handles[1];
    }

    // The error an operation on a folder answers with.
    private static async Task<uint> ErrorAsync(Outlook outlook, uint handle, byte[] operation)
    {
        var (r, _) = await outlook.RunAsync(operation, handle, None);
        r.Bytes(2);
        return r.U32();
    }

    // One string property of a message opened by id.
    private static async Task<(uint Handle, string Value)> OpenMessageAsync(Outlook outlook, uint logon, ulong id, uint tag)
    {
        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x03).U8(0).U8(0).U8(1).U16(0x0FFF).U64(0).U8(0).U64(id).ToArray(), logon, None);
        Answer(r, 0x03, 1);
        return (handles[1], await PropertyAsync(outlook, handles[1], tag));
    }

    private static async Task<string> PropertyAsync(Outlook outlook, uint handle, uint tag)
    {
        var (r, _) = await outlook.RunAsync(new MapiWriter().U8(0x07).U8(0).U8(0).U16(0).U16(1).U16(1).U32(tag).ToArray(), handle);
        Answer(r, 0x07, 0);
        Assert.Equal(0, r.U8());
        return r.Unicode();
    }

    // Opens attachment 0 of a message and the message inside it.
    private static async Task<(uint Attachment, uint Message)> EmbeddedAsync(Outlook outlook, uint message, int number)
    {
        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x22).U8(0).U8(0).U8(1).U8(0).U32((uint)number).ToArray(), message, None);
        Answer(r, 0x22, 1);
        var (e, inner) = await outlook.RunAsync(new MapiWriter()
            .U8(0x46).U8(0).U8(0).U8(1).U16(0x0FFF).U8(0).ToArray(), handles[1], None);
        Answer(e, 0x46, 1);
        return (handles[1], inner[1]);
    }

    [Fact]
    public async Task ShowsAnInvitationAsAMeetingRequest()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var invite = new Invite
        {
            Method = "REQUEST", Uid = "abc-1", Subject = "Planning", Organizer = "bob@example.test", OrganizerName = "Bob",
            Start = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc), End = new DateTime(2027, 3, 1, 11, 0, 0, DateTimeKind.Utc),
            Attendees = [new Attendee("alice@example.test", "Alice")]
        };
        var calendar = new TextPart("calendar") { Text = ICalendar.Write(invite) };
        server.Store.AddMessage(user.Id, server.Folder("alice", FolderType.Inbox),
            Raw(new MultipartAlternative { new TextPart("plain") { Text = "Come along" }, calendar }, "Planning"));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var (_, _, rows) = await ListAsync(outlook, logon, folders[4]);
        var (_, type) = await OpenMessageAsync(outlook, logon, rows[0].Id, 0x001A001F);
        Assert.Equal("IPM.Schedule.Meeting.Request", type);
    }

    [Fact]
    public async Task OpensAnAttachedMessage()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        using var inner = new MimeMessage();
        inner.From.Add(new MailboxAddress("Carol", "carol@example.test"));
        inner.Subject = "The original";
        inner.Body = new TextPart("plain") { Text = "inside" };
        server.Store.AddMessage(user.Id, server.Folder("alice", FolderType.Inbox),
            Raw(new Multipart("mixed") { new TextPart("plain") { Text = "see attached" }, new MessagePart { Message = inner } }, "Fw"));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var (_, _, rows) = await ListAsync(outlook, logon, folders[4]);
        var (message, _) = await OpenMessageAsync(outlook, logon, rows[0].Id, SubjectTag);
        var (_, held) = await EmbeddedAsync(outlook, message, 0);
        Assert.Equal("The original", await PropertyAsync(outlook, held, SubjectTag));
        // A cache gets the attached message inside the stream.
        var stream = await SyncAsync(outlook, logon, folders[4], 1);
        var start = stream.FindIndex(p => p.Marker == 0x40010003);
        var end = stream.FindIndex(p => p.Marker == 0x40020003);
        Assert.True(start > 0 && end > start);
        Assert.Contains(stream.Skip(start).Take(end - start), p => p.Id == 0x0037 && (string)p.Value! == "The original");
    }

    [Fact]
    public async Task KeepsWhatIsChangedInOneOccurrence()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var calendar = server.Store.FolderOfType(user.Id, FolderType.Calendar);
        var exception = new WbxmlNode("Calendar:Exception", Cal("ExceptionStartTime", "20270302T090000Z"),
            Cal("StartTime", "20270302T100000Z"), Cal("EndTime", "20270302T110000Z"), Cal("Subject", "Later that day"),
            PimData.Body("Bring the figures"));
        var item = server.Store.AddItem(user.Id, calendar.Id, PimData.Serialize([
            Cal("StartTime", "20270301T090000Z"), Cal("EndTime", "20270301T100000Z"), Cal("Subject", "Daily"), Cal("UID", "series-1"),
            new WbxmlNode("Calendar:Recurrence", Cal("Type", 0), Cal("Interval", 1), Cal("Occurrences", 5)),
            new WbxmlNode("Calendar:Exceptions", exception)]));
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var mailbox = new MapiMailbox(server.Store, new ServerOptions(), user);
        var (series, _) = await OpenMessageAsync(outlook, logon, mailbox.IdOf(MailStore.MapiItemKind, item), SubjectTag);
        var (attachment, occurrence) = await EmbeddedAsync(outlook, series, 0);
        Assert.Equal("Later that day", await PropertyAsync(outlook, occurrence, SubjectTag));
        Assert.Equal("Bring the figures", await PropertyAsync(outlook, occurrence, 0x1000001F));

        // Change that one occurrence's notes and save all the way out, as Outlook does.
        var values = new MapiWriter().U16(1).U32(0x1000001F).Unicode("Bring the new figures");
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x0A).U8(0).U8(0).U16(values.Length).Bytes(values.ToArray())
            .U8(0x0C).U8(0).U8(0).U8(0).U8(0)
            .U8(0x25).U8(0).U8(1).U8(1).U8(0)
            .U8(0x0C).U8(0).U8(2).U8(2).U8(0)
            .ToArray(), occurrence, attachment, series);
        Answer(r, 0x0A, 0);
        r.U16();
        Answer(r, 0x0C, 0);

        var stream = await SyncAsync(outlook, logon, MapiMailbox.FolderId(calendar.Id), 1);
        Assert.Contains(stream, p => p.Marker == 0x40010003);

        var stored = PimData.Parse(server.Store.GetItem(user.Id, item)!.Data);
        var kept = Assert.Single(stored.Single(f => f.Name == "Calendar:Exceptions").Children);
        Assert.Equal("Later that day", kept.Str("Calendar:Subject"));
        Assert.Equal("Bring the new figures", kept.Child("AirSyncBase:Body")!.Str("AirSyncBase:Data"));
    }

    [Fact]
    public async Task ShowsDeletedAppointmentsInDeletedItemsAndTakesThemBack()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var calendar = server.Store.FolderOfType(user.Id, FolderType.Calendar);
        var deleted = server.Store.FolderOfType(user.Id, FolderType.Deleted);
        var item = server.Store.AddItem(user.Id, calendar.Id, PimData.Serialize([
            Cal("StartTime", "20270301T090000Z"), Cal("EndTime", "20270301T100000Z"), Cal("Subject", "Dentist")]));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var (from, _, rows) = await ListAsync(outlook, logon, MapiMailbox.FolderId(calendar.Id));
        var to = await OpenFolderAsync(outlook, logon, folders[7]);
        byte[] Move() => new MapiWriter().U8(0x33).U8(0).U8(0).U8(1).U16(1).U64(rows[0].Id).U8(0).U8(0).ToArray();

        var (r, _) = await outlook.RunAsync(Move(), from, to);
        Answer(r, 0x33, 0);
        Assert.Equal(0, r.U8());
        Assert.Equal(deleted.Id, server.Store.GetItem(user.Id, item)!.FolderId);
        var (_, _, bin) = await ListAsync(outlook, logon, folders[7]);
        Assert.Equal("Dentist", Assert.Single(bin).Subject);

        // It goes back to a calendar, but not to the inbox.
        var inbox = await OpenFolderAsync(outlook, logon, folders[4]);
        var (no, _) = await outlook.RunAsync(Move(), to, inbox);
        Answer(no, 0x33, 0);
        Assert.Equal(1, no.U8());
        var (yes, _) = await outlook.RunAsync(Move(), to, from);
        Answer(yes, 0x33, 0);
        Assert.Equal(0, yes.U8());
        Assert.Equal(calendar.Id, server.Store.GetItem(user.Id, item)!.FolderId);
    }

    [Fact]
    public async Task OpensASharedMailboxOnlyAsFarAsItIsShared()
    {
        await using var server = await StartAsync();
        var alice = server.User("alice");
        var bob = server.User("bob");
        var inbox = server.Folder("alice", FolderType.Inbox);
        var mail = server.Store.AddMessage(alice.Id, inbox, TestServer.Message("Private until shared"));
        var appointment = server.Store.AddItem(alice.Id, server.Store.FolderOfType(alice.Id, FolderType.Calendar).Id,
            PimData.Serialize([Cal("StartTime", "20270301T090000Z"), Cal("EndTime", "20270301T100000Z"), Cal("Subject", "Hers")]));
        using var outlook = new Outlook(server, "bob");
        Assert.Null(await OpenAliceAsync(outlook, "bob")); // nothing shared yet

        server.Store.SaveShare(alice.Id, bob.Id, null, Access.Read, Access.None, Access.None, sendAs: false);
        var (logon, folders) = (await OpenAliceAsync(outlook, "bob"))!.Value;
        var (folder, _, rows) = await ListAsync(outlook, logon, folders[4]);
        Assert.Equal("Private until shared", Assert.Single(rows).Subject);

        // The calendar is not shared: not listed, not openable, and its appointment cannot be opened by number.
        var mailbox = new MapiMailbox(server.Store, new ServerOptions(), alice);
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(MapiMailbox.FolderId(server.Store.FolderOfType(alice.Id, FolderType.Calendar).Id)).U8(0)
            .ToArray(), logon, None);
        Answer(r, 0x02, 1, MapiError.NotFound);
        var (o, _) = await outlook.RunAsync(new MapiWriter().U8(0x03).U8(0).U8(0).U8(1).U16(0x0FFF).U64(0).U8(0)
            .U64(mailbox.IdOf(MailStore.MapiItemKind, appointment)).ToArray(), logon, None);
        Answer(o, 0x03, 1, MapiError.NotFound);

        // Read only: nothing can be written, and rules and permissions are the owner's.
        var (n, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(folders[4]).U8(0).ToArray(), folder, None);
        Answer(n, 0x06, 1, MapiError.NoAccess);
        var (d, _) = await outlook.RunAsync(new MapiWriter().U8(0x1E).U8(0).U8(0).U8(0).U8(0).U16(1).U64(rows[0].Id).ToArray(), folder);
        Answer(d, 0x1E, 0);
        Assert.Equal(1, d.U8());
        var (s, _) = await outlook.RunAsync(new MapiWriter().U8(0x66).U8(0).U8(0).U8(0).U8(0).U16(1).U64(rows[0].Id).ToArray(), folder);
        Answer(s, 0x66, 0);
        Assert.False(server.Store.GetMessage(alice.Id, mail)!.Read);
        Assert.Equal(MapiError.NoAccess, await ErrorAsync(outlook, folder, new MapiWriter().U8(0x58).U8(0).U8(0).U8(0).U8(0).ToArray()));
        Assert.Equal(MapiError.NoAccess, await ErrorAsync(outlook, folder, new MapiWriter().U8(0x41).U8(0).U8(0).U8(1).U16(0).ToArray()));
        Assert.Equal(MapiError.NoAccess, await ErrorAsync(outlook, folder, new MapiWriter().U8(0x40).U8(0).U8(0).U8(1).U16(0).ToArray()));
        Assert.NotNull(server.Store.GetMessage(alice.Id, mail));

        // Her deleted appointments are not shown to him, though Deleted Items is part of the shared mail.
        var deleted = server.Store.FolderOfType(alice.Id, FolderType.Deleted);
        server.Store.MoveItem(alice.Id, appointment, deleted.Id);
        var (_, _, bin) = await ListAsync(outlook, logon, folders[7]);
        Assert.Empty(bin);
        var (hidden, _) = await outlook.RunAsync(new MapiWriter().U8(0x03).U8(0).U8(0).U8(1).U16(0x0FFF).U64(0).U8(0)
            .U64(mailbox.IdOf(MailStore.MapiItemKind, appointment)).ToArray(), logon, None);
        Answer(hidden, 0x03, 1, MapiError.NotFound);

        // Withdrawing the share stops the open session at once.
        foreach (var share in server.Store.Shares(alice.Id)) server.Store.DeleteShare(alice.Id, share.Id);
        var (t, _) = await outlook.RunAsync(new MapiWriter().U8(0x05).U8(0).U8(0).U8(1).U8(0).ToArray(), folder, None);
        Answer(t, 0x05, 1);
        Assert.Equal(0u, t.U32());
    }

    [Fact]
    public async Task SendsAsAnotherMailboxOnlyWithPermission()
    {
        await using var server = await StartAsync();
        var alice = server.User("alice");
        var bob = server.User("bob");
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        async Task<uint> SendAsBobAsync()
        {
            var properties = new MapiWriter().U16(2).U32(SubjectTag).Unicode("As Bob").U32(0x5D02001F).Unicode("bob@example.test");
            var recipient = new MapiWriter().U16(0x021B).Unicode("alice@example.test").Unicode("Alice").U16(0).U8(0).ToArray();
            var (r, _) = await outlook.RunAsync(new MapiWriter()
                .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(folders[5]).U8(0)
                .U8(0x0A).U8(0).U8(1).U16(properties.Length).Bytes(properties.ToArray())
                .U8(0x0E).U8(0).U8(1).U16(0).U16(1).U32(0).U8(1).U16(recipient.Length).Bytes(recipient)
                .U8(0x32).U8(0).U8(1).U8(0)
                .ToArray(), logon, None);
            Answer(r, 0x06, 1);
            r.U8();
            Answer(r, 0x0A, 1);
            r.U16();
            Answer(r, 0x0E, 1);
            r.Bytes(2);
            return r.U32();
        }

        Assert.Equal(MapiError.NoAccess, await SendAsBobAsync());
        server.Store.SaveShare(bob.Id, alice.Id, null, Access.Read, Access.None, Access.None, sendAs: false);
        Assert.Equal(MapiError.NoAccess, await SendAsBobAsync()); // reading is not sending
        server.Store.SaveShare(bob.Id, alice.Id, null, Access.Read, Access.None, Access.None, sendAs: true);
        Assert.Equal(0u, await SendAsBobAsync());
        var got = Assert.Single(server.Store.Messages(alice.Id, server.Folder("alice", FolderType.Inbox)));
        Assert.Contains("bob@example.test", got.From);
    }

    [Fact]
    public async Task OffersSharedMailboxesAtSetUp()
    {
        await using var server = await StartAsync();
        server.Store.SaveShare(server.User("alice").Id, server.User("bob").Id, null, Access.None, Access.Read, Access.None, sendAs: false);
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
            { BaseAddress = server.Https };
        async Task<XDocument> AskAsync(string about, string signedIn)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/autodiscover/autodiscover.xml")
            {
                Content = new StringContent($"""
                    <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006">
                      <Request><EMailAddress>{about}</EMailAddress>
                      <AcceptableResponseSchema>http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a</AcceptableResponseSchema></Request>
                    </Autodiscover>
                    """)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{signedIn}:{TestServer.Password}")));
            request.Headers.Add("X-MapiHttpCapability", "1");
            return XDocument.Parse(await (await client.SendAsync(request)).Content.ReadAsStringAsync());
        }
        static string Value(XDocument xml, string name) => xml.Descendants().First(e => e.Name.LocalName == name).Value;

        var own = await AskAsync("bob@example.test", "bob@example.test");
        Assert.Equal("alice@example.test", Value(own, "SmtpAddress"));
        var shared = await AskAsync("alice@example.test", "bob@example.test");
        Assert.Equal(MapiMailbox.DnOf("alice@example.test"), Value(shared, "LegacyDN"));
        // Nothing is shared with alice, so asking about bob tells her only about herself.
        var other = await AskAsync("bob@example.test", "alice@example.test");
        Assert.Equal(MapiMailbox.DnOf("alice@example.test"), Value(other, "LegacyDN"));
    }

    // A rule as Outlook sends it: name, state, "subject contains" and "mark as read".
    private static byte[] AddRule(int condition, string word)
    {
        var w = new MapiWriter().U8(0x41).U8(0).U8(0).U8(0).U16(1).U8(0x01).U16(4)
            .U32(0x6682001F).Unicode("Mark " + word)
            .U32(0x66770003).U32(1)
            .U32(0x667900FD).U8(0x03).U16(1).U16(1).U32((uint)condition).U32((uint)condition).Unicode(word)
            .U32(0x668000FE).U16(1).U16(9).U8(0x0B).U32(0).U32(0);
        return w.ToArray();
    }

    [Fact]
    public async Task SavesRulesItCanCarryOutAndRefusesOthers()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var inbox = await OpenFolderAsync(outlook, logon, folders[4]);

        Assert.Equal(0u, await ErrorAsync(outlook, inbox, AddRule(0x0037001F, "invoice")));
        var rule = Assert.Single(MailRules.Load(server.Store, user.Id));
        Assert.Equal(("subject", "invoice", true), (rule.Field, rule.Contains, rule.MarkRead));

        // Looking at a property no rule of the server can look at is refused.
        Assert.Equal(MapiError.NotSupported, await ErrorAsync(outlook, inbox, AddRule(0x3A0D001F, "secret")));
        Assert.Single(MailRules.Load(server.Store, user.Id));

        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x3F).U8(0).U8(0).U8(1).U8(0x40)
            .U8(0x12).U8(0).U8(1).U8(0).U16(2).U32(0x66740014).U32(0x6682001F)
            .U8(0x15).U8(0).U8(1).U8(0).U8(1).U16(10).ToArray(), inbox, None);
        Answer(r, 0x3F, 1);
        Answer(r, 0x12, 1);
        r.U8();
        Answer(r, 0x15, 1);
        r.U8();
        Assert.Equal(1, r.U16());
        Assert.Equal(0, r.U8());
        Assert.Equal((ulong)rule.Id, r.U64());
        Assert.Equal("Mark invoice", r.Unicode());
    }

    [Fact]
    public async Task SavesSeveralConditionsAndCopyingFromOutlook()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var inbox = await OpenFolderAsync(outlook, logon, folders[4]);
        var trash = server.Folder("alice", FolderType.Deleted);
        var kept = server.Store.CreateFolder(user.Id, 0, "Kept");

        // Subject contains "report" and the text contains "quarterly": put a copy in a folder.
        static MapiWriter Contains(MapiWriter w, uint tag, string word) => w.U8(0x03).U16(1).U16(1).U32(tag).U32(tag).Unicode(word);
        var rule = new MapiWriter().U8(0x41).U8(0).U8(0).U8(0).U16(1).U8(0x01).U16(4)
            .U32(0x6682001F).Unicode("Reports").U32(0x66770003).U32(1).U32(0x667900FD);
        Contains(Contains(rule.U8(0x00).U16(2), 0x0037001F, "report"), 0x1000001F, "quarterly");
        rule.U32(0x668000FE).U16(1).U16(36).U8(0x02).U32(0).U32(0)
            .U8(1).U16(1).U8(0).U16(21).U8(1).U64(MapiMailbox.FolderId(kept)).U64(0).U32(0);

        Assert.Equal(0u, await ErrorAsync(outlook, inbox, rule.ToArray()));
        var saved = Assert.Single(MailRules.Load(server.Store, user.Id));
        Assert.Equal(("subject", "report", false, (long?)kept, (long?)null),
            (saved.Field, saved.Contains, saved.AnyOf, saved.CopyTo, saved.MoveTo));
        Assert.Equal(new RuleTest("body", "quarterly"), Assert.Single(saved.More!));
        Assert.NotEqual(trash, saved.CopyTo);
    }

    [Fact]
    public async Task ChangesSharingFromThePermissionsDialog()
    {
        await using var server = await StartAsync();
        var alice = server.User("alice");
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var calendar = await OpenFolderAsync(outlook, logon,
            MapiMailbox.FolderId(server.Store.FolderOfType(alice.Id, FolderType.Calendar).Id));
        var entry = MapiMailbox.AddressBookEntryId(MapiMailbox.DnOf("bob@example.test"));
        byte[] Add() => new MapiWriter().U8(0x40).U8(0).U8(0).U8(0).U16(1).U8(0x01).U16(2)
            .U32(0x0FFF0102).U16(entry.Length).Bytes(entry).U32(0x66730003).U32(0x401).ToArray();

        Assert.Equal(0u, await ErrorAsync(outlook, calendar, Add()));
        var share = Assert.Single(server.Store.Shares(alice.Id));
        Assert.Equal((Access.None, Access.Read, Access.None), (share.Mail, share.Calendar, share.Contacts));

        // Sharing one mail folder would in truth share all mail, so it is refused there.
        var sent = await OpenFolderAsync(outlook, logon, folders[6]);
        Assert.Equal(MapiError.NoAccess, await ErrorAsync(outlook, sent, Add()));
        Assert.Equal(Access.None, Assert.Single(server.Store.Shares(alice.Id)).Mail);

        var remove = new MapiWriter().U8(0x40).U8(0).U8(0).U8(0).U16(1).U8(0x04).U16(1).U32(0x66710014).U64((ulong)share.Id).ToArray();
        Assert.Equal(0u, await ErrorAsync(outlook, calendar, remove));
        Assert.Empty(server.Store.Shares(alice.Id));
    }

    [Fact]
    public async Task SearchesMessageTextOnTheServer()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var inbox = server.Folder("alice", FolderType.Inbox);
        server.Store.AddMessage(user.Id, inbox, TestServer.Message("One", "nothing here"));
        server.Store.AddMessage(user.Id, inbox, TestServer.Message("Two", "the quarterly figures"));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var finder = await OpenFolderAsync(outlook, logon, folders[10]);

        var restriction = new MapiWriter().U8(0x03).U16(1).U16(1).U32(0x1000001F).U32(0x1000001F).Unicode("Quarterly").ToArray();
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x1C).U8(0).U8(0).U8(1).U8(2).U8(1).U8(0).U8(0).Unicode("Search").Unicode("")
            .U8(0x30).U8(0).U8(1).U16(restriction.Length).Bytes(restriction).U16(1).U64(folders[3]).U32(0x02 | 0x04)
            .U8(0x05).U8(0).U8(1).U8(2).U8(0)
            .U8(0x12).U8(0).U8(2).U8(0).U16(2).U32(MidTag).U32(SubjectTag)
            .U8(0x15).U8(0).U8(2).U8(0).U8(1).U16(50)
            .ToArray(), finder, None, None);
        Answer(r, 0x1C, 1);
        r.Bytes(9);
        Answer(r, 0x30, 1);
        Answer(r, 0x05, 2);
        Assert.Equal(1u, r.U32());
        Answer(r, 0x12, 2);
        r.U8();
        Answer(r, 0x15, 2);
        r.U8();
        Assert.Equal(1, r.U16());
        r.U8();
        r.U64();
        Assert.Equal("Two", r.Unicode());
    }

    [Fact]
    public async Task KeepsOutlooksViewSettings()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var common = await OpenFolderAsync(outlook, logon, folders[8]);
        var values = new MapiWriter().U16(2).U32(0x001A001F).Unicode("IPM.Microsoft.WunderBar.Link").U32(SubjectTag).Unicode("My view");
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(folders[8]).U8(1)
            .U8(0x0A).U8(0).U8(1).U16(values.Length).Bytes(values.ToArray())
            .U8(0x0C).U8(0).U8(1).U8(1).U8(0)
            .ToArray(), common, None);
        Answer(r, 0x06, 1);
        r.U8();
        Answer(r, 0x0A, 1);
        r.U16();
        Answer(r, 0x0C, 1);

        // A later session finds it in the folder's list of settings messages.
        using var later = new Outlook(server);
        var (again, ids) = await LogonAsync(later);
        var (t, _) = await later.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(ids[8]).U8(0)
            .U8(0x05).U8(0).U8(1).U8(2).U8(0x02)
            .U8(0x12).U8(0).U8(2).U8(0).U16(1).U32(SubjectTag)
            .U8(0x15).U8(0).U8(2).U8(0).U8(1).U16(10)
            .ToArray(), again, None, None);
        Answer(t, 0x02, 1);
        t.Bytes(2);
        Answer(t, 0x05, 2);
        Assert.Equal(1u, t.U32());
        Answer(t, 0x12, 2);
        t.U8();
        Answer(t, 0x15, 2);
        t.U8();
        Assert.Equal(1, t.U16());
        t.U8();
        Assert.Equal("My view", t.Unicode());
    }

    [Fact]
    public async Task CarriesPicturesCategoriesAndRepeatingTasks()
    {
        await using var server = await StartAsync();
        var mailbox = new MapiMailbox(server.Store, new ServerOptions(), server.User("alice"));
        var picture = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 1, 2, 3]);
        List<WbxmlNode> contact =
        [
            new("Contacts:FirstName", "Dee"), new("Contacts:Picture", picture),
            new("Contacts:Categories", new WbxmlNode("Contacts:Category", "Friends"))
        ];
        var bag = new PropertyBag();
        MapiItem.Fill(bag, mailbox, FolderKind.Contacts, new PimItem(1, 1, 1, PimData.Serialize(contact), 1), []);
        var keywords = mailbox.Named(PropSet.PublicStrings, "Keywords");
        Assert.Equal(["Friends"], (string[])bag.Get(keywords)!);

        var photo = new MapiAttachment(0);
        photo.Properties[Pid.ContactPhoto] = true;
        photo.Properties[Pid.AttachData] = Convert.FromBase64String(picture);
        bag[keywords] = new[] { "Work" };
        var back = MapiItem.Fields(mailbox, FolderKind.Contacts, bag, [], [], [photo]);
        Assert.Equal(picture, back.Single(f => f.Name == "Contacts:Picture").Value);
        Assert.Equal("Work", back.Single(f => f.Name == "Contacts:Categories").Children.Single().Value);

        static WbxmlNode T(string name, object value) => new("Tasks:" + name, value);
        List<WbxmlNode> task =
        [
            T("Subject", "Water plants"),
            new("Tasks:Recurrence", T("Type", 1), T("Interval", 2), T("DayOfWeek", 2), T("Start", "2027-03-01T00:00:00.000Z"), T("Occurrences", 4))
        ];
        var rule = MapiRecurrence.ReadTask(MapiRecurrence.WriteTask(task)!);
        Assert.Equal((1, 2, 2, 4), (rule.Int("Tasks:Type"), rule.Int("Tasks:Interval"), rule.Int("Tasks:DayOfWeek"), rule.Int("Tasks:Occurrences")));
        Assert.StartsWith("2027-03-01", rule.Str("Tasks:Start"));
    }

    [Fact]
    public void KeepsAMeetingIdentifierOutlookMade()
    {
        var id = "040000008200E00074C5B7101A82E008" + new string('0', 40) + "10000000" + new string('A', 32);
        Assert.Equal(id, Convert.ToHexString(MeetingCalendar.GlobalObjectId(id)));
    }
}
