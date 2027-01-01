using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Mail rules, recovery of deleted items and quota warnings.</summary>
public sealed class HousekeepingTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private MailStore Store => _server.Store;
    private long Alice => _server.User("alice").Id;
    private Delivery Delivery => _server.App.Services.GetRequiredService<Delivery>();

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private void Send(string subject, string from = "carol@remote.test") =>
        Delivery.Route(from, ["alice@example.test"], TestServer.Message(subject, from: from));

    [Fact]
    public void RulesFileFlagAndForwardWithoutLooping()
    {
        var folder = Store.CreateFolder(Alice, 0, "Invoices");
        MailRules.Save(Store, Alice,
        [
            new("Invoices", "subject", "invoice", MoveTo: folder, MarkRead: true, Flag: true, Stop: true),
            new("Copy to Bob", "from", "carol", ForwardTo: "bob@example.test")
        ]);
        MailRules.Save(Store, _server.User("bob").Id, [new("Back again", "any", "", ForwardTo: "alice@example.test")]);

        Send("Your invoice");
        var filed = Store.Messages(Alice, folder).Single();
        Assert.True(filed is { Read: true, Flagged: true });

        Send("Hello");
        Assert.Single(Store.Messages(_server.User("bob").Id, _server.Folder("bob", FolderType.Inbox)));
        Assert.Equal(2, Store.Messages(Alice, _server.Folder("alice", FolderType.Inbox)).Count); // the original and one return
        Assert.Throws<ArgumentException>(() => MailRules.Save(Store, Alice, [new("x", "subject", "y", MoveTo: 999999)]));
    }

    [Fact]
    public void RecoversWhatWasDeleted()
    {
        var inbox = _server.Folder("alice", FolderType.Inbox);
        Send("Oops");
        Store.DeleteMessage(Alice, Store.Messages(Alice, inbox).Single().Id);
        var contacts = _server.Folder("alice", FolderType.Contacts);
        Store.DeleteItem(Alice, Store.AddItem(Alice, contacts, RJLP.MailServer.Eas.PimData.Serialize([new WbxmlNode("Contacts:FileAs", "Dana")])));

        var deleted = Store.Deleted(Alice);
        Assert.Equal(["Dana", "Oops"], deleted.Select(d => d.Title));
        Assert.False(Store.Restore(_server.User("bob").Id, deleted[0].Id));
        foreach (var entry in deleted) Assert.True(Store.Restore(Alice, entry.Id));
        Assert.Equal("Oops", Store.Messages(Alice, inbox).Single().Subject);
        Assert.Single(Store.Items(Alice, contacts));
        Assert.Empty(Store.Deleted(Alice));

        Store.RecoveryDays = 0;
        Store.DeleteMessage(Alice, Store.Messages(Alice, inbox).Single().Id);
        Assert.Empty(Store.Deleted(Alice));
    }

    [Fact]
    public void WarnsOnceWhenTheMailboxIsNearlyFull()
    {
        Store.UpdateUser(Alice, "alice", true, 1);
        var big = TestServer.Message("Large", new string('x', 960_000));
        Delivery.Route("carol@remote.test", ["alice@example.test"], big);
        Send("Small");
        var subjects = Store.Messages(Alice, _server.Folder("alice", FolderType.Inbox)).Select(m => m.Subject).ToList();
        Assert.Single(subjects, s => s == "Your mailbox is almost full");
    }
}
