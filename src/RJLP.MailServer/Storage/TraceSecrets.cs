using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer.Storage;

/// <summary>Where the request or connection being handled came from, for the message trace.</summary>
public static class TraceOrigin
{
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>An IP address, or empty if nothing outside asked for what is happening.</summary>
    public static string Address
    {
        get => Current.Value ?? "";
        set => Current.Value = value;
    }

    /// <summary>Remembers who is connected.</summary>
    public static void From(IPAddress? address) =>
        Current.Value = address is null ? "" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
}

/// <summary>
/// Encrypts what the trace keeps about people's mail (AES-256-GCM). The key is a file beside the database, so a
/// copy of the database alone does not give it away; anyone with the whole data folder has both.
/// </summary>
public sealed class TraceCipher(string keyFile)
{
    private const string Mark = "e:";
    private const int NonceSize = 12, TagSize = 16;
    private readonly Lock _gate = new();
    private byte[]? _key;

    /// <summary>The name of the key file in the data folder.</summary>
    public const string FileName = "trace.key";

    /// <summary>Encrypts a text; empty stays empty.</summary>
    public string Seal(string text)
    {
        if (text.Length == 0) return "";
        var plain = Encoding.UTF8.GetBytes(text);
        var result = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
        using var aes = new AesGcm(Key(), TagSize);
        aes.Encrypt(result.AsSpan(0, NonceSize), plain, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));
        return Mark + Convert.ToBase64String(result);
    }

    /// <summary>Decrypts, or returns null if it was sealed with a key that is no longer here.</summary>
    public string? Open(string text)
    {
        if (text.Length == 0) return "";
        if (!text.StartsWith(Mark, StringComparison.Ordinal)) return null;
        try
        {
            var data = Convert.FromBase64String(text[Mark.Length..]);
            var plain = new byte[data.Length - NonceSize - TagSize];
            using var aes = new AesGcm(Key(), TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or OverflowException) { return null; }
    }

    private byte[] Key()
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            if (!File.Exists(keyFile))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var stream = new FileStream(keyFile, options);
                stream.Write(RandomNumberGenerator.GetBytes(32));
            }
            var key = File.ReadAllBytes(keyFile);
            return _key = key.Length == 32 ? key : throw new InvalidOperationException($"{keyFile} is not a trace key.");
        }
    }
}
