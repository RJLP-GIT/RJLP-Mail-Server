using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using Microsoft.Extensions.Logging;

namespace MailServerTests;

/// <summary>Importing mail, the log and its levels, and address suggestions for groups.</summary>
public sealed class ImportAndLogTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        var address = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        _admin.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        var setup = await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = "administrator pass", token });
        setup.EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> ImportAsync(string name, byte[] data, string user = "alice")
    {
        var response = await _admin.PostAsync($"/api/users/{_server.User(user).Id}/import?name={name}", new ByteArrayContent(data));
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
    }

    private List<MessageInfo> In(string folder) => _server.Store.Messages(_server.User("alice").Id,
        _server.Store.Folders(_server.User("alice").Id).Single(f => f.Name == folder).Id);

    private static int Number(JsonElement result, string name) => result.GetProperty(name).GetInt32();

    [Fact]
    public async Task ImportsEmailFilesAndArchivesWithoutDuplicates()
    {
        var one = Encoding.ASCII.GetBytes("From: carol@remote.test\r\nTo: alice@example.test\r\nSubject: Old news\r\n" +
            "Date: Tue, 03 Mar 2020 10:00:00 +0000\r\n\r\nFrom the archive.\r\n");
        var first = await ImportAsync("old.eml", one);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(1, Number(first.Body, "imported"));
        Assert.Equal(1, Number((await ImportAsync("old.eml", one)).Body, "duplicates"));
        var stored = Assert.Single(In("Inbox"));
        Assert.Equal(2020, stored.Received.Year);

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = archive.CreateEntry("Projects/2020/a.eml").Open()) entry.Write(one);
            using (var entry = archive.CreateEntry("../../Sent Items/b.eml").Open()) entry.Write(one);
            using (var entry = archive.CreateEntry("broken.eml").Open()) entry.Write("not a message at all"u8);
        }
        var result = (await ImportAsync("mail.zip", zip.ToArray())).Body;
        Assert.Equal(2, Number(result, "imported"));
        Assert.Equal(1, Number(result, "failed"));
        Assert.Single(In("2020"));
        // Path tricks in an archive only ever name mailbox folders.
        Assert.Contains(_server.Store.Folders(_server.User("alice").Id), f => f.Name == "Imported");

        Assert.Equal(HttpStatusCode.BadRequest, (await ImportAsync("mailbox.ost", one)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportAsync("notes.txt", one)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportAsync("fake.pst", new byte[2000])).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ImportAsync("short.pst", "!BDN"u8.ToArray())).Status);
        Assert.Empty(Directory.GetFiles(_server.Options.DataDirectory, "import-*.tmp"));
    }

    [Fact]
    public async Task ImportsAnOutlookDataFile()
    {
        var file = MinimalPst("Inbox", "From a PST", "Kept in Outlook for years.");
        var result = await ImportAsync("archive.pst", file);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(1, Number(result.Body, "imported"));
        var message = Assert.Single(In("Inbox"));
        Assert.Equal("From a PST", message.Subject);
        Assert.Contains("dave@remote.test", message.From);
        Assert.True(message.Read);
        Assert.Contains("Kept in Outlook", Encoding.UTF8.GetString(_server.Store.GetRaw(_server.User("alice").Id, message.Id)!));
        Assert.Equal(1, Number((await ImportAsync("archive.pst", file)).Body, "duplicates"));

        // A damaged file is reported, never a server fault.
        var random = new Random(7);
        for (var i = 0; i < 200; i++)
        {
            var damaged = (byte[])file.Clone();
            for (var n = 0; n < 4; n++) damaged[random.Next(24, damaged.Length)] = (byte)random.Next(256);
            var status = (await ImportAsync("archive.pst", damaged)).Status;
            Assert.True(status is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"round {i}: {status}");
        }
    }

    [Fact]
    public async Task RecordsFailedSignInsApartFromServerEventsAtTheChosenLevel()
    {
        var auth = _server.App.Services.GetService(typeof(Authenticator)) as Authenticator;
        Assert.Null(auth!.Authenticate("alice@example.test", "wrong password", IPAddress.Loopback, Protocol.Imap));

        async Task<List<JsonElement>> Logs(string query) =>
            (await _admin.GetFromJsonAsync<JsonElement>("/api/logs?" + query)).GetProperty("entries").EnumerateArray().ToList();
        static string Message(JsonElement e) => e.GetProperty("message").GetString()!;

        var mailbox = await Logs("kind=mailbox");
        Assert.Contains(mailbox, e => Message(e).StartsWith("Failed Imap sign-in") && e.GetProperty("mailbox").GetString() == "alice@example.test");
        Assert.DoesNotContain(await Logs("kind=system"), e => Message(e).Contains("alice@example.test"));
        Assert.DoesNotContain(await Logs("kind=mailbox&level=Error"), e => Message(e).StartsWith("Failed"));
        Assert.DoesNotContain(await Logs(""), e => Message(e).Contains("wrong password"));

        Assert.NotNull(auth.Authenticate("alice@example.test", TestServer.Password, IPAddress.Loopback, Protocol.Imap));
        Assert.DoesNotContain(await Logs("q=signed+in+over"), e => e.GetProperty("level").GetString() == "Debug");

        (await _admin.PostAsJsonAsync("/api/logs/level", new { level = "Debug" })).EnsureSuccessStatusCode();
        auth.Authenticate("alice@example.test", TestServer.Password, IPAddress.Loopback, Protocol.Imap);
        Assert.Contains(await Logs("q=signed+in+over"), e => e.GetProperty("level").GetString() == "Debug");
        Assert.Contains("\"Debug\"", File.ReadAllText(_server.Options.ConfigFile));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/logs/level", new { level = "Trace" })).StatusCode);
    }

    [Fact]
    public async Task SuggestsMailboxesListsAliasesAndContacts()
    {
        var bob = _server.User("bob");
        _server.Store.AddAlias("alina@example.test", bob.Id);
        _server.Store.SaveGroup(0, "Allotment club", "allotment@example.test", PostPolicy.Anyone, []);
        _server.Store.AddItem(bob.Id, _server.Folder("bob", FolderType.Contacts), PimData.Serialize(
        [
            new WbxmlNode("Contacts:FirstName", "Alfred"), new WbxmlNode("Contacts:Email1Address", "\"Alfred\" <alfred@remote.test>")
        ]));

        var found = (await _admin.GetFromJsonAsync<JsonElement>("/api/addresses?q=al")).EnumerateArray()
            .ToDictionary(e => e.GetProperty("address").GetString()!, e => e.GetProperty("kind").GetString());
        Assert.Equal("mailbox", found["alice@example.test"]);
        Assert.Equal("alias", found["alina@example.test"]);
        Assert.Equal("list", found["allotment@example.test"]);
        Assert.Equal("contact", found["alfred@remote.test"]);
        Assert.Equal(0, (await _admin.GetFromJsonAsync<JsonElement>("/api/addresses?q=")).GetArrayLength());
    }

    // ---- the smallest Outlook data file with one folder and one message, unencrypted Unicode layout ----

    private static byte[] MinimalPst(string folder, string subject, string body)
    {
        static byte[] Text(string value) => Encoding.Unicode.GetBytes(value);
        var folderProperties = PropertyList((0x3001, 0x1F, Text(folder)));
        var messageProperties = PropertyList((0x001A, 0x1F, Text("IPM.Note")), (0x0037, 0x1F, Text(subject)),
            (0x0C1A, 0x1F, Text("Dave")), (0x0C1F, 0x1F, Text("dave@remote.test")), (0x0E06, 0x40, BitConverter.GetBytes(new DateTime(2019, 5, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc())),
            (0x0E07, 3, BitConverter.GetBytes(1)), (0x1000, 0x1F, Text(body)));

        var file = new byte[4096];
        "!BDN"u8.CopyTo(file);
        void U16(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at), (ushort)value);
        void U64(int at, long value) => BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(at), value);
        U16(10, 23);
        U64(224, 1024); // node index page
        U64(240, 1536); // block index page

        const int folderAt = 2048, messageAt = 2560;
        folderProperties.CopyTo(file, folderAt);
        messageProperties.CopyTo(file, messageAt);

        void Page(int at, int entries, int size)
        {
            file[at + 488] = (byte)entries;
            file[at + 490] = (byte)size;
        }
        Page(1024, 2, 32);
        U64(1024, 0x8022); U64(1032, 4); U64(1048, 0x122); // folder: id, data block, parent
        U64(1056, 0x200004); U64(1064, 8); U64(1080, 0x8022);
        Page(1536, 2, 24);
        U64(1536, 4); U64(1544, folderAt); U16(1552, folderProperties.Length);
        U64(1560, 8); U64(1568, messageAt); U16(1576, messageProperties.Length);
        return file;
    }

    /// <summary>A heap holding a property list: allocation 1 is the header, 2 the records, then one per large value.</summary>
    private static byte[] PropertyList(params (int Id, int Type, byte[] Value)[] properties)
    {
        var records = new MemoryStream();
        var large = new List<byte[]>();
        foreach (var (id, type, value) in properties)
        {
            records.Write(BitConverter.GetBytes((ushort)id));
            records.Write(BitConverter.GetBytes((ushort)type));
            if (type == 3) records.Write(value);
            else
            {
                large.Add(value);
                records.Write(BitConverter.GetBytes((large.Count + 2) << 5));
            }
        }
        List<byte[]> allocations = [[0xB5, 2, 6, 0, 0x40, 0, 0, 0], records.ToArray(), .. large];

        var heap = new MemoryStream();
        heap.Write([0, 0, 0xEC, 0xBC, 0x20, 0, 0, 0, 0, 0, 0, 0]);
        var offsets = new List<int> { (int)heap.Length };
        foreach (var allocation in allocations)
        {
            heap.Write(allocation);
            offsets.Add((int)heap.Length);
        }
        var map = (int)heap.Length;
        heap.Write(BitConverter.GetBytes((ushort)allocations.Count));
        heap.Write(BitConverter.GetBytes((ushort)0));
        foreach (var offset in offsets) heap.Write(BitConverter.GetBytes((ushort)offset));
        var result = heap.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(result, (ushort)map);
        return result;
    }
}
