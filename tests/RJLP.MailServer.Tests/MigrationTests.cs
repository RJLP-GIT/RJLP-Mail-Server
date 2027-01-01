using RJLP.MailServer.Eas;
using RJLP.MailServer.Imap;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>A second server stands in for the old one.</summary>
public sealed class MigrationTests : IAsyncLifetime
{
    private TestServer _old = null!, _new = null!;

    public async Task InitializeAsync() => (_old, _new) = (await TestServer.StartAsync(), await TestServer.StartAsync());

    public async Task DisposeAsync()
    {
        await _old.DisposeAsync();
        await _new.DisposeAsync();
    }

    private async Task<MigrationJob> CopyAsync(string password = TestServer.Password)
    {
        var migration = _new.App.Services.GetRequiredService<Migration>();
        var port = _old.App.Services.GetRequiredService<ImapServer>().TlsPort;
        var job = migration.Start(_new.User("bob"), new MigrationSource("127.0.0.1", port, "ssl", true), "alice@example.test", password);
        for (var i = 0; i < 300 && job.State is "waiting" or "copying"; i++) await Task.Delay(100);
        return job;
    }

    [Fact]
    public async Task CopiesMailOnceAndPicksUpWhatIsNew()
    {
        _old.Deliver("alice", TestServer.Message("First"));
        var projects = _old.Store.CreateFolder(_old.User("alice").Id, 0, "Projects");
        _old.Store.AddMessage(_old.User("alice").Id, projects, TestServer.Message("Filed"), read: true);
        _old.Store.AddMessage(_old.User("alice").Id, _old.Folder("alice", FolderType.Sent), TestServer.Message("Replied"), read: true);

        var job = await CopyAsync();
        Assert.Equal(("done", 3, 0), (job.State, job.Copied, job.Failed));
        var bob = _new.User("bob").Id;
        var inbox = Assert.Single(_new.Store.Messages(bob, _new.Folder("bob", FolderType.Inbox)));
        Assert.False(inbox.Read);
        Assert.Single(_new.Store.Messages(bob, _new.Folder("bob", FolderType.Sent)));
        var copied = _new.Store.Folders(bob).Single(f => f.Name == "Projects");
        Assert.True(Assert.Single(_new.Store.Messages(bob, copied.Id)).Read);

        _old.Deliver("alice", TestServer.Message("Second"));
        job = await CopyAsync();
        Assert.Equal(("done", 1, 3), (job.State, job.Copied, job.Skipped));
    }

    [Fact]
    public async Task AWrongPasswordIsReported()
    {
        var job = await CopyAsync("not it");
        Assert.Equal("failed", job.State);
        Assert.NotEqual("", job.Detail);
    }
}
