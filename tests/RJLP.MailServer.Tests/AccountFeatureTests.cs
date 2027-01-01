using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

public sealed class AccountFeatureTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(o =>
    {
        o.Security.ApproveDevices = true;
        o.Security.PasswordReset = true;
        o.Monitoring.Token = new string('m', 24);
    });

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private HttpClient Client() => new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        { BaseAddress = _server.Https };

    private int Inbox(string user) => _server.Store.Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox)).Count;

    [Fact]
    public void PlusAddressesAndCatchAllsDeliverButDoNotIdentify()
    {
        var delivery = _server.App.Services.GetRequiredService<Delivery>();
        delivery.Route("x@remote.test", ["alice+shop@example.test"], TestServer.Message("Plus"));
        Assert.Equal(1, Inbox("alice"));
        Assert.Null(_server.Store.FindRecipient("alice+shop@example.test"));
        Assert.Null(delivery.Mailbox("nobody@example.test"));

        _server.Options.Addresses.CatchAll = ["example.test=bob@example.test"];
        delivery.Route("x@remote.test", ["nobody@example.test"], TestServer.Message("Caught"));
        Assert.Equal(1, Inbox("bob"));
        Assert.Null(delivery.Mailbox("nobody@elsewhere.test"));

        _server.Options.Addresses.PlusAddressing = false;
        _server.Options.Addresses.CatchAll = [];
        Assert.Null(delivery.Mailbox("alice+shop@example.test"));
    }

    [Fact]
    public async Task ANewPhoneWaitsUntilItIsAllowed()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("alice@example.test:" + TestServer.Password)));
        Task<HttpResponseMessage> Sync()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/Microsoft-Server-ActiveSync?Cmd=FolderSync&DeviceId=PHONE1&DeviceType=iPhone")
                { Content = new ByteArrayContent([]) };
            request.Headers.Add("MS-ASProtocolVersion", "14.1");
            return client.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Sync()).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Sync()).StatusCode);
        Assert.Equal(1, Inbox("alice")); // told once

        var alice = _server.User("alice").Id;
        Assert.True(_server.Store.ApproveDevice(alice, "PHONE1"));
        Assert.NotEqual(HttpStatusCode.Forbidden, (await Sync()).StatusCode);
    }

    [Fact]
    public async Task AForgottenPasswordIsResetOnceByLink()
    {
        var store = _server.Store;
        var alice = _server.User("alice").Id;
        using var client = Client();
        FormUrlEncodedContent Form(params (string, string)[] values) => new(values.ToDictionary(v => v.Item1, v => v.Item2));

        await client.PostAsync("/reset", Form(("email", "alice@example.test")));
        Assert.Empty(store.DueQueue(10)); // nowhere to send it yet

        store.SetRecoveryAddress(alice, "alice@home.test");
        await client.PostAsync("/reset", Form(("email", "alice@example.test")));
        var sent = Assert.Single(store.DueQueue(10));
        Assert.Equal("alice@home.test", sent.Recipient);
        using var mail = MimeMessage.Load(new MemoryStream(sent.Raw));
        var token = mail.TextBody.Split("/reset/")[1].Split('\n')[0].Trim();

        const string next = "a different long password 9";
        var differ = await client.PostAsync($"/reset/{token}", Form(("password", next), ("again", "something else")));
        Assert.Contains("differ", await differ.Content.ReadAsStringAsync());
        var done = await client.PostAsync($"/reset/{token}", Form(("password", next), ("again", next)));
        Assert.Contains("is changed", await done.Content.ReadAsStringAsync());
        Assert.True(Passwords.Verify(next, _server.User("alice").PasswordHash));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reset/{token}")).StatusCode);
    }

    [Fact]
    public async Task FiguresNeedTheToken()
    {
        using var client = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/metrics")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Options.Monitoring.Token);
        var text = await client.GetStringAsync("/metrics");
        Assert.Contains("\nrjlp_mail_mailboxes 2\n", text);
        Assert.Contains("rjlp_mail_certificate_days_left", text);
    }

    [Fact]
    public void WordsInsideAttachmentsAreFound()
    {
        var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            writer.Write("<w:document><w:p><w:r><w:t>quarter</w:t></w:r><w:r><w:t>master</w:t></w:r></w:p></w:document>");

        var page = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 700 Td (Invoice for scaffolding) Tj [(pin)-20(eapple)] TJ ET");
        var packed = new MemoryStream();
        using (var deflate = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) deflate.Write(page);
        var pdf = new MemoryStream();
        pdf.Write(Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Filter /FlateDecode >>\nstream\n"));
        pdf.Write(packed.ToArray());
        pdf.Write(Encoding.ASCII.GetBytes("\nendstream\nendobj\n%%EOF"));

        using var message = new MimeMessage { Subject = "Files" };
        var body = new BodyBuilder { TextBody = "see attached" };
        body.Attachments.Add("report.docx", zipped.ToArray());
        body.Attachments.Add("bill.pdf", pdf.ToArray());
        body.Attachments.Add("broken.xlsx", [1, 2, 3]);
        message.Body = body.ToMessageBody();
        var text = AttachmentText.Of(message);
        foreach (var word in new[] { "quartermaster", "scaffolding", "pineapple", "broken.xlsx" }) Assert.Contains(word, text);
    }
}
