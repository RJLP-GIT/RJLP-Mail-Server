using RJLP.MailServer.Backup;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Finding single messages in backups and putting them back.</summary>
public sealed class RestoreMailTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private T Service<T>() where T : notnull => _server.App.Services.GetRequiredService<T>();

    private static BackupQuery Query(string? words = null, bool missing = false, string? from = null, string? to = null) =>
        new(from, to, null, null, words, null, null, null, null, missing, null);

    [Theory]
    [InlineData("")]
    [InlineData("a long passphrase")]
    public async Task FindsADeletedMessageAcrossFullAndDifferentialBackupsAndPutsItBack(string passphrase)
    {
        _server.Options.Backup.Passphrase = passphrase;
        var store = _server.Store;
        var alice = _server.User("alice").Id;
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var projects = store.CreateFolder(alice, inbox, "Projects");
        var old = store.AddMessage(alice, projects, TestServer.Message("Old plan", "The pelican budget"), read: true);
        store.SetFlagged(alice, old, true);
        await Service<BackupService>().CreateAsync(full: true);
        store.AddMessage(alice, inbox, TestServer.Message("Newer note", "About herons"));
        var diff = await Service<BackupService>().CreateAsync(full: false);
        Assert.False(diff.Full);
        store.DeleteMessage(alice, old);
        store.DeleteFolder(alice, projects);
        var browser = Service<BackupBrowser>();

        // The words are only in the body, which the differential backup leaves to its full one.
        var found = browser.Search(Query("pelican", from: diff.Name));
        var message = Assert.Single(found.Messages);
        Assert.Empty(found.Problems);
        Assert.Equal((diff.Name, 1, "Projects", null), (message.Backup, message.Copies, message.Folder, message.Present));

        var everything = browser.Search(Query()).Messages;
        Assert.Equal(2, everything.Count);
        Assert.Equal(2, everything.Single(m => m.Subject == "Old plan").Copies);
        Assert.Equal("Inbox", everything.Single(m => m.Subject == "Newer note").Present);
        Assert.Equal(["Old plan"], browser.Search(Query(missing: true)).Messages.Select(m => m.Subject).ToArray());
        Assert.Single(browser.Search(Query("*eron*")).Messages, m => m.Subject == "Newer note");

        var chosen = new[] { new BackupRef(message.Backup, message.Id) };
        var done = browser.RestoreMessages(chosen, separate: false, null);

        Assert.Equal((1, 0), (done.Restored, done.AlreadyThere));
        var back = store.Folders(alice).Single(f => f.Name == "Projects");
        Assert.Equal(inbox, back.ParentId);
        var restored = Assert.Single(store.Messages(alice, back.Id));
        Assert.True(restored.Read && restored.Flagged);
        Assert.Contains("pelican", System.Text.Encoding.UTF8.GetString(store.GetRaw(alice, restored.Id)!));
        Assert.Equal((0, 1), (browser.RestoreMessages(chosen, separate: false, null).Restored, 1));
        Assert.Single(store.Messages(alice, back.Id));
    }

    [Fact]
    public async Task PutsBackAWholeMailboxIncludingContacts()
    {
        var store = _server.Store;
        var alice = _server.User("alice").Id;
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var contacts = _server.Folder("alice", FolderType.Contacts);
        var message = store.AddMessage(alice, inbox, TestServer.Message("Keep me"));
        var item = store.AddItem(alice, contacts, RJLP.MailServer.Eas.PimData.Serialize(
            RJLP.MailServer.Admin.PimForms.WriteTask(new RJLP.MailServer.Admin.TaskForm("Remember", null, 1, false, null), [])));
        var backup = await Service<BackupService>().CreateAsync(full: true);
        store.DeleteMessage(alice, message);
        store.DeleteItem(alice, item);
        var browser = Service<BackupBrowser>();

        var done = browser.RestoreMailbox(backup.Name, "alice@example.test", separate: true, null);

        Assert.Equal((1, 1), (done.Restored, done.Items));
        var top = store.Folders(alice).Single(f => f.Name == "Restored from backup");
        var within = store.Folders(alice).Single(f => f.ParentId == top.Id);
        Assert.Equal("Keep me", Assert.Single(store.Messages(alice, within.Id)).Subject);
        Assert.Single(store.ItemVersions(alice, contacts));
        Assert.Throws<ArgumentException>(() => browser.RestoreMailbox(backup.Name, "nobody@example.test", false, null));
    }

    [Fact]
    public async Task SaysWhichBackupCannotBeOpened()
    {
        _server.Options.Backup.Passphrase = "a long passphrase";
        var backup = await Service<BackupService>().CreateAsync(full: true);
        _server.Options.Backup.Passphrase = "another passphrase";
        var browser = Service<BackupBrowser>();

        var found = browser.Search(Query());

        Assert.Contains(backup.Name, Assert.Single(found.Problems));
        Assert.Empty(browser.Search(Query() with { Passphrase = "a long passphrase" }).Problems);
    }
}
