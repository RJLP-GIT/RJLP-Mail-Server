using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace RJLP.MailServer.Replication;

// What the two servers say to each other. Every message is a kind, a length and that many bytes.
internal enum Kind : byte
{
    Hello, Welcome,
    /// <summary>Ask for, and the answer with, the hash of every file held.</summary>
    Files, FileList,
    File, Delete,
    /// <summary>The start or middle of a large file; the last piece comes as File.</summary>
    FilePart,
    /// <summary>Ask for, and the answer with, the hash of every page of a database.</summary>
    Hashes, HashList,
    /// <summary>Changed pages of a database, and the word that the set is complete.</summary>
    Pages, Apply,
    /// <summary>Confirm that everything sent so far is safely stored.</summary>
    Sync, Done
}

internal sealed record Hello(string Token, int Epoch);

internal sealed record Welcome(int Epoch, bool TookOver);

internal static class Wire
{
    public const int MaxBody = 16 * 1024 * 1024;
    /// <summary>Files larger than this are sent in pieces.</summary>
    public const int Piece = 4 * 1024 * 1024;
    /// <summary>Length of the hash kept of a database page.</summary>
    public const int PageHash = 16;

    public static async Task SendAsync(Stream stream, Kind kind, ReadOnlyMemory<byte> body, CancellationToken stop)
    {
        var header = new byte[5];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), body.Length);
        await stream.WriteAsync(header, stop);
        await stream.WriteAsync(body, stop);
    }

    public static Task SendAsync<T>(Stream stream, Kind kind, T body, CancellationToken stop) where T : class =>
        SendAsync(stream, kind, (ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(body), stop);

    public static async Task<(Kind Kind, byte[] Body)> ReceiveAsync(Stream stream, CancellationToken stop, int limit = MaxBody)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, stop);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (length < 0 || length > limit) throw new IOException("The other server sent a message that is too large.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, stop);
        return ((Kind)header[0], body);
    }

    public static T Read<T>(byte[] body) => JsonSerializer.Deserialize<T>(body) ?? throw new IOException("The other server sent nothing.");

    // A name (a relative path) followed by bytes, as used for files and pages.
    public static byte[] Named(string name, ReadOnlySpan<byte> first, ReadOnlySpan<byte> rest = default)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var result = new byte[2 + bytes.Length + first.Length + rest.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result, (ushort)bytes.Length);
        bytes.CopyTo(result, 2);
        first.CopyTo(result.AsSpan(2 + bytes.Length));
        rest.CopyTo(result.AsSpan(2 + bytes.Length + first.Length));
        return result;
    }

    public static (string Name, ReadOnlyMemory<byte> Data) Unname(byte[] body)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(body);
        return (Encoding.UTF8.GetString(body, 2, length), body.AsMemory(2 + length));
    }
}
