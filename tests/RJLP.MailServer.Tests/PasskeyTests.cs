using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RJLP.MailServer;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Passkeys, checked with a stand-in for a phone or security key.</summary>
public sealed class PasskeyTests : IAsyncLifetime
{
    private const string Site = "mail.example.test", Origin = "https://mail.example.test";
    private TestServer _server = null!;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _id = RandomNumberGenerator.GetBytes(20);

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync()
    {
        _key.Dispose();
        await _server.DisposeAsync();
    }

    private static string Text(byte[] data) => Base64Url.EncodeToString(data);

    private static byte[] Client(string type, string challenge, string origin) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin });

    private byte[] Authenticator(string site, int flags, uint count, bool withKey)
    {
        var data = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes(site))) { (byte)flags };
        var number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, count);
        data.AddRange(number);
        if (withKey) data.AddRange([.. new byte[16], 0, (byte)_id.Length, .. _id]);
        return [.. data];
    }

    private void Register(Passkeys passkeys, string owner) => passkeys.Register(owner, Site, Origin, new PasskeyRegistration("Laptop", null,
        Text(Client("webauthn.create", passkeys.Challenge(), Origin)), Text(Authenticator(Site, 0x45, 0, withKey: true)),
        Text(_key.ExportSubjectPublicKeyInfo()), -7));

    private PasskeyAssertion Use(string challenge, uint count = 1, string origin = Origin, string site = Site, int flags = 5, ECDsa? key = null)
    {
        var client = Client("webauthn.get", challenge, origin);
        var data = Authenticator(site, flags, count, withKey: false);
        var signature = (key ?? _key).SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        return new PasskeyAssertion(Text(_id), Text(client), Text(data), Text(signature));
    }

    [Fact]
    public void SignsInOnlyWithARightAnswer()
    {
        var passkeys = _server.App.Services.GetRequiredService<Passkeys>();
        var owner = MailStore.PasskeyOwner(_server.User("alice").Id);
        Register(passkeys, owner);
        string? Try(PasskeyAssertion answer) => passkeys.SignIn(Site, Origin, answer);

        var good = Use(passkeys.Challenge(), count: 5);
        Assert.Equal(owner, Try(good));
        Assert.Null(Try(good)); // the challenge is spent
        Assert.Null(Try(Use("made-up")));
        Assert.Null(Try(Use(passkeys.Challenge(), 6, origin: "https://evil.example")));
        Assert.Null(Try(Use(passkeys.Challenge(), 6, site: "evil.example")));
        Assert.Null(Try(Use(passkeys.Challenge(), 6, flags: 1))); // nobody was checked
        Assert.Null(Try(Use(passkeys.Challenge(), 5))); // a count going backwards means a copy
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(Try(Use(passkeys.Challenge(), 7, key: other)));
        Assert.Equal(owner, Try(Use(passkeys.Challenge(), 8)));

        _server.Store.ResetWebmailTotp(_server.User("alice").Id);
        Assert.Null(Try(Use(passkeys.Challenge(), 9)));
    }
}
