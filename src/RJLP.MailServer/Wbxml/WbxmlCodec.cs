using System.Text;

namespace RJLP.MailServer.Wbxml;

/// <summary>Malformed or unsupported WBXML.</summary>
public sealed class WbxmlException(string message) : Exception(message);

/// <summary>The subset of WBXML 1.3 used by ActiveSync (MS-ASWBXML): no attributes, UTF-8.</summary>
public static class WbxmlCodec
{
    private const byte SwitchPage = 0x00, End = 0x01, StrI = 0x03, StrT = 0x83, Opaque = 0xC3, HasContent = 0x40;
    private const int MaxDepth = 64;
    private const int MaxElements = 200_000;

    /// <summary>Serializes a document.</summary>
    public static byte[] Encode(WbxmlNode root)
    {
        using var ms = new MemoryStream();
        ms.Write([0x03, 0x01, 0x6A, 0x00]); // version 1.3, unknown public id, UTF-8, empty string table
        byte page = 0;
        Write(ms, root, ref page);
        return ms.ToArray();
    }

    private static void Write(MemoryStream ms, WbxmlNode node, ref byte page)
    {
        var (p, token) = CodePages.Lookup(node.Name);
        if (p != page)
        {
            ms.WriteByte(SwitchPage);
            ms.WriteByte(p);
            page = p;
        }
        var text = node.Text?.Replace("\0", "");
        var hasContent = node.Children.Count > 0 || !string.IsNullOrEmpty(text) || node.Opaque is not null;
        ms.WriteByte((byte)(hasContent ? token | HasContent : token));
        if (!hasContent) return;

        if (!string.IsNullOrEmpty(text))
        {
            ms.WriteByte(StrI);
            ms.Write(Encoding.UTF8.GetBytes(text));
            ms.WriteByte(0);
        }
        if (node.Opaque is { } data)
        {
            ms.WriteByte(Opaque);
            WriteMultiByte(ms, data.Length);
            ms.Write(data);
        }
        foreach (var child in node.Children) Write(ms, child, ref page);
        ms.WriteByte(End);
    }

    private static void WriteMultiByte(MemoryStream ms, int value)
    {
        Span<byte> buf = stackalloc byte[5];
        var i = 4;
        buf[i] = (byte)(value & 0x7F);
        while ((value >>= 7) > 0) buf[--i] = (byte)(0x80 | (value & 0x7F));
        ms.Write(buf[i..]);
    }

    /// <summary>Parses a document, enforcing size and depth limits because input is untrusted.</summary>
    public static WbxmlNode Decode(byte[] data)
    {
        var r = new Reader(data);
        r.Byte();                         // version
        if (r.MultiByte() == 0) r.MultiByte(); // public id (0 means string table index follows)
        r.MultiByte();                    // charset
        var table = r.Bytes(r.MultiByte());

        var stack = new Stack<WbxmlNode>();
        WbxmlNode? root = null;
        var page = 0;
        var count = 0;
        while (!r.Eof)
        {
            var b = r.Byte();
            switch (b)
            {
                case SwitchPage:
                    page = r.Byte();
                    break;
                case End:
                    if (stack.Count == 0) throw new WbxmlException("Unbalanced END");
                    stack.Pop();
                    if (stack.Count == 0) return root!;
                    break;
                case StrI:
                    AppendText(stack, r.CString());
                    break;
                case StrT:
                    var offset = r.MultiByte();
                    if (offset >= table.Length) throw new WbxmlException("Bad string table reference");
                    var end = Array.IndexOf(table, (byte)0, offset);
                    AppendText(stack, Encoding.UTF8.GetString(table, offset, (end < 0 ? table.Length : end) - offset));
                    break;
                case Opaque:
                    if (stack.Count == 0) throw new WbxmlException("Data outside element");
                    stack.Peek().Opaque = r.Bytes(r.MultiByte());
                    break;
                default:
                    if ((b & 0x80) != 0) throw new WbxmlException("Attributes are not supported");
                    if (++count > MaxElements) throw new WbxmlException("Document too large");
                    var node = new WbxmlNode(CodePages.NameOf(page, b & 0x3F));
                    if (stack.Count > 0) stack.Peek().Children.Add(node);
                    else root ??= node;
                    if ((b & HasContent) != 0)
                    {
                        if (stack.Count >= MaxDepth) throw new WbxmlException("Document too deep");
                        stack.Push(node);
                    }
                    else if (stack.Count == 0) return node;
                    break;
            }
        }
        throw new WbxmlException("Truncated document");
    }

    private static void AppendText(Stack<WbxmlNode> stack, string s)
    {
        if (stack.Count == 0) throw new WbxmlException("Text outside element");
        stack.Peek().Text += s;
    }

    private sealed class Reader(byte[] data)
    {
        private int _pos;
        public bool Eof => _pos >= data.Length;
        public byte Byte() => Eof ? throw new WbxmlException("Truncated document") : data[_pos++];

        public int MultiByte()
        {
            var value = 0L;
            for (var i = 0; i < 5; i++)
            {
                var b = Byte();
                value = (value << 7) | (uint)(b & 0x7F);
                if ((b & 0x80) == 0)
                    return value <= int.MaxValue ? (int)value : throw new WbxmlException("Integer overflow");
            }
            throw new WbxmlException("Integer overflow");
        }

        public byte[] Bytes(int length)
        {
            if (length < 0 || length > data.Length - _pos) throw new WbxmlException("Truncated document");
            var result = data.AsSpan(_pos, length).ToArray();
            _pos += length;
            return result;
        }

        public string CString()
        {
            var end = Array.IndexOf(data, (byte)0, _pos);
            if (end < 0) throw new WbxmlException("Unterminated string");
            var s = Encoding.UTF8.GetString(data, _pos, end - _pos);
            _pos = end + 1;
            return s;
        }
    }
}
