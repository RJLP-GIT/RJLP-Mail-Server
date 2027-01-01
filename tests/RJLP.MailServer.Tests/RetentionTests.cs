using RJLP.MailServer.Backup;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Retention periods, legal hold and shared mailboxes.</summary>
public sealed class RetentionTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public void RemovesOldMailUnlessTheMailboxIsHeld()
    {
        var (store, alice, bob) = (_server.Store, _server.User("alice").Id, _server.User("bob").Id);
        var old = DateTime.UtcNow.AddDays(-40);
        foreach (var user in new[] { "alice", "bob" })
        {
            var inbox = _server.Folder(user, FolderType.Inbox);
            store.AddMessage(_server.User(user).Id, inbox, TestServer.Message("Old"), received: old);
            store.AddMessage(_server.User(user).Id, inbox, TestServer.Message("New"));
            store.SetRetentionDays(_server.User(user).Id, 30);
        }
        store.SetHold(bob, true);

        _server.App.Services.GetRequiredService<CleanupService>().Run(DateTime.UtcNow);

        Assert.Equal("New", Assert.Single(store.Messages(alice, _server.Folder("alice", FolderType.Inbox))).Subject);
        Assert.Equal(2, store.Messages(bob, _server.Folder("bob", FolderType.Inbox)).Count);
        Assert.Equal("Old", Assert.Single(store.Deleted(alice)).Title); // recoverable like anything else deleted
    }

    [Fact]
    public void KeepsEverythingDeletedFromAHeldMailbox()
    {
        var (store, alice) = (_server.Store, _server.User("alice").Id);
        var inbox = _server.Folder("alice", FolderType.Inbox);
        store.RecoveryDays = 0;
        store.SetHold(alice, true);
        store.DeleteMessage(alice, store.AddMessage(alice, inbox, TestServer.Message("Deleted")));
        store.DiscardMessage(alice, store.AddMessage(alice, inbox, TestServer.Message("Discarded")));

        Assert.Equal(2, store.Deleted(alice).Count);
        Assert.Throws<ArgumentException>(() => store.Forget(alice, null));
        Assert.Throws<ArgumentException>(() => store.DeleteUser(alice));
        Assert.Equal(2, store.HeldMail(alice).Count);
        var export = new MemoryStream();
        MailboxExport.Write(store, _server.User("alice"), export);
        using var zip = new System.IO.Compression.ZipArchive(export);
        Assert.Equal(2, zip.Entries.Count(e => e.FullName.StartsWith("Recoverable Items/", StringComparison.Ordinal)));

        store.SetHold(alice, false);
        store.DeleteUser(alice);
    }

    [Fact]
    public void ASharedMailboxReceivesMailAndItsMembersSeeIt()
    {
        var (store, alice) = (_server.Store, _server.User("alice").Id);

        var shared = store.CreateSharedMailbox("info@example.test", "Info", "unusable", [alice], Access.Write, sendAs: true);

        Assert.True(store.IsSharedMailbox(shared.Id));
        Assert.False(shared.Allows(Protocol.Webmail));
        Assert.False(shared.Allows(Protocol.ActiveSync));
        Assert.True(shared.Enabled);
        Assert.Equal(shared.Id, store.FindRecipient("info@example.test")!.Id);
        Assert.Equal(Access.Write, store.AccessTo(alice)[shared.Id].Mail);
        Assert.True(store.AccessTo(alice)[shared.Id].SendAs);
    }
}
