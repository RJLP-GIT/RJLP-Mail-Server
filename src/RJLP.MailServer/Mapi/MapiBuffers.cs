using System.Buffers.Binary;
using System.Text;

namespace RJLP.MailServer.Mapi;

/// <summary>Reads the little-endian structures of the MAPI protocols. Running past the end throws.</summary>
public sealed class MapiReader(byte[] data, int start = 0, int? end = null)
{
    private readonly int _end = end ?? data.Length;
    public int Position { get; private set; } = start;
    public int Remaining => _end - Position;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining) throw new InvalidDataException("The request is shorter than it says.");
        var span = data.AsSpan(Position, count);
        Position += count;
        return span;
    }

    public byte U8() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public byte[] Bytes(int count) => Take(count).ToArray();
    public Guid Guid() => new(Take(16));

    /// <summary>A null-terminated 8-bit string.</summary>
    public string Ascii()
    {
        var length = data.AsSpan(Position, Remaining).IndexOf((byte)0);
        if (length < 0) throw new InvalidDataException("A string has no end.");
        var text = Encoding.Latin1.GetString(Take(length));
        Take(1);
        return text;
    }

    /// <summary>A null-terminated UTF-16 string.</summary>
    public string Unicode()
    {
        var text = new StringBuilder();
        for (var c = U16(); c != 0; c = U16()) text.Append((char)c);
        return text.ToString();
    }
}

/// <summary>Writes the little-endian structures of the MAPI protocols.</summary>
public sealed class MapiWriter
{
    private readonly MemoryStream _stream = new();
    public int Length => (int)_stream.Length;
    public byte[] ToArray() => _stream.ToArray();

    public MapiWriter U8(int value) { _stream.WriteByte((byte)value); return this; }
    public MapiWriter Bool(bool value) => U8(value ? 1 : 0);

    public MapiWriter U16(int value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)value);
        _stream.Write(b);
        return this;
    }

    public MapiWriter U32(uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        _stream.Write(b);
        return this;
    }

    public MapiWriter U64(ulong value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, value);
        _stream.Write(b);
        return this;
    }

    public MapiWriter Bytes(ReadOnlySpan<byte> value) { _stream.Write(value); return this; }
    public MapiWriter Guid(Guid value) => Bytes(value.ToByteArray());
    public MapiWriter Ascii(string value) => Bytes(Encoding.Latin1.GetBytes(value)).U8(0);
    public MapiWriter Unicode(string value) => Bytes(Encoding.Unicode.GetBytes(value)).U16(0);
}

/// <summary>The RPC_HEADER_EXT framing of MS-OXCRPC: obfuscated and compressed buffers from Outlook.</summary>
public static class RpcBuffer
{
    private const int Compressed = 1, Obfuscated = 2, Last = 4;
    private const int MaxExpanded = 1024 * 1024;

    /// <summary>The payload of one or more chained buffers.</summary>
    public static byte[] Unpack(byte[] buffer)
    {
        var reader = new MapiReader(buffer);
        var result = new MemoryStream();
        int flags;
        do
        {
            reader.U16(); // version
            flags = reader.U16();
            var size = reader.U16();
            var actual = reader.U16();
            var payload = reader.Bytes(size);
            if ((flags & Obfuscated) != 0)
                for (var i = 0; i < payload.Length; i++) payload[i] ^= 0xA5;
            if ((flags & Compressed) != 0) payload = Decompress(payload, actual);
            result.Write(payload);
            if (result.Length > MaxExpanded) throw new InvalidDataException("The buffer is too large.");
        } while ((flags & Last) == 0 && reader.Remaining > 0);
        return result.ToArray();
    }

    /// <summary>Frames a payload, neither compressed nor obfuscated.</summary>
    public static byte[] Pack(byte[] payload) =>
        new MapiWriter().U16(0).U16(Last).U16(payload.Length).U16(payload.Length).Bytes(payload).ToArray();

    /// <summary>The LZ77 "DIRECT2" decompression of MS-OXCRPC 3.1.4.1.</summary>
    public static byte[] Decompress(byte[] input, int size)
    {
        var output = new byte[size];
        var reader = new MapiReader(input);
        var written = 0;
        uint mask = 0;
        var bits = 0;
        var shared = -1; // a byte whose high half waits for the next long match
        while (written < size)
        {
            if (bits == 0)
            {
                mask = reader.U32();
                bits = 32;
            }
            var match = (mask & (1u << --bits)) != 0;
            if (!match)
            {
                output[written++] = reader.U8();
                continue;
            }
            var metadata = reader.U16();
            var offset = (metadata >> 3) + 1;
            var length = metadata & 7;
            if (length == 7)
            {
                int nibble;
                if (shared < 0)
                {
                    shared = reader.U8();
                    nibble = shared & 0x0F;
                }
                else
                {
                    nibble = shared >> 4;
                    shared = -1;
                }
                length += nibble;
                if (nibble == 15)
                {
                    var extra = reader.U8();
                    length += extra;
                    if (extra == 255) length = reader.U16();
                }
            }
            length += 3;
            if (offset > written || written + length > size) throw new InvalidDataException("The compressed data is damaged.");
            for (var i = 0; i < length; i++, written++) output[written] = output[written - offset];
        }
        return output;
    }
}
