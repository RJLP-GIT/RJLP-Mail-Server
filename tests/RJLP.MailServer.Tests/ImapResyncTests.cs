using RJLP.MailServer.Imap;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>A program that comes back after being away is told only what changed (CONDSTORE and QRESYNC).</summary>
public sealed class ImapResyncTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private ImapServer Imap => _server.App.Services.GetRequiredService<ImapServer>();

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<ImapClient> ConnectAsync()
    {
        var client = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 20_000 };
        await client.ConnectAsync("127.0.0.1", Imap.TlsPort, SecureSocketOptions.SslOnConnect);
        await client.AuthenticateAsync("alice@example.test", TestServer.Password);
        return client;
    }

    [Fact]
    public async Task TellsAReturningClientWhatChanged()
    {
        foreach (var subject in new[] { "One", "Two", "Three" }) _server.Deliver("alice", TestServer.Message(subject, "text"));
        uint validity;
        ulong seen;
        IList<UniqueId> ids;
        using (var first = await ConnectAsync())
        {
            Assert.True(first.Capabilities.Contains(ImapCapability.CondStore) && first.Capabilities.Contains(ImapCapability.QuickResync));
            await first.Inbox.OpenAsync(FolderAccess.ReadWrite);
            (validity, seen) = (first.Inbox.UidValidity, first.Inbox.HighestModSeq);
            ids = await first.Inbox.SearchAsync(SearchQuery.All);
            await first.DisconnectAsync(true);
        }
        Assert.True(seen > 1);

        using (var other = await ConnectAsync())
        {
            await other.Inbox.OpenAsync(FolderAccess.ReadWrite);
            await other.Inbox.AddFlagsAsync(ids[0], MessageFlags.Flagged, silent: true);
            await other.Inbox.AddFlagsAsync(ids[1], MessageFlags.Deleted, silent: true);
            await other.Inbox.ExpungeAsync();
            await other.DisconnectAsync(true);
        }
        _server.Deliver("alice", TestServer.Message("Four", "text"));

        using var client = await ConnectAsync();
        await client.EnableAsync(ImapFeatures.QuickResync);
        var vanished = new List<UniqueId>();
        var changed = new Dictionary<int, MessageFlags>();
        client.Inbox.MessagesVanished += (_, e) => vanished.AddRange(e.UniqueIds);
        client.Inbox.MessageFlagsChanged += (_, e) => changed[e.Index] = e.Flags;
        await client.Inbox.OpenAsync(FolderAccess.ReadWrite, validity, seen, ids);

        Assert.Equal([ids[1]], vanished);
        Assert.True(client.Inbox.HighestModSeq > seen);
        Assert.True(changed[0].HasFlag(MessageFlags.Flagged));
        Assert.False(changed.ContainsKey(1));    // "Three" did not change

        var since = await client.Inbox.FetchAsync(0, -1, seen, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags);
        Assert.Equal(2, since.Count);
        Assert.Equal(2, (await client.Inbox.SearchAsync(SearchQuery.ChangedSince(seen + 1))).Count);
    }

    [Fact]
    public async Task LeavesAloneWhatChangedSinceTheClientLooked()
    {
        _server.Deliver("alice", TestServer.Message("One", "text"));
        using var one = await ConnectAsync();
        using var two = await ConnectAsync();
        await one.Inbox.OpenAsync(FolderAccess.ReadWrite);
        await two.Inbox.OpenAsync(FolderAccess.ReadWrite);
        var looked = one.Inbox.HighestModSeq;
        await two.Inbox.AddFlagsAsync(0, MessageFlags.Flagged, silent: true);

        var refused = await one.Inbox.AddFlagsAsync([0], looked, MessageFlags.Seen, silent: true);
        Assert.Equal([0], refused);
        var alice = _server.User("alice").Id;
        Assert.False(_server.Store.Messages(alice, _server.Folder("alice", RJLP.MailServer.Storage.FolderType.Inbox))[0].Read);

        await one.NoOpAsync();
        var now = await one.Inbox.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.ModSeq);
        Assert.Empty(await one.Inbox.AddFlagsAsync([0], now[0].ModSeq!.Value, MessageFlags.Seen, silent: true));
    }
}
