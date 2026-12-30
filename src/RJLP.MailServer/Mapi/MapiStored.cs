namespace RJLP.MailServer.Mapi;

/// <summary>How properties Outlook asked the server to keep are written to the database.</summary>
public static class MapiStored
{
    public static byte[] Write(IEnumerable<(int Id, object Value)> properties)
    {
        var output = new MemoryStream();
        using var w = new BinaryWriter(output);
        foreach (var (id, value) in properties)
        {
            void Head(byte type)
            {
                w.Write(id);
                w.Write(type);
            }
            void Binary(byte[] data)
            {
                w.Write(data.Length);
                w.Write(data);
            }
            switch (value)
            {
                case short v: Head(1); w.Write(v); break;
                case int v: Head(2); w.Write(v); break;
                case long v: Head(3); w.Write(v); break;
                case bool v: Head(4); w.Write(v); break;
                case double v: Head(5); w.Write(v); break;
                case string v: Head(6); w.Write(v); break;
                case DateTime v: Head(7); w.Write(v.Ticks); break;
                case Guid v: Head(8); Binary(v.ToByteArray()); break;
                case byte[] v: Head(9); Binary(v); break;
                case string[] v:
                    Head(10);
                    w.Write(v.Length);
                    foreach (var text in v) w.Write(text);
                    break;
                case byte[][] v:
                    Head(11);
                    w.Write(v.Length);
                    foreach (var data in v) Binary(data);
                    break;
            }
        }
        w.Flush();
        return output.ToArray();
    }

    public static Dictionary<int, object> Read(byte[] data)
    {
        var result = new Dictionary<int, object>();
        using var r = new BinaryReader(new MemoryStream(data));
        byte[] Binary() => r.ReadBytes(r.ReadInt32());
        while (r.BaseStream.Position < r.BaseStream.Length)
        {
            var id = r.ReadInt32();
            object value = r.ReadByte() switch
            {
                1 => r.ReadInt16(),
                2 => r.ReadInt32(),
                3 => r.ReadInt64(),
                4 => r.ReadBoolean(),
                5 => r.ReadDouble(),
                6 => r.ReadString(),
                7 => new DateTime(r.ReadInt64(), DateTimeKind.Utc),
                8 => new Guid(Binary()),
                9 => Binary(),
                10 => Enumerable.Range(0, r.ReadInt32()).Select(_ => r.ReadString()).ToArray(),
                11 => Enumerable.Range(0, r.ReadInt32()).Select(_ => Binary()).ToArray(),
                _ => throw new InvalidDataException("Stored properties cannot be read.")
            };
            result[id] = value;
        }
        return result;
    }
}
