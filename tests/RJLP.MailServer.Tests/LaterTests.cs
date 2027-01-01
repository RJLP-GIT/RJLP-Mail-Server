using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Snoozing messages and follow-up reminders.</summary>
public sealed class LaterTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public void SnoozedMailComesBackUnread()
    {
        var (store, alice) = (_server.Store, _server.User("alice").Id);
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var message = store.AddMessage(alice, inbox, TestServer.Message("Later please"), read: true);
        var reminders = _server.App.Services.GetRequiredService<FollowUps>();

        reminders.Snooze(alice, message, DateTime.UtcNow.AddHours(1));
        reminders.Snooze(alice, message, DateTime.UtcNow.AddHours(2)); // changed its mind: still from the Inbox
        reminders.Run(DateTime.UtcNow);

        Assert.Empty(store.Messages(alice, inbox));
        reminders.Run(DateTime.UtcNow.AddHours(3));
        Assert.False(Assert.Single(store.Messages(alice, inbox)).Read);
        Assert.Empty(store.LaterFor(alice));
    }

    [Fact]
    public void RemindsOfSentMailOnlyWhileUnanswered()
    {
        var (store, alice) = (_server.Store, _server.User("alice").Id);
        var inbox = _server.Folder("alice", FolderType.Inbox);
        var sent = _server.Folder("alice", FolderType.Sent);
        var reminders = _server.App.Services.GetRequiredService<FollowUps>();
        var long_ago = DateTime.UtcNow.AddDays(-2);
        var quiet = store.AddMessage(alice, sent, TestServer.Message("Quote", from: "alice@example.test", to: "bob@example.test"), received: long_ago);
        var answered = store.AddMessage(alice, sent, TestServer.Message("Lunch", from: "alice@example.test", to: "bob@example.test"), received: long_ago);
        store.AddMessage(alice, inbox, TestServer.Message("Re: Lunch", from: "bob@example.test", to: "alice@example.test"));
        store.SetLater(alice, quiet, "follow", DateTime.UtcNow.AddMinutes(-1), 0);
        store.SetLater(alice, answered, "follow", DateTime.UtcNow.AddMinutes(-1), 0);

        reminders.Run(DateTime.UtcNow);

        Assert.Equal(["No reply yet: Quote", "Re: Lunch"], store.Messages(alice, inbox).Select(m => m.Subject).Order(StringComparer.Ordinal).ToArray());
    }
}
