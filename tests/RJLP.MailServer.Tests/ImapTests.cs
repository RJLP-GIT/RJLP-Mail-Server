using RJLP.MailServer.Imap;
using RJLP.MailServer.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>IMAP, driven by MailKit as a real client would.</summary>
public sealed class ImapTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private ImapServer Imap => _server.App.Services.GetRequiredService<ImapServer>();

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<ImapClient> ConnectAsync(bool implicitTls = false)
    {
        var client = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 20_000 };
        await client.ConnectAsync("127.0.0.1", implicitTls ? Imap.TlsPort : Imap.Port,
            implicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        return client;
    }

    [Fact]
    public async Task RefusesPasswordsBeforeTlsAndWrongOnes()
    {
        using var plain = new ImapClient { Timeout = 20_000 };
        await plain.ConnectAsync("127.0.0.1", Imap.Port, SecureSocketOptions.None);
        await Assert.ThrowsAnyAsync<Exception>(() => plain.AuthenticateAsync("alice@example.test", TestServer.Password));
        using var wrong = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 20_000 };
        await wrong.ConnectAsync("127.0.0.1", Imap.TlsPort, SecureSocketOptions.SslOnConnect);
        await Assert.ThrowsAsync<AuthenticationException>(() => wrong.AuthenticateAsync("alice@example.test", "wrong password"));
    }

    [Fact]
    public async Task ReadsFlagsSearchesAndMovesMail()
    {
        _server.Deliver("alice", TestServer.Message("First", "apples", attachment: [1, 2, 3, 4]));
        _server.Deliver("alice", TestServer.Message("Second", "pears"));
        using var client = await ConnectAsync();
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite);
        Assert.Equal(2, inbox.Count);

        var summaries = await inbox.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
            MessageSummaryItems.BodyStructure | MessageSummaryItems.Flags | MessageSummaryItems.Size);
        Assert.Equal(["First", "Second"], summaries.Select(s => s.Envelope!.Subject));
        var first = summaries[0];
        var attachment = (MimePart)await inbox.GetBodyPartAsync(first.UniqueId, first.Attachments.Single());
        using (var content = new MemoryStream())
        {
            await attachment.Content!.DecodeToAsync(content);
            Assert.Equal([1, 2, 3, 4], content.ToArray());
        }
        var text = (TextPart)await inbox.GetBodyPartAsync(first.UniqueId, first.TextBody!);
        Assert.Contains("apples", text.Text);
        Assert.Equal("First", (await inbox.GetMessageAsync(first.UniqueId)).Subject);

        await inbox.AddFlagsAsync(first.UniqueId, MessageFlags.Flagged | MessageFlags.Seen, silent: true);
        var alice = _server.User("alice").Id;
        Assert.Contains(_server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox)), m => m.Subject == "First" && m.Flagged && m.Read);
        Assert.Single(await inbox.SearchAsync(SearchQuery.BodyContains("pears")));
        Assert.Single(await inbox.SearchAsync(SearchQuery.NotSeen));

        var archive = await client.GetFolder(client.PersonalNamespaces[0]).CreateAsync("Archive é", true);
        await inbox.MoveToAsync(first.UniqueId, archive!);
        Assert.Equal(1, inbox.Count);
        await archive!.OpenAsync(FolderAccess.ReadOnly);
        Assert.Equal(1, archive.Count);
        Assert.Contains(_server.Store.Folders(alice), f => f.Name == "Archive é");
    }

    [Fact]
    public async Task AppendsDeletesAndSeesNewMailWhileIdle()
    {
        using var client = await ConnectAsync(implicitTls: true);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite);
        using var message = MimeMessage.Load(new MemoryStream(TestServer.Message("Appended")));
        var uid = await inbox.AppendAsync(message, MessageFlags.Seen);
        Assert.NotNull(uid);

        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        inbox.CountChanged += (_, _) => { if (inbox.Count == 2) done.Cancel(); };
        var idle = client.IdleAsync(done.Token);
        _server.Deliver("alice", TestServer.Message("Arrived while waiting"));
        await idle;
        Assert.Equal(2, inbox.Count);

        await inbox.AddFlagsAsync(uid.Value, MessageFlags.Deleted, silent: true);
        await inbox.ExpungeAsync();
        Assert.Equal(1, inbox.Count);
        await client.DisconnectAsync(true);
    }

    [Fact]
    public async Task ShowsSharedMailboxesAccordingToTheGrant()
    {
        _server.Deliver("bob", TestServer.Message("For the team", to: "bob@example.test"));
        _server.Store.SaveShare(_server.User("bob").Id, _server.User("alice").Id, null, Access.Read, Access.None, Access.None, false);
        using var client = await ConnectAsync(implicitTls: true);
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0]);
        var shared = folders.Single(f => f.FullName == "Inbox (bob)");
        Assert.Equal(FolderAccess.ReadOnly, await shared.OpenAsync(FolderAccess.ReadWrite));
        Assert.Equal(1, shared.Count);
    }
}
