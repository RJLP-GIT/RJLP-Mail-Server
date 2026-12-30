using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer;

/// <summary>
/// Time-based one-time passwords (RFC 6238) as used by Authy, Google Authenticator, Microsoft Authenticator
/// and others: HMAC-SHA1, six digits, 30-second steps.
/// </summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int StepSeconds = 30;

    /// <summary>A new random 160-bit secret in base32.</summary>
    public static string NewSecret() => Base32(RandomNumberGenerator.GetBytes(20));

    /// <summary>The URI an authenticator app reads from a QR code.</summary>
    public static string Uri(string secret, string account, string issuer) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}" +
        $"?secret={secret}&issuer={System.Uri.EscapeDataString(issuer)}";

    /// <summary>The code for one time step.</summary>
    public static string Code(string secret, long step, int digits = 6)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(FromBase32(secret), counter);
        var offset = hash[^1] & 0x0F;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & 0x7FFFFFFF;
        return (value % (int)Math.Pow(10, digits)).ToString(new string('0', digits));
    }

    /// <summary>The time step containing a moment.</summary>
    public static long Step(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>
    /// Checks a code, allowing one step of clock difference either way. Returns the matching step, or null.
    /// Steps at or before <paramref name="lastUsed"/> are refused so that a code cannot be used twice.
    /// </summary>
    public static long? Verify(string secret, string code, long lastUsed, DateTimeOffset now)
    {
        var given = Encoding.ASCII.GetBytes(code.Replace(" ", ""));
        for (var step = Step(now) - 1; step <= Step(now) + 1; step++)
            if (step > lastUsed && CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(Code(secret, step))))
                return step;
        return null;
    }

    /// <summary>Single-use codes for when the authenticator is lost.</summary>
    public static List<string> NewRecoveryCodes() => Enumerable.Range(0, 10)
        .Select(_ => Base32(RandomNumberGenerator.GetBytes(10))[..16]).ToList();

    /// <summary>Recovery codes are random, so a plain hash is enough to store them.</summary>
    public static string HashRecoveryCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code.Replace("-", "").Replace(" ", "").ToUpperInvariant())));

    private static string Base32(byte[] data)
    {
        var result = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            for (bits += 8; bits >= 5; bits -= 5) result.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
        }
        if (bits > 0) result.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return result.ToString();
    }

    private static byte[] FromBase32(string text)
    {
        var result = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.TrimEnd('=').ToUpperInvariant())
        {
            var value = Alphabet.IndexOf(c);
            if (value < 0) throw new FormatException("Invalid base32 secret.");
            buffer = (buffer << 5) | value;
            if ((bits += 5) >= 8) result.Add((byte)(buffer >> (bits -= 8)));
        }
        return result.ToArray();
    }
}
