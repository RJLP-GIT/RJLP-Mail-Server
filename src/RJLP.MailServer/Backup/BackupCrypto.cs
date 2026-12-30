using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RJLP.MailServer.Backup;

/// <summary>
/// Passphrase encryption of a backup file: "ASBK1", a random salt, then 64 KB blocks each protected with
/// AES-256-GCM. The key comes from PBKDF2-SHA256. Blocks are numbered and the last one is marked, so that
/// reordering or truncating a file is detected.
/// </summary>
public static class BackupCrypto
{
    private static readonly byte[] Magic = "ASBK1"u8.ToArray();
    private const int BlockSize = 65536, SaltSize = 16, TagSize = 16, Iterations = 600_000;

    private static AesGcm Key(string passphrase, byte[] salt) =>
        new(Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 32), TagSize);

    /// <summary>True if a file is an encrypted backup.</summary>
    public static bool IsEncrypted(string file)
    {
        using var stream = File.OpenRead(file);
        var start = new byte[Magic.Length];
        return stream.ReadAtLeast(start, start.Length, false) == start.Length && start.AsSpan().SequenceEqual(Magic);
    }

    /// <summary>Encrypts one stream into another.</summary>
    public static void Encrypt(Stream input, Stream output, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        using var aes = Key(passphrase, salt);
        output.Write(Magic);
        output.Write(salt);
        var plain = new byte[BlockSize];
        var cipher = new byte[BlockSize];
        var tag = new byte[TagSize];
        var nonce = new byte[12];
        for (long block = 0; ; block++)
        {
            var read = input.ReadAtLeast(plain, BlockSize, false);
            var last = read < BlockSize;
            BinaryPrimitives.WriteInt64BigEndian(nonce, block);
            aes.Encrypt(nonce, plain.AsSpan(0, read), cipher.AsSpan(0, read), tag, [last ? (byte)1 : (byte)0]);
            output.Write(cipher, 0, read);
            output.Write(tag);
            if (last) return;
        }
    }

    /// <summary>Decrypts one stream into another. Fails if the passphrase is wrong or the data was altered.</summary>
    public static void Decrypt(Stream input, Stream output, string passphrase)
    {
        var header = new byte[Magic.Length + SaltSize];
        if (input.ReadAtLeast(header, header.Length, false) != header.Length || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("This is not an encrypted backup.");
        using var aes = Key(passphrase, header[Magic.Length..]);
        var data = new byte[BlockSize + TagSize];
        var plain = new byte[BlockSize];
        var nonce = new byte[12];
        for (long block = 0; ; block++)
        {
            var read = input.ReadAtLeast(data, data.Length, false);
            if (read < TagSize) throw new InvalidDataException("The backup file is incomplete.");
            var length = read - TagSize;
            var last = length < BlockSize;
            BinaryPrimitives.WriteInt64BigEndian(nonce, block);
            try { aes.Decrypt(nonce, data.AsSpan(0, length), data.AsSpan(length, TagSize), plain.AsSpan(0, length), [last ? (byte)1 : (byte)0]); }
            catch (AuthenticationTagMismatchException) { throw new InvalidDataException("Wrong passphrase, or the backup file is damaged."); }
            output.Write(plain, 0, length);
            if (last) return;
        }
    }
}
