using System.Net;
using RJLP.MailServer;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Where people sign in from, telling them of new places, and limiting where from.</summary>
public sealed class SignInTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public void TellsOfANewPlaceOnce()
    {
        var log = _server.App.Services.GetRequiredService<SignInLog>();
        var alice = _server.User("alice").Id;
        int Mail() => _server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox)).Count;
        void From(string address, string program = "webmail", bool web = true) =>
            log.Record("alice@example.test", IPAddress.Parse(address), program, web);

        From("198.51.100.7"); // the first ever is where they are
        From("198.51.100.99"); // the same neighbourhood
        Assert.Equal(0, Mail());
        From("203.0.113.5");
        Assert.Equal(1, Mail());
        From("203.0.113.5");
        From("192.0.2.1", "a phone (ActiveSync)", web: false); // phones move about
        Assert.Equal(1, Mail());

        var places = _server.Store.SignIns("alice@example.test");
        Assert.Equal(4, places.Count);
        Assert.Equal(2, places.Single(p => p.Address == "203.0.113.5").Count);
    }

    [Fact]
    public void LimitsByNetworkAndCountry()
    {
        var list = Path.Combine(_server.Options.DataDirectory, "countries.csv");
        File.WriteAllLines(list, ["\"198.51.100.0\",\"198.51.100.255\",\"US\"", "203.0.113.0,203.0.113.255,FR", "2001:db8::,2001:db8::ffff,US"]);

        var countries = new SignInRules([], ["us"], list);
        Assert.Null(countries.Problem);
        foreach (var allowed in new[] { "198.51.100.20", "2001:db8::5", "127.0.0.1", "::1", "192.168.4.4", "::ffff:198.51.100.20" })
            Assert.True(countries.Allows(IPAddress.Parse(allowed)), allowed);
        Assert.False(countries.Allows(IPAddress.Parse("203.0.113.9")));
        Assert.False(countries.Allows(IPAddress.Parse("9.9.9.9")));

        var networks = new SignInRules(["10.1.0.0/16"], [], "");
        Assert.True(networks.Allows(IPAddress.Parse("10.1.2.3")));
        Assert.False(networks.Allows(IPAddress.Parse("10.2.2.3")));
        Assert.False(networks.Allows(IPAddress.Parse("192.168.1.1")));
        Assert.True(new SignInRules([], [], "").Allows(IPAddress.Parse("9.9.9.9")));
        Assert.NotNull(new SignInRules(["nonsense"], [], "").Problem);
        Assert.NotNull(new SignInRules([], ["US"], Path.Combine(_server.Options.DataDirectory, "missing.csv")).Problem);
    }
}
