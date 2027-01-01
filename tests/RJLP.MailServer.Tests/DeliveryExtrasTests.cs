using System.Net;
using System.Net.Sockets;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace MailServerTests;

/// <summary>Blocklists, greylisting, the disclaimer and the junk summary.</summary>
public sealed class DeliveryExtrasTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(o => o.Outbound.DnsServer = "127.0.0.1");
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private sealed class Listing : DnsLookup
    {
        public Listing(RJLP.MailServer.ServerOptions options) : base(options) { }
        public override Task<List<IPAddress>> AddressesAsync(string name, AddressFamily family, CancellationToken ct) =>
            Task.FromResult(name == "7.113.0.203.list.test" ? [IPAddress.Parse("127.0.0.2")]
                : name == "8.113.0.203.list.test" ? [IPAddress.Parse("127.255.255.254")] : new List<IPAddress>());
    }

    [Fact]
    public async Task TurnsAwayListedServersAndAsksStrangersToComeBack()
    {
        var options = _server.Options;
        options.Filtering.Blocklists = ["list.test"];
        options.Filtering.Greylisting = true;
        var log = _server.App.Services.GetRequiredService<ILogger<Gatekeeper>>();
        var gate = new Gatekeeper(_server.Store, new Listing(options), options, log);

        Task<string?> Try(string address) => gate.CheckAsync(IPAddress.Parse(address), "a@remote.test", "alice@example.test", default);
        Assert.StartsWith("550", await Try("203.0.113.7"));
        Assert.StartsWith("451", await Try("203.0.113.8")); // the list refusing to answer is not a listing
        Assert.Null(await Try("192.168.1.5"));

        // Back after the wait, from a neighbouring address.
        _server.Store.Greylisted("C63364|b@remote.test|alice@example.test".ToLowerInvariant(), DateTime.UtcNow.AddMinutes(-10));
        Assert.Null(await gate.CheckAsync(IPAddress.Parse("198.51.100.9"), "b@remote.test", "alice@example.test", default));
    }

    [Fact]
    public void AddsTheDisclaimerButLeavesInvitationsAlone()
    {
        using var letter = new MimeMessage { Body = new TextPart("plain") { Text = "Hello" } };
        Assert.True(ServerSignature.AddDisclaimer(letter, "Confidential."));
        // MimeKit gives text back with the line endings of the system it runs on.
        Assert.EndsWith("-- \nConfidential.\n", ((TextPart)letter.Body).Text.ReplaceLineEndings("\n"));

        using var invitation = new MimeMessage { Body = new TextPart("calendar") { Text = "BEGIN:VCALENDAR" } };
        Assert.False(ServerSignature.AddDisclaimer(invitation, "Confidential."));
    }

    [Fact]
    public void SummarisesJunkOnceAndReleasesOnlyWithTheRightCode()
    {
        _server.Options.Filtering.JunkDigest = true;
        var (store, alice) = (_server.Store, _server.User("alice").Id);
        var digest = _server.App.Services.GetRequiredService<JunkDigest>();
        var junk = _server.App.Services.GetRequiredService<Delivery>().JunkFolder(alice);
        var message = store.AddMessage(alice, junk, TestServer.Message("Cheap <watches>"));
        var inbox = _server.Folder("alice", FolderType.Inbox);

        digest.Run(DateTime.UtcNow);
        digest.Run(DateTime.UtcNow.AddHours(1));

        var summary = Assert.Single(store.Messages(alice, inbox));
        using var mime = MimeMessage.Load(new MemoryStream(store.GetRaw(alice, summary.Id)!));
        Assert.Contains("Cheap &lt;watches&gt;", mime.HtmlBody);
        var code = mime.TextBody.Split($"/junk/release/{alice}/{message}/")[1].Split('\n')[0].Trim();
        Assert.False(digest.Release(alice, message, new string('0', 32)));
        Assert.True(digest.Release(alice, message, code));
        Assert.Equal(2, store.Messages(alice, inbox).Count);
    }
}
