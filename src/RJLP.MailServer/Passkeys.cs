using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer;

/// <summary>What the browser hands back when a passkey is made. Binary values are base64url.</summary>
public sealed record PasskeyRegistration(string? Name, string? Password, string? ClientData, string? AuthenticatorData,
    string? PublicKey, int Algorithm);

/// <summary>What the browser hands back when a passkey is used.</summary>
public sealed record PasskeyAssertion(string? Id, string? ClientData, string? AuthenticatorData, string? Signature);

/// <summary>
/// Sign-in with passkeys (Web Authentication): a key held by the person's computer, phone or security key, used
/// after it has checked who is holding it, which only answers the site it was made for.
/// </summary>
public sealed class Passkeys(MailStore store)
{
    private const int Es256 = -7, Rs256 = -257, UserPresent = 1, UserVerified = 4, HasCredential = 64;
    private readonly ConcurrentDictionary<string, DateTime> _challenges = new();

    /// <summary>A number to be signed, good once and for five minutes.</summary>
    public string Challenge()
    {
        var now = DateTime.UtcNow;
        if (_challenges.Count > 1000)
            foreach (var old in _challenges.Where(c => c.Value < now)) _challenges.TryRemove(old.Key, out _);
        if (_challenges.Count > 10_000) _challenges.Clear();
        var challenge = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _challenges[challenge] = now.AddMinutes(5);
        return challenge;
    }

    private static byte[] Decode(string? text) => Base64Url.DecodeFromChars(text ?? "");

    // The browser says what it was asked to do, with which challenge and on which site.
    private void CheckClient(byte[] clientData, string type, string origin)
    {
        using var json = JsonDocument.Parse(clientData);
        var root = json.RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Text("type") != type) throw new ArgumentException("That answer is for something else.");
        if (!string.Equals(Text("origin"), origin, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("That answer was made for another site.");
        if (Text("challenge") is not { } challenge || !_challenges.TryRemove(challenge, out var until) || until < DateTime.UtcNow)
            throw new ArgumentException("This took too long. Try again.");
    }

    // The authenticator says which site the key belongs to and whether it checked the person.
    private static (int Flags, long Counter) CheckAuthenticator(byte[] data, string site)
    {
        if (data.Length < 37 || !data.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(site))))
            throw new ArgumentException("That passkey belongs to another site.");
        int flags = data[32];
        if ((flags & (UserPresent | UserVerified)) != (UserPresent | UserVerified))
            throw new ArgumentException("The device did not check who you are. Use one with a PIN, fingerprint or face.");
        return (flags, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(33)));
    }

    private static bool Signed(byte[] publicKey, int algorithm, byte[] data, byte[] signature)
    {
        if (algorithm == Es256)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <summary>Keeps a passkey somebody, already signed in, has just made. Throws <see cref="ArgumentException"/> if it is not right.</summary>
    public void Register(string owner, string site, string origin, PasskeyRegistration made)
    {
        CheckClient(Decode(made.ClientData), "webauthn.create", origin);
        var data = Decode(made.AuthenticatorData);
        var (flags, counter) = CheckAuthenticator(data, site);
        if ((flags & HasCredential) == 0 || data.Length < 55) throw new ArgumentException("No key was made.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(53));
        if (length is 0 or > 1023 || data.Length < 55 + length) throw new ArgumentException("No key was made.");
        var publicKey = Decode(made.PublicKey);
        if (made.Algorithm is not (Es256 or Rs256)) throw new ArgumentException("That kind of key is not supported.");
        Signed(publicKey, made.Algorithm, [0], new byte[8]); // throws unless the key can be read
        if (store.Passkeys(owner).Count >= 20) throw new ArgumentException("Remove a passkey before adding another.");
        var name = made.Name?.Trim() is { Length: > 0 } given ? given[..Math.Min(given.Length, 60)] : "Passkey";
        if (!store.AddPasskey(owner, site, Base64Url.EncodeToString(data.AsSpan(55, length)), publicKey, made.Algorithm, counter, name))
            throw new ArgumentException("That passkey is already registered.");
    }

    /// <summary>Whose passkey made this answer, or null if it is not one of ours or does not check out.</summary>
    public string? SignIn(string site, string origin, PasskeyAssertion answer)
    {
        try
        {
            var client = Decode(answer.ClientData);
            CheckClient(client, "webauthn.get", origin);
            var data = Decode(answer.AuthenticatorData);
            var (_, counter) = CheckAuthenticator(data, site);
            if (store.FindPasskey(answer.Id ?? "") is not { } passkey || passkey.Site != site) return null;
            if (!Signed(passkey.PublicKey, passkey.Algorithm, [.. data, .. SHA256.HashData(client)], Decode(answer.Signature))) return null;
            // A count that goes backwards means the key has been copied. Many keys do not count at all.
            if (counter != 0 && passkey.Counter != 0 && counter <= passkey.Counter) return null;
            store.UsePasskey(passkey.Id, counter);
            return passkey.Owner;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or CryptographicException)
        {
            return null;
        }
    }
}
