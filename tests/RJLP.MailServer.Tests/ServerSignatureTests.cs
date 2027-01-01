using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace MailServerTests;

/// <summary>Company signatures added by the server to mail from phones and mail programs.</summary>
public sealed class ServerSignatureTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        var id = _server.Store.SaveSignatureTemplate(0, "Standard", "<div><b>{DisplayName}</b></div><div>Acme</div>");
        _server.Store.AssignSignature(new SignatureAssignment("all", 0, id, true));
        _server.Store.SetSignsOnServer(true);
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private User Alice => _server.User("alice");

    private static MimeMessage Letter(string? text, string? html = null, string subject = "Hello")
    {
        var message = new MimeMessage { Subject = subject };
        message.From.Add(MailboxAddress.Parse("alice@example.test"));
        message.To.Add(MailboxAddress.Parse("bob@example.test"));
        var body = new BodyBuilder { TextBody = text, HtmlBody = html };
        message.Body = body.ToMessageBody();
        return message;
    }

    private bool Sign(MimeMessage message) => ServerSignature.Apply(_server.Store, Alice, message);

    [Fact]
    public void SignsBelowWhatWasWrittenAndAboveWhatIsQuoted()
    {
        using var message = Letter("Yes.\r\n\r\n> earlier words", "<body><div>Yes.</div><blockquote>earlier words</blockquote></body>", "Re: Hello");
        Assert.True(Sign(message));
        var text = message.TextBody!.ReplaceLineEndings("\n");
        Assert.Equal("Yes.\n\nalice\nAcme\n\n> earlier words", text.TrimEnd());
        Assert.Contains("<div>Yes.</div><div><br><div><b>alice</b></div><div>Acme</div></div><blockquote>", message.HtmlBody);
        // Once is enough.
        Assert.False(Sign(message));
    }

    [Fact]
    public void LeavesAloneWhatItShouldNotChange()
    {
        using var automatic = Letter("Away");
        automatic.Headers.Add("Auto-Submitted", "auto-replied");
        Assert.False(Sign(automatic));

        using var signed = Letter("Secret");
        signed.Body = new Multipart("signed") { signed.Body! };
        Assert.False(Sign(signed));

        using var invitation = Letter("Meet");
        invitation.Body = new Multipart("alternative") { invitation.Body!, new TextPart("calendar") { Text = "BEGIN:VCALENDAR" } };
        Assert.False(Sign(invitation));

        var raw = TestServer.Message("Hello");
        _server.Store.SetSignsOnServer(false);
        Assert.Same(raw, ServerSignature.Apply(_server.Store, Alice, raw));
    }

    [Fact]
    public void CarriesPicturesAsPartsOfTheMessage()
    {
        var id = _server.Store.SaveSignatureTemplate(0, "Logo", "<div><img src=\"data:image/png;base64,iVBORw0KGgo=\"></div><div>Acme</div>");
        _server.Store.AssignSignature(new SignatureAssignment("user", Alice.Id, id, true));
        using var message = Letter("Hi", "<div>Hi</div>");
        Assert.True(Sign(message));
        Assert.DoesNotContain("data:image", message.HtmlBody);
        var picture = Assert.Single(message.BodyParts.OfType<MimePart>(), p => p.ContentType.IsMimeType("image", "png"));
        Assert.Contains("cid:" + picture.ContentId, message.HtmlBody);
    }

    [Fact]
    public async Task SignsWhatAPhoneSends()
    {
        using var phone = new Phone(_server);
        await phone.ProvisionAsync();
        using var message = Letter("From my phone");
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        await phone.CallAsync(Phone.N("ComposeMail:SendMail", Phone.N("ComposeMail:ClientId", "1"), Phone.N("ComposeMail:SaveInSentItems"),
            new WbxmlNode("ComposeMail:Mime") { Opaque = stream.ToArray() }));

        foreach (var (user, folder) in new[] { ("bob", FolderType.Inbox), ("alice", FolderType.Sent) })
        {
            var id = Assert.Single(_server.Store.Messages(_server.User(user).Id, _server.Folder(user, folder))).Id;
            using var received = MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(_server.User(user).Id, id)!));
            Assert.Contains("Acme", received.TextBody);
        }
    }
}
