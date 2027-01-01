using System.Net;
using System.Net.Sockets;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Imap;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>App passwords, per-mailbox protocol switches and directory sign-in.</summary>
public sealed class AccessTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private static readonly IPAddress Here = IPAddress.Loopback;
    private Authenticator Auth => _server.App.Services.GetRequiredService<Authenticator>();
    private User Alice => _server.User("alice");

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private User? SignIn(string password, Protocol protocol) => Auth.Authenticate("alice@example.test", password, Here, protocol);

    [Fact]
    public void AppPasswordsWorkForProgramsButNeverForWebPages()
    {
        var app = _server.Store.CreateAppPassword(Alice.Id, "Phone");
        Assert.NotNull(SignIn(app, Protocol.Imap));
        Assert.NotNull(SignIn(app.Replace("-", ""), Protocol.ActiveSync));
        Assert.Null(SignIn(app, Protocol.Webmail));
        Assert.NotNull(SignIn(TestServer.Password, Protocol.Imap));

        _server.Store.SetAppPasswordOnly(Alice.Id, true);
        Assert.Null(SignIn(TestServer.Password, Protocol.Imap));
        Assert.NotNull(SignIn(TestServer.Password, Protocol.Webmail));
        Assert.NotNull(SignIn(app, Protocol.Smtp));

        _server.Store.DeleteAppPassword(Alice.Id, _server.Store.AppPasswords(Alice.Id).Single().Id);
        Assert.Null(SignIn(app, Protocol.Smtp));
    }

    [Fact]
    public void ProtocolsCanBeSwitchedOffPerMailbox()
    {
        var app = _server.Store.CreateAppPassword(Alice.Id, "Phone");
        _server.Store.SetAccess(Alice.Id, Protocol.Imap | Protocol.Dav, directory: false);
        Assert.Null(SignIn(TestServer.Password, Protocol.Imap));
        Assert.Null(SignIn(app, Protocol.Dav));
        Assert.NotNull(SignIn(TestServer.Password, Protocol.ActiveSync));
    }

    [Fact]
    public async Task DirectoryMailboxesUseTheDirectoryPassword()
    {
        using var listener = new TcpListener(Here, 0);
        listener.Start();
        var binds = new List<string>();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    var buffer = new byte[512];
                    var length = await client.GetStream().ReadAsync(buffer);
                    var request = Encoding.Latin1.GetString(buffer, 0, length);
                    binds.Add(request);
                    var code = (byte)(request.EndsWith("directory secret") ? 0 : 49);
                    await client.GetStream().WriteAsync(new byte[] { 0x30, 12, 2, 1, 1, 0x61, 7, 0x0A, 1, code, 4, 0, 4, 0 });
                }
            }
            // Stop() can land between two accepts, which then fail as "not listening" rather than as a socket error.
            catch (Exception ex) when (ex is SocketException or InvalidOperationException) { }
        });
        var ldap = _server.Options.Ldap;
        (ldap.Enabled, ldap.Server, ldap.Port, ldap.Tls, ldap.BindName) =
            (true, "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, false, "uid={user},dc=example");
        _server.Store.SetAccess(Alice.Id, 0, directory: true);

        Assert.NotNull(SignIn("directory secret", Protocol.ActiveSync));
        Assert.Null(SignIn(TestServer.Password, Protocol.ActiveSync));
        Assert.Null(SignIn("", Protocol.ActiveSync));
        Assert.Contains("uid=alice,dc=example", binds[0]);
        Assert.Equal(2, binds.Count); // an empty password is never sent
        Assert.Equal("uid=a\\,b\\=c,dc=x", Ldap.BindName("uid={user},dc={domain}", "a,b=c@x"));
        listener.Stop();
        await serving;
    }
}
