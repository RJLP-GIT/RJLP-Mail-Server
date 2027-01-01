using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed partial class MapiTests
{
    /// <summary>A client that speaks MAPI over HTTP the way the documents describe it.</summary>
    private sealed class Outlook : IDisposable
    {
        private readonly HttpClient _http;
        public Outlook(TestServer server, string name = "alice")
        {
            _http = new HttpClient(new HttpClientHandler
            {
                CookieContainer = new CookieContainer(),
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            }) { BaseAddress = server.Https };
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}@example.test:{TestServer.Password}")));
        }

        public void Dispose() => _http.Dispose();

        public async Task<(string Code, MapiReader Body)> PostAsync(string path, string type, byte[] body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/mapi-http");
            request.Headers.Add("X-RequestType", type);
            request.Headers.Add("X-RequestId", "1");
            var response = await _http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var code = response.Headers.GetValues("X-ResponseCode").Single();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var start = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
            return (code, new MapiReader(bytes, code == "0" ? start + 4 : 0));
        }

        public async Task ConnectAsync()
        {
            var (code, body) = await PostAsync("/mapi/emsmdb/", "Connect",
                new MapiWriter().Ascii(MapiMailbox.DnOf("alice@example.test")).U32(0).U32(1252).U32(1033).U32(1033).U32(0).ToArray());
            Assert.Equal("0", code);
            Assert.Equal(0u, body.U32());
            Assert.Equal(0u, body.U32());
        }

        public async Task<(HttpStatusCode Status, string Text)> SoapAsync(string request)
        {
            var response = await _http.PostAsync("/EWS/Exchange.asmx", new StringContent(
                "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body>" + request +
                "</soap:Body></soap:Envelope>", Encoding.UTF8, "text/xml"));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        /// <summary>Runs operations and returns the answers and the handle table.</summary>
        public async Task<(MapiReader Answers, uint[] Handles)> RunAsync(byte[] operations, params uint[] handles)
        {
            var rop = new MapiWriter().U16(operations.Length + 2).Bytes(operations);
            foreach (var handle in handles) rop.U32(handle);
            var framed = RpcBuffer.Pack(rop.ToArray());
            var (code, body) = await PostAsync("/mapi/emsmdb/", "Execute",
                new MapiWriter().U32(3).U32((uint)framed.Length).Bytes(framed).U32(0x7FF0).U32(0).ToArray());
            Assert.Equal("0", code);
            Assert.Equal(0u, body.U32());
            Assert.Equal(0u, body.U32());
            body.U32();
            var answer = RpcBuffer.Unpack(body.Bytes((int)body.U32()));
            var size = answer[0] | answer[1] << 8;
            var table = new MapiReader(answer, size);
            var result = new uint[(answer.Length - size) / 4];
            for (var i = 0; i < result.Length; i++) result[i] = table.U32();
            return (new MapiReader(answer, 2, size), result);
        }
    }

    private const uint None = 0xFFFFFFFF, SubjectTag = 0x0037001F, MidTag = 0x674A0014, NameTag = 0x3001001F, CountTag = 0x36020003;

    private static void Answer(MapiReader r, int rop, int handle, uint error = 0)
    {
        Assert.Equal(rop, r.U8());
        Assert.Equal(handle, r.U8());
        Assert.Equal(error, r.U32());
    }

    private static async Task<TestServer> StartAsync() => await TestServer.StartAsync(o => o.Mapi.Enabled = true);

    private static async Task<(uint Logon, ulong[] Folders)> LogonAsync(Outlook outlook)
    {
        await outlook.ConnectAsync();
        var dn = Encoding.ASCII.GetBytes(MapiMailbox.DnOf("alice@example.test") + "\0");
        var (r, handles) = await outlook.RunAsync(new MapiWriter().U8(0xFE).U8(0).U8(0).U8(1).U32(0x01000000).U32(0)
            .U16(dn.Length).Bytes(dn).ToArray(), None);
        Answer(r, 0xFE, 0);
        Assert.Equal(1, r.U8());
        var folders = Enumerable.Range(0, 13).Select(_ => r.U64()).ToArray();
        Assert.Equal(0x07, r.U8());
        r.Bytes(16 + 2 + 16 + 8 + 8 + 4);
        Assert.Equal(0, r.Remaining);
        return (handles[0], folders);
    }

    // Opens a folder and its list of messages, with the columns message id and subject.
    private static async Task<(uint Folder, uint Table, List<(ulong Id, string Subject)> Rows)> ListAsync(Outlook outlook, uint logon, ulong folderId)
    {
        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(folderId).U8(0)
            .U8(0x05).U8(0).U8(1).U8(2).U8(0)
            .U8(0x12).U8(0).U8(2).U8(0).U16(2).U32(MidTag).U32(SubjectTag)
            .U8(0x15).U8(0).U8(2).U8(0).U8(1).U16(50)
            .ToArray(), logon, None, None);
        Answer(r, 0x02, 1);
        r.Bytes(2);
        Answer(r, 0x05, 2);
        var total = r.U32();
        Answer(r, 0x12, 2);
        r.U8();
        Answer(r, 0x15, 2);
        r.U8();
        var rows = new List<(ulong, string)>();
        var count = r.U16();
        Assert.Equal(total, count);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(0, r.U8());
            rows.Add((r.U64(), r.Unicode()));
        }
        return (handles[1], handles[2], rows);
    }

    [Fact]
    public async Task SignsInAndListsFolders()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);

        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(folders[3]).U8(0)
            .U8(0x04).U8(0).U8(1).U8(2).U8(0)
            .U8(0x12).U8(0).U8(2).U8(0).U16(2).U32(NameTag).U32(CountTag)
            .U8(0x15).U8(0).U8(2).U8(0).U8(1).U16(50)
            .ToArray(), logon, None, None);
        Answer(r, 0x02, 1);
        r.Bytes(2);
        Answer(r, 0x04, 2);
        r.U32();
        Answer(r, 0x12, 2);
        r.U8();
        Answer(r, 0x15, 2);
        r.U8();
        var names = new List<string>();
        for (var i = r.U16(); i > 0; i--)
        {
            Assert.Equal(0, r.U8());
            names.Add(r.Unicode());
            r.U32();
        }
        Assert.Contains("Inbox", names);
        Assert.Contains("Sent Items", names);
        Assert.Contains("Calendar", names);
        Assert.Contains("Contacts", names);
    }

    [Fact]
    public async Task ReadsAMessageWithItsBodyAndAttachment()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var id = server.Store.AddMessage(user.Id, server.Folder("alice", FolderType.Inbox),
            TestServer.Message("RE: Lunch", new string('x', 9000), attachment: [1, 2, 3, 4]));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var (_, _, rows) = await ListAsync(outlook, logon, folders[4]);
        Assert.Equal("RE: Lunch", Assert.Single(rows).Subject);

        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x03).U8(0).U8(0).U8(1).U16(0x0FFF).U64(folders[4]).U8(0).U64(rows[0].Id)
            .U8(0x07).U8(0).U8(1).U16(0).U16(1).U16(2).U32(SubjectTag).U32(0x1000001F)
            .U8(0x2B).U8(0).U8(1).U8(2).U32(0x1000001F).U8(0)
            .U8(0x2C).U8(0).U8(2).U16(0xBABE).U32(100000)
            .ToArray(), logon, None, None);
        Answer(r, 0x03, 1);
        Assert.Equal(0, r.U8());
        Assert.Equal(4, r.U8());
        Assert.Equal("RE: ", r.Unicode());
        Assert.Equal(4, r.U8());
        Assert.Equal("Lunch", r.Unicode());
        Assert.Equal(1, r.U16());
        r.U16();
        Assert.Equal(1, r.U8());
        r.Bytes(5);
        r.Bytes(r.U16());

        Answer(r, 0x07, 1);
        Assert.Equal(1, r.U8()); // the long body does not fit, so is flagged
        Assert.Equal(0, r.U8());
        Assert.Equal("RE: Lunch", r.Unicode());
        Assert.Equal(0x0A, r.U8());
        Assert.Equal(MapiError.NotEnoughMemory, r.U32());

        Answer(r, 0x2B, 2);
        var length = r.U32();
        Assert.True(length >= 18000);
        Answer(r, 0x2C, 2);
        var chunk = r.Bytes(r.U16());
        Assert.StartsWith("xxxx", Encoding.Unicode.GetString(chunk));

        var (a, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x22).U8(0).U8(0).U8(1).U8(0).U32(0)
            .U8(0x2B).U8(0).U8(1).U8(2).U32(0x37010102).U8(0)
            .U8(0x2C).U8(0).U8(2).U16(100)
            .ToArray(), handles[1], None, None);
        Answer(a, 0x22, 1);
        Answer(a, 0x2B, 2);
        Assert.Equal(4u, a.U32());
        Answer(a, 0x2C, 2);
        Assert.Equal([1, 2, 3, 4], a.Bytes(a.U16()));
    }

    [Fact]
    public async Task WritesAndSendsAMessage()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);

        var properties = new MapiWriter().U16(2).U32(SubjectTag).Unicode("From Outlook").U32(0x1000001F).Unicode("Sent over MAPI");
        var recipient = new MapiWriter().U16(0x021B).Unicode("bob@example.test").Unicode("Bob").U16(0).U8(0).ToArray();
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(folders[5]).U8(0)
            .U8(0x0A).U8(0).U8(1).U16(properties.Length).Bytes(properties.ToArray())
            .U8(0x0E).U8(0).U8(1).U16(0).U16(1).U32(0).U8(1).U16(recipient.Length).Bytes(recipient)
            .U8(0x0C).U8(0).U8(1).U8(1).U8(0)
            .U8(0x32).U8(0).U8(1).U8(0)
            .ToArray(), logon, None);
        Answer(r, 0x06, 1);
        r.U8();
        Answer(r, 0x0A, 1);
        r.U16();
        Answer(r, 0x0E, 1);
        Answer(r, 0x0C, 1);
        r.Bytes(9);
        Answer(r, 0x32, 1);

        var bob = server.User("bob");
        var got = Assert.Single(server.Store.Messages(bob.Id, server.Folder("bob", FolderType.Inbox)));
        Assert.Equal("From Outlook", got.Subject);
        Assert.Contains("alice@example.test", got.From);
        var alice = server.User("alice");
        Assert.Single(server.Store.Messages(alice.Id, server.Folder("alice", FolderType.Sent)));
        Assert.Empty(server.Store.Messages(alice.Id, server.Folder("alice", FolderType.Outbox)));
    }

    [Fact]
    public async Task MarksReadMovesAndReportsNewMail()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var inbox = server.Folder("alice", FolderType.Inbox);
        server.Store.AddMessage(user.Id, inbox, TestServer.Message("One"));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var (folder, table, rows) = await ListAsync(outlook, logon, folders[4]);

        // New mail: the next answer tells Outlook its open table has changed.
        server.Store.AddMessage(user.Id, inbox, TestServer.Message("Two"));
        var (n, _) = await outlook.RunAsync(new MapiWriter().U8(0x17).U8(0).U8(0).ToArray(), table);
        Answer(n, 0x17, 0);
        n.Bytes(8);
        Assert.Equal(0x2A, n.U8());
        Assert.Equal(table, n.U32());

        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x66).U8(0).U8(0).U8(0).U8(0).U16(1).U64(rows[0].Id)
            .U8(0x02).U8(0).U8(1).U8(2).U64(folders[7]).U8(0)
            .U8(0x33).U8(0).U8(0).U8(2).U16(1).U64(rows[0].Id).U8(0).U8(0)
            .ToArray(), folder, logon, None);
        Answer(r, 0x66, 0);
        r.U8();
        Answer(r, 0x02, 2);
        r.Bytes(2);
        Answer(r, 0x33, 0);
        var moved = Assert.Single(server.Store.Messages(user.Id, server.Folder("alice", FolderType.Deleted)));
        Assert.True(moved.Read);
    }

    [Fact]
    public async Task ResolvesNamesInTheAddressBook()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (bound, b) = await outlook.PostAsync("/mapi/nspi/", "Bind", new MapiWriter().U32(0).U8(0).U32(0).ToArray());
        Assert.Equal("0", bound);
        Assert.Equal(0u, b.U32());
        Assert.Equal(0u, b.U32());

        var request = new MapiWriter().U32(0).U8(0).U8(1).U32(2).U32(0x39FE001F).U32(0x3001001F)
            .U8(1).U32(2).Unicode("=SMTP:nobody").Unicode("bob@example.test").U32(0);
        var (code, r) = await outlook.PostAsync("/mapi/nspi/", "ResolveNames", request.ToArray());
        Assert.Equal("0", code);
        Assert.Equal(0u, r.U32());
        Assert.Equal(0u, r.U32());
        r.U32();
        Assert.Equal(1, r.U8());
        Assert.Equal(2u, r.U32());
        Assert.Equal(0u, r.U32()); // not found
        Assert.Equal(2u, r.U32()); // resolved
        Assert.Equal(1, r.U8());
        Assert.Equal(2u, r.U32());
        r.Bytes(8);
        Assert.Equal(1u, r.U32());
        Assert.Equal(0, r.U8());
        Assert.Equal(0xFF, r.U8());
        Assert.Equal("bob@example.test", r.Unicode());
        Assert.Equal(0xFF, r.U8());
        Assert.Equal("bob", r.Unicode());
    }

    [Fact]
    public async Task RefusesAnotherMailboxAndAnEndedSession()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (_, body) = await outlook.PostAsync("/mapi/emsmdb/", "Connect",
            new MapiWriter().Ascii(MapiMailbox.DnOf("bob@example.test")).U32(0).U32(1252).U32(1033).U32(1033).U32(0).ToArray());
        body.U32();
        Assert.Equal(MapiError.UnknownUser, body.U32());
        var (code, _) = await outlook.PostAsync("/mapi/emsmdb/", "Execute", []);
        Assert.Equal("13", code);
    }

    [Fact]
    public async Task OffersExchangeSettingsOnlyWhenSwitchedOnAndAskedFor()
    {
        const string request = """
            <?xml version="1.0" encoding="utf-8"?>
            <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006">
              <Request><EMailAddress>alice@example.test</EMailAddress>
              <AcceptableResponseSchema>http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a</AcceptableResponseSchema></Request>
            </Autodiscover>
            """;
        foreach (var enabled in new[] { true, false })
        {
            await using var server = await TestServer.StartAsync(o => o.Mapi.Enabled = enabled);
            using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
                { BaseAddress = server.Https };
            var message = new HttpRequestMessage(HttpMethod.Post, "/autodiscover/autodiscover.xml") { Content = new StringContent(request) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"alice@example.test:{TestServer.Password}")));
            message.Headers.Add("X-MapiHttpCapability", "1");
            var response = await client.SendAsync(message);
            var text = await response.Content.ReadAsStringAsync();
            if (!enabled)
            {
                Assert.DoesNotContain("mapiHttp", text);
                continue;
            }
            var xml = XDocument.Parse(text);
            Assert.Contains(xml.Descendants(), e => e.Name.LocalName == "Protocol" && (string?)e.Attribute("Type") == "mapiHttp");
            Assert.Contains("/mapi/emsmdb/?MailboxId=", text);

            using var outlook = new Outlook(server);
            var (code, _) = await outlook.PostAsync("/mapi/emsmdb/", "PING", []);
            Assert.Equal("0", code);
        }
    }

    // Reads a FastTransfer stream into markers and (property id, value) pairs, independently of the writer.
    private static List<(uint Marker, int Id, object? Value)> Read(byte[] stream)
    {
        var r = new MapiReader(stream);
        var result = new List<(uint, int, object?)>();
        uint[] markers = [0x40030003, 0x40040003, 0x40000003, 0x400E0003, 0x40120003, 0x40130003, 0x40140003, 0x402F0003, 0x40150003, 0x403A0003, 0x403B0003, 0x40010003, 0x40020003];
        while (r.Remaining > 0)
        {
            var tag = r.U32();
            if (markers.Contains(tag))
            {
                result.Add((tag, 0, null));
                continue;
            }
            var (type, id) = ((int)(tag & 0xFFFF), (int)(tag >> 16));
            if (id >= 0x8000)
            {
                r.Guid();
                if (r.U8() == 0) r.U32();
                else r.Unicode();
            }
            if (id == 0x4017) type = PropType.Binary;
            object value = type switch
            {
                PropType.Boolean => r.U16() != 0,
                PropType.Int16 => (short)r.U16(),
                PropType.Int32 => (int)r.U32(),
                PropType.Int64 or PropType.Time or PropType.Double => (long)r.U64(),
                PropType.Unicode => Encoding.Unicode.GetString(r.Bytes((int)r.U32())).TrimEnd('\0'),
                PropType.Binary => r.Bytes((int)r.U32()),
                _ => throw new InvalidOperationException($"type {type:X} of property {id:X}")
            };
            result.Add((0, id, value));
        }
        return result;
    }

    // Runs a synchronisation download with the state a cache already holds, in small pieces.
    private static async Task<List<(uint Marker, int Id, object? Value)>> SyncAsync(Outlook outlook, uint logon, ulong folder, int type,
        List<(uint Marker, int Id, object? Value)>? previous = null)
    {
        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(folder).U8(0)
            .U8(0x70).U8(0).U8(1).U8(2).U8(type).U8(1).U16(0x0029).U16(0).U32(5).U16(0)
            .ToArray(), logon, None, None);
        Answer(r, 0x02, 1);
        r.Bytes(2);
        Answer(r, 0x70, 2);
        foreach (var (id, tag) in new[] { (0x4017, 0x40170003u), (0x6796, 0x67960102u), (0x67DA, 0x67DA0102u), (0x67D2, 0x67D20102u) })
        {
            if (previous?.LastOrDefault(p => p.Id == id).Value is not byte[] held) continue;
            var (u, _) = await outlook.RunAsync(new MapiWriter()
                .U8(0x75).U8(0).U8(0).U32(tag).U32((uint)held.Length)
                .U8(0x76).U8(0).U8(0).U32((uint)held.Length).Bytes(held)
                .U8(0x77).U8(0).U8(0).ToArray(), handles[2]);
            Answer(u, 0x75, 0);
            Answer(u, 0x76, 0);
            Answer(u, 0x77, 0);
        }
        var stream = new MemoryStream();
        for (var i = 0; i < 2000; i++)
        {
            var (g, _) = await outlook.RunAsync(new MapiWriter().U8(0x4E).U8(0).U8(0).U16(200).ToArray(), handles[2]);
            Answer(g, 0x4E, 0);
            var status = g.U16();
            g.Bytes(5);
            stream.Write(g.Bytes(g.U16()));
            if (status == 3) return Read(stream.ToArray());
        }
        throw new InvalidOperationException("The stream did not end.");
    }

    [Fact]
    public async Task SynchronisesOnlyWhatChanged()
    {
        await using var server = await StartAsync();
        var user = server.User("alice");
        var inbox = server.Folder("alice", FolderType.Inbox);
        var one = server.Store.AddMessage(user.Id, inbox, TestServer.Message("One", new string('y', 3000)));
        var two = server.Store.AddMessage(user.Id, inbox, TestServer.Message("Two", attachment: [9, 9]));
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);

        var hierarchy = await SyncAsync(outlook, logon, folders[3], 2);
        Assert.Contains(hierarchy, p => p.Id == 0x3001 && (string)p.Value! == "Inbox");
        Assert.Contains(hierarchy, p => p.Id == 0x3001 && (string)p.Value! == "Calendar");
        Assert.DoesNotContain(await SyncAsync(outlook, logon, folders[3], 2, hierarchy), p => p.Marker == 0x40120003);

        var first = await SyncAsync(outlook, logon, folders[4], 1);
        Assert.Equal(2, first.Count(p => p.Marker == 0x40120003));
        Assert.Contains(first, p => p.Id == 0x1000 && ((string)p.Value!).StartsWith("yyyy"));
        Assert.Contains(first, p => p.Id == 0x3701);
        Assert.Equal(0x40140003u, first[^1].Marker);

        // Nothing new: nothing is sent.
        var again = await SyncAsync(outlook, logon, folders[4], 1, first);
        Assert.DoesNotContain(again, p => p.Marker is 0x40120003 or 0x40130003 or 0x402F0003);

        // One read, one deleted, one new: exactly those are reported.
        server.Store.SetRead(user.Id, one, true);
        server.Store.DeleteMessage(user.Id, two);
        server.Store.AddMessage(user.Id, inbox, TestServer.Message("Three"));
        var changed = await SyncAsync(outlook, logon, folders[4], 1, again);
        Assert.Equal("Three", Assert.Single(changed, p => p.Id == 0x0037).Value);
        Assert.Contains(changed, p => p.Marker == 0x40130003);
        Assert.Contains(changed, p => p.Id == 0x67E5);
        Assert.Contains(changed, p => p.Id == 0x402D);
    }

    [Fact]
    public async Task StoresAnAppointmentOutlookWritesAndShowsItToOthers()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, folders) = await LogonAsync(outlook);
        var calendar = server.Store.FolderOfType(server.User("alice").Id, FolderType.Calendar);

        // Outlook asks which numbers this mailbox uses for the calendar's named properties.
        var appointment = new Guid("00062002-0000-0000-c000-000000000046");
        var names = new MapiWriter().U8(0x56).U8(0).U8(0).U8(2).U16(3);
        foreach (var lid in new uint[] { 0x820D, 0x820E, 0x8208 }) names.U8(0).Guid(appointment).U32(lid);
        var (n, _) = await outlook.RunAsync(names.ToArray(), logon);
        Answer(n, 0x56, 0);
        Assert.Equal(3, n.U16());
        var (start, end, location) = (n.U16(), n.U16(), n.U16());

        var at = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        var values = new MapiWriter().U16(4)
            .U32((uint)(start << 16 | 0x40)).U64((ulong)at.ToFileTimeUtc())
            .U32((uint)(end << 16 | 0x40)).U64((ulong)at.AddHours(1).ToFileTimeUtc())
            .U32((uint)(location << 16 | 0x1F)).Unicode("Room 1")
            .U32(SubjectTag).Unicode("Review");
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(MapiMailbox.FolderId(calendar.Id)).U8(0)
            .U8(0x0A).U8(0).U8(1).U16(values.Length).Bytes(values.ToArray())
            .U8(0x0C).U8(0).U8(1).U8(1).U8(0)
            .ToArray(), logon, None);
        Answer(r, 0x06, 1);
        r.U8();
        Answer(r, 0x0A, 1);
        r.U16();
        Answer(r, 0x0C, 1);

        var item = Assert.Single(server.Store.Items(server.User("alice").Id, calendar.Id));
        var stored = RJLP.MailServer.Eas.PimData.Parse(item.Data);
        string Field(string name) => stored.Single(f => f.Name == "Calendar:" + name).Value;
        Assert.Equal("Review", Field("Subject"));
        Assert.Equal("Room 1", Field("Location"));
        Assert.Equal("20270301T100000Z", Field("StartTime"));

        // Bob asks when alice is free.
        using var bob = new Outlook(server, "bob");
        var (status, text) = await bob.SoapAsync("""
            <GetUserAvailabilityRequest xmlns="http://schemas.microsoft.com/exchange/services/2006/messages"
                xmlns:t="http://schemas.microsoft.com/exchange/services/2006/types">
              <t:TimeZone><t:Bias>-60</t:Bias></t:TimeZone>
              <MailboxDataArray><t:MailboxData><t:Email><t:Address>alice@example.test</t:Address></t:Email></t:MailboxData></MailboxDataArray>
              <t:FreeBusyViewOptions><t:TimeWindow><t:StartTime>2027-03-01T00:00:00</t:StartTime><t:EndTime>2027-03-02T00:00:00</t:EndTime></t:TimeWindow>
                <t:MergedFreeBusyIntervalInMinutes>60</t:MergedFreeBusyIntervalInMinutes></t:FreeBusyViewOptions>
            </GetUserAvailabilityRequest>
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("<t:StartTime>2027-03-01T11:00:00</t:StartTime>", text); // an hour ahead of UTC, as asked
        Assert.Contains(new string('0', 11) + "2" + new string('0', 12), text);
        Assert.DoesNotContain("Review", text);
    }

    [Fact]
    public async Task SetsAndReadsOutOfOffice()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (status, _) = await outlook.SoapAsync("""
            <SetUserOofSettingsRequest xmlns="http://schemas.microsoft.com/exchange/services/2006/messages"
                xmlns:t="http://schemas.microsoft.com/exchange/services/2006/types">
              <t:UserOofSettings><t:OofState>Enabled</t:OofState><t:ExternalAudience>Known</t:ExternalAudience>
                <t:InternalReply><t:Message>&lt;html&gt;&lt;body&gt;&lt;p&gt;Away &amp;amp; back soon&lt;/p&gt;&lt;/body&gt;&lt;/html&gt;</t:Message></t:InternalReply>
              </t:UserOofSettings>
            </SetUserOofSettingsRequest>
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        var saved = RJLP.MailServer.Mail.OofSettings.Load(server.Store, server.User("alice").Id);
        Assert.Equal((1, "Away & back soon", true, true), (saved.State, saved.InternalMessage, saved.External, saved.KnownOnly));
        var (_, text) = await outlook.SoapAsync(
            "<GetUserOofSettingsRequest xmlns=\"http://schemas.microsoft.com/exchange/services/2006/messages\"/>");
        Assert.Contains(">Enabled<", text);
        Assert.Contains("Away &amp; back soon", text);
    }

    [Theory]
    [InlineData(0, 2, 0, 0)]
    [InlineData(1, 1, 42, 0)]   // Monday, Wednesday, Friday
    [InlineData(2, 1, 0, 0)]
    [InlineData(3, 1, 2, 5)]    // the last Monday of each month
    public void KeepsRepeatsThroughOutlooksForm(int type, int interval, int weekdays, int week)
    {
        static RJLP.MailServer.Wbxml.WbxmlNode C(string name, object value) => new("Calendar:" + name, value);
        var start = new DateTime(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        var rule = new RJLP.MailServer.Wbxml.WbxmlNode("Calendar:Recurrence", C("Type", type), C("Interval", interval));
        if (type is 1 or 3) rule.Add(C("DayOfWeek", weekdays));
        if (type == 3) rule.Add(C("WeekOfMonth", week));
        if (type == 2) rule.Add(C("DayOfMonth", 1));
        rule.Add(C("Occurrences", 6));
        var skipped = new RJLP.MailServer.Wbxml.WbxmlNode("Calendar:Exception", C("Deleted", 1), C("ExceptionStartTime", "20270503T090000Z"));
        var moved = new RJLP.MailServer.Wbxml.WbxmlNode("Calendar:Exception", C("ExceptionStartTime", "20270301T090000Z"),
            C("StartTime", "20270302T140000Z"), C("EndTime", "20270302T150000Z"), C("Subject", "Moved"));
        List<RJLP.MailServer.Wbxml.WbxmlNode> fields = [rule, new("Calendar:Exceptions", [skipped, moved])];

        var bytes = MapiRecurrence.Write(fields, start, start.AddHours(1), TimeZoneInfo.Utc)!;
        var back = MapiRecurrence.Read(bytes, TimeZoneInfo.Utc);
        var copy = back[0];
        Assert.Equal(type, copy.Int("Calendar:Type"));
        Assert.Equal(interval, copy.Int("Calendar:Interval"));
        if (type is 1 or 3) Assert.Equal(weekdays, copy.Int("Calendar:DayOfWeek"));
        if (type == 3) Assert.Equal(week, copy.Int("Calendar:WeekOfMonth"));
        Assert.Equal(6, copy.Int("Calendar:Occurrences"));
        var exceptions = back[1].Children;
        Assert.Contains(exceptions, e => e.Str("Calendar:Subject") == "Moved" && e.Str("Calendar:StartTime") == "20270302T140000Z");
        Assert.Contains(exceptions, e => e.Str("Calendar:Deleted") == "1" && e.Str("Calendar:ExceptionStartTime") == "20270503T090000Z");
    }

    [Fact]
    public void ReadsIdSetsInEveryEncoding()
    {
        var replica = Guid.NewGuid();
        // Five bytes pushed, a bit mask (1, 2 and 4), popped, then a plain range of 16 to 20.
        byte[] data = [.. replica.ToByteArray(), 5, 0, 0, 0, 0, 0, 0x42, 1, 0x05, 0x50, 0x52, 0, 0, 0, 0, 0, 16, 0, 0, 0, 0, 0, 20, 0];
        var set = IdSet.Parse(data);
        foreach (var value in new ulong[] { 1, 2, 4, 16, 20 }) Assert.True(set.Contains(replica, value));
        foreach (var value in new ulong[] { 3, 5, 15, 21 }) Assert.False(set.Contains(replica, value));
        Assert.True(IdSet.Parse(set.Serialize()).Contains(replica, 18));
    }

    [Fact]
    public void ExpandsCompressedBuffers()
    {
        // Three literal bytes, then a match of nine bytes starting three back, then the end mark.
        byte[] compressed = [0x00, 0x00, 0x00, 0x10, (byte)'a', (byte)'b', (byte)'c', 0x16, 0x00];
        Assert.Equal("abcabcabcabc", Encoding.ASCII.GetString(RpcBuffer.Decompress(compressed, 12)));
        // A long match: length 7 in the metadata, the rest in the shared half byte and a further byte.
        byte[] longer = [0x00, 0x00, 0x00, 0x40, (byte)'z', 0x07, 0x00, 0x0F, 5];
        Assert.Equal(new string('z', 31), Encoding.ASCII.GetString(RpcBuffer.Decompress(longer, 31)));
    }
}
