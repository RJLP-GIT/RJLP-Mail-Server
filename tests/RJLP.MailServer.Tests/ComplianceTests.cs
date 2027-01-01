using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

public sealed class ComplianceTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(o =>
    {
        o.Mapi.Enabled = true;
        o.Mapi.OfflineAddressBook = true;
    });

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Delivery Delivery => _server.App.Services.GetRequiredService<Delivery>();

    private List<MimeMessage> Inbox(string user) =>
        _server.Store.Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox))
            .Select(m => MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(_server.User(user).Id, m.Id)!))).ToList();

    // The smallest TNEF stream holding one attached file (MS-OXTNEF).
    private static byte[] Tnef(string name, byte[] content)
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write(0x223E9F78u);
        writer.Write((ushort)1);
        void Attribute(byte level, uint id, byte[] data)
        {
            writer.Write(level);
            writer.Write(id);
            writer.Write(data.Length);
            writer.Write(data);
            writer.Write((ushort)data.Sum(b => b));
        }
        Attribute(1, 0x00089006, [0, 0, 1, 0]);
        var rendering = new byte[14];
        rendering[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(rendering.AsSpan(2), -1);
        Attribute(2, 0x00069002, rendering);
        Attribute(2, 0x00018010, [.. Encoding.ASCII.GetBytes(name), 0]);
        Attribute(2, 0x0006800F, content);
        return stream.ToArray();
    }

    [Fact]
    public void UnpacksWinmailDatIntoOrdinaryAttachments()
    {
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("carol@remote.test"));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        message.Subject = "From Outlook";
        message.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "See attached" },
            new MimePart("application", "ms-tnef")
            {
                Content = new MimeContent(new MemoryStream(Tnef("report.txt", "the figures"u8.ToArray()))),
                ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                FileName = "winmail.dat"
            }
        };
        var raw = new MemoryStream();
        message.WriteTo(raw);

        Delivery.Route("carol@remote.test", ["alice@example.test"], raw.ToArray());

        var stored = Assert.Single(Inbox("alice"));
        var file = Assert.IsAssignableFrom<MimePart>(Assert.Single(stored.Attachments));
        Assert.Equal("report.txt", file.FileName);
        var content = new MemoryStream();
        file.Content.DecodeTo(content);
        Assert.Equal("the figures", Encoding.UTF8.GetString(content.ToArray()));
        Assert.Equal("See attached", stored.TextBody.Trim());

        // Damaged data is left as it came.
        var broken = TestServer.Message("winmail.dat", "ms-tnef");
        Assert.Same(broken, Winmail.Unpack(broken));
    }

    [Fact]
    public void JournalsEveryRecipientIncludingHiddenOnes()
    {
        _server.Options.Compliance.JournalMailbox = "bob@example.test";
        Delivery.Route("carol@remote.test", ["alice@example.test", "hidden@elsewhere.test"],
            TestServer.Message("Plans", to: "alice@example.test"));

        var report = Assert.Single(Inbox("bob"));
        Assert.Equal("Plans", report.Subject);
        Assert.Contains("Sender: carol@remote.test", report.TextBody);
        Assert.Contains("Recipient: hidden@elsewhere.test", report.TextBody);
        Assert.Equal("Plans", Assert.Single(report.Attachments.OfType<MessagePart>()).Message.Subject);
        Assert.Single(Inbox("alice"));
    }

    [Fact]
    public async Task ADelegateSendsOnBehalfAndIsNamedAsSender()
    {
        var store = _server.Store;
        long alice = _server.User("alice").Id, bob = _server.User("bob").Id;
        Assert.False(store.CanSendAs(alice, "bob@example.test"));
        store.SaveShare(bob, alice, null, Access.None, Access.None, Access.None, sendAs: false, onBehalf: true);
        Assert.True(store.CanSendAs(alice, "bob@example.test"));

        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", _server.Smtp.SubmissionPort, SecureSocketOptions.StartTls);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        await client.SendAsync(MimeMessage.Load(new MemoryStream(
            TestServer.Message("For the boss", from: "bob@example.test", to: "alice@example.test"))));

        var received = Assert.Single(Inbox("alice"));
        Assert.Equal("bob@example.test", received.From.Mailboxes.Single().Address);
        Assert.Equal("alice@example.test", received.Sender.Address);

        // Permission to send as the mailbox does not add the name.
        store.SaveShare(bob, alice, null, Access.None, Access.None, Access.None, sendAs: true, onBehalf: true);
        Assert.False(store.OnlyOnBehalf(alice, bob));
    }

    [Fact]
    public void ADelegateIsToldOfInvitationsWithoutBeingAskedToAnswer()
    {
        _server.Store.SaveShare(_server.User("alice").Id, _server.User("bob").Id, null, Access.None, Access.Write,
            Access.None, sendAs: false, invitations: true);
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("carol@remote.test"));
        message.To.Add(MailboxAddress.Parse("alice@example.test"));
        message.Subject = "Review";
        var calendar = new TextPart("calendar")
        {
            Text = "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:review-1\r\nSUMMARY:Review\r\n" +
                   "DTSTART:20310102T100000Z\r\nDTEND:20310102T110000Z\r\nORGANIZER:mailto:carol@remote.test\r\n" +
                   "ATTENDEE:mailto:alice@example.test\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n"
        };
        calendar.ContentType.Parameters["method"] = "REQUEST";
        message.Body = calendar;
        var raw = new MemoryStream();
        message.WriteTo(raw);

        Delivery.Route("carol@remote.test", ["alice@example.test"], raw.ToArray());

        var note = Assert.Single(Inbox("bob"));
        Assert.StartsWith("Invitation for ", note.Subject);
        Assert.Single(note.Attachments.OfType<MessagePart>());
        Assert.DoesNotContain(note.BodyParts.OfType<TextPart>(), p => p.ContentType.IsMimeType("text", "calendar"));
    }

    [Fact]
    public async Task OffersAnOfflineAddressBookThatMatchesItsManifest()
    {
        _server.Store.SaveGroup(0, "Staff", "staff@example.test", PostPolicy.Members, ["alice@example.test"]);
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
            { BaseAddress = _server.Https };
        var url = $"/OAB/{OfflineAddressBook.Id(_server.Store)}/";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url + "oab.xml")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("alice@example.test:" + TestServer.Password)));

        async Task<(int Sequence, byte[] Data)> Fetch()
        {
            var manifest = XDocument.Parse(await client.GetStringAsync(url + "oab.xml"));
            var full = manifest.Descendants("Full").Single();
            var packed = await client.GetByteArrayAsync(url + full.Value);
            Assert.Equal(packed.Length, (int)full.Attribute("size")!);
            Assert.Equal(Convert.ToHexString(SHA1.HashData(packed)).ToLowerInvariant(), (string)full.Attribute("SHA")!);
            var template = manifest.Descendants("Template").Single().Value;
            Assert.NotEmpty(await client.GetByteArrayAsync(url + template));

            uint At(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            Assert.Equal((3u, 1u), (At(packed, 0), At(packed, 4)));
            var data = new MemoryStream();
            for (var at = 16; at < packed.Length;)
            {
                var size = (int)At(packed, at + 4);
                Assert.Equal(At(packed, at + 12), OfflineAddressBook.Crc(packed.AsSpan(at + 16, size)));
                data.Write(packed, at + 16, size);
                at += 16 + size;
            }
            var bytes = data.ToArray();
            Assert.Equal(bytes.Length, (int)full.Attribute("uncompressedsize")!);
            Assert.Equal(0x20u, At(bytes, 0));
            Assert.Equal(At(bytes, 4), OfflineAddressBook.Crc(bytes.AsSpan(12)));

            // The records fill the file exactly: after the table and the header record, one for each entry.
            var offset = 12 + (int)At(bytes, 12);
            offset += (int)At(bytes, offset);
            var count = 0;
            for (; offset < bytes.Length; count++) offset += (int)At(bytes, offset);
            Assert.Equal(bytes.Length, offset);
            Assert.Equal((int)At(bytes, 8), count);
            return ((int)full.Attribute("seq")!, bytes);
        }

        var first = await Fetch();
        Assert.Contains("staff@example.test", Encoding.UTF8.GetString(first.Data));
        Assert.Equal(first.Sequence, (await Fetch()).Sequence); // unchanged, so not fetched again

        _server.Store.SaveGroup(0, "Sales", "sales@example.test", PostPolicy.Members, ["bob@example.test"]);
        var next = await Fetch();
        Assert.Equal(first.Sequence + 1, next.Sequence);
        Assert.Contains("sales@example.test", Encoding.UTF8.GetString(next.Data));
    }
}
