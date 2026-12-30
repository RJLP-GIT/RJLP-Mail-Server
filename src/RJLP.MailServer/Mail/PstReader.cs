using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>A mail folder found in a PST file.</summary>
public sealed record PstFolder(string[] Path, IReadOnlyList<uint> Messages);

/// <summary>One message read from a PST file.</summary>
public sealed record PstMessage(MimeMessage Mime, DateTime? Received, bool Read, bool Flagged);

/// <summary>
/// Reads mail from an Outlook data file, following Microsoft's published [MS-PST] specification: the node and block
/// B-trees, heaps and property tables, and the folders and messages built on them. Both the ANSI and Unicode layouts
/// are read; password protection does not encrypt the file and is ignored.
///
/// The file is untrusted input, so every offset is checked, recursion is limited and sizes are capped.
/// </summary>
public sealed class PstReader : IDisposable
{
    private const int MaxNodeBytes = 150 * 1024 * 1024;
    private const uint RootFolder = 0x122, MessageStore = 0x21;
    private const int NormalFolder = 2, NormalMessage = 4, Attachment = 5;

    private readonly FileStream _file;
    private readonly bool _unicode;
    private readonly int _crypt;
    private readonly Dictionary<uint, (ulong Data, ulong Sub, uint Parent)> _nodes = [];
    private readonly Dictionary<ulong, (long Offset, int Length)> _blocks = [];

    // The three substitution tables of the specification (mpbbR, mpbbS and mpbbI) used to obscure data blocks.
    private static readonly byte[] Tables = Convert.FromBase64String("QTYTYqghbrv0FswEf2ToXR7yyyp0xV410pVHnpYtmohMfYQ/26wxtkhf9sTYOYvnIzs4jsjB3yWxIKVGYE6c+6rTVlFFfFUAB8krnYWbCaCPrbMPY6uJS9enFVpxZkK/JkprmPrqd1OycAUs/Vk6hn7OBuuCeFfHjUOvtBzUW83i6SdPwwhygM+w7/Uobb4wTTSS1Q48IjLl5PmfwtEKgRLh7pGDduOX5mGKF3mkt9yQelyMAqbKad5QGhGTuVKHWPztHTdJG2rgKTOZvWzZlPNAVG/wxnO41j5lGEQf3WcQ8QwZ7K4DoRR7qQv/+KPAogH3LrwkaHUN/rovtdDaPRRTD1azyHqc62VIFxYVnwLMVHyDAA0MC6JiqHbb2e3HxaTcrIV01tCnm66alnFmw2OZuN1zko6EfaVe0V2TsVdRUICJUpRPTgprvI1/bkdGQUBEARHLAz/39OGpjzw6+fvwGTCCCS7JnaCGSe5vTW3ELYE0JYcbiKr8BqESOP1MQnJkEzckanV3Q//mtEs2XOTYNT1FuSzstzErKQdoow5pexieITm+KBpbePUjyiqwrz7+BIzn5ZgyldP2Suim6unz1S9wIPIfBWetVRDOzeMnO9q618Im1JEd0hwiM/j68Vrvz5C2i7W9wL8Ilx5s4mHgxsFZq7tY3l/fYHl+sopH8bTmC2pySIVOnuvi+JRT4LugAuhaCavb47rGfMMQ3TkFljD1N2CCjMkTSmsd8/uPJpfKkRcBxDItbjGV/9kj0QBeedxEOxooxWFXIJA9g7lDvmfSRkJ2wG1bfrIPFik8qQNUDdpd3/a3x2LNjQbTaVyG1hT3pWZ1rLHpRSFwDIefdKQiTG+/H1aqLrN4M1Cwo5K8zxkcp2PLHk0+SxubT+fw7q06tVkE6kBVJVHleok4aFJ7/Ceu1736B/TMjl/vNZyEKxXVdzRJthIKf3GI/Z0YQX2T2Fgszv4kr964NsihgKaZmKgvDoFlc+TCoorU4RHQCIsq8u2aZD/BbPns");

    static PstReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Opens a file and indexes its contents.</summary>
    /// <exception cref="InvalidDataException">The file is not a PST that can be read.</exception>
    public PstReader(string path)
    {
        _file = File.OpenRead(path);
        try
        {
            var header = ReadAt(0, 564);
            if (header[0] != '!' || header[1] != 'B' || header[2] != 'D' || header[3] != 'N')
                throw new InvalidDataException("This is not an Outlook data file.");
            var version = U16(header, 10);
            if (version >= 36) throw new InvalidDataException("This Outlook data file uses a layout (OST 2013 or later) that cannot be read. Export it from Outlook as a .pst file.");
            _unicode = version >= 23;
            if (!_unicode && version is not (14 or 15)) throw new InvalidDataException("Unknown Outlook data file version.");
            _crypt = header[_unicode ? 513 : 461];
            if (_crypt > 2) throw new InvalidDataException("This Outlook data file is encrypted in a way that cannot be read.");

            WalkTree(Offset(header, _unicode ? 216 + 8 : 184 + 4), nodeTree: true, [], 0);
            WalkTree(Offset(header, _unicode ? 232 + 8 : 192 + 4), nodeTree: false, [], 0);
        }
        catch (Exception e) when (IsDamage(e))
        {
            _file.Dispose();
            throw new InvalidDataException("The Outlook data file is damaged.", e);
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    /// <summary>True for the errors that reading a damaged file can raise.</summary>
    public static bool IsDamage(Exception e) => e is ArgumentException or IndexOutOfRangeException or OverflowException
        or KeyNotFoundException or EndOfStreamException or FormatException;

    // ---- node database layer ----

    private static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    private static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static ulong U64(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b[at..]);
    private ulong Id(ReadOnlySpan<byte> b, int at) => _unicode ? U64(b, at) : U32(b, at);
    private long Offset(ReadOnlySpan<byte> b, int at) => checked((long)Id(b, at));
    private int IdSize => _unicode ? 8 : 4;

    private byte[] ReadAt(long offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > _file.Length)
            throw new InvalidDataException("The Outlook data file is truncated.");
        var buffer = new byte[length];
        _file.Position = offset;
        _file.ReadExactly(buffer);
        return buffer;
    }

    private void WalkTree(long offset, bool nodeTree, HashSet<long> seen, int depth)
    {
        if (depth > 12 || !seen.Add(offset)) throw new InvalidDataException("The Outlook data file index is damaged.");
        var page = ReadAt(offset, 512);
        var meta = _unicode ? 488 : 496;
        int count = page[meta], size = page[meta + 2], level = page[meta + 3];
        if (size < IdSize * 3 || count * size > meta) throw new InvalidDataException("The Outlook data file index is damaged.");
        for (var i = 0; i < count; i++)
        {
            var entry = page.AsSpan(i * size, size);
            if (level > 0)
                WalkTree(Offset(entry, IdSize * 2), nodeTree, seen, depth + 1);
            else if (nodeTree)
                _nodes[U32(entry, 0)] = (Id(entry, IdSize), Id(entry, IdSize * 2), U32(entry, IdSize * 3));
            else
                _blocks[Id(entry, 0) & ~1UL] = (Offset(entry, IdSize), U16(entry, IdSize * 2));
        }
    }

    private byte[] Block(ulong bid)
    {
        var (offset, length) = _blocks[bid & ~1UL];
        var data = ReadAt(offset, length);
        // Blocks that describe other blocks are stored in the clear.
        if ((bid & 2) == 0) Decode(data, (uint)bid);
        return data;
    }

    private void Decode(byte[] data, uint key)
    {
        ReadOnlySpan<byte> r = Tables.AsSpan(0, 256), s = Tables.AsSpan(256, 256), i = Tables.AsSpan(512, 256);
        if (_crypt == 1)
        {
            for (var n = 0; n < data.Length; n++) data[n] = i[data[n]];
        }
        else if (_crypt == 2)
        {
            var salt = (ushort)(key >> 16 ^ key);
            for (var n = 0; n < data.Length; n++, salt++)
            {
                byte low = (byte)salt, high = (byte)(salt >> 8);
                var b = r[(byte)(data[n] + low)];
                b = s[(byte)(b + high)];
                data[n] = (byte)(i[(byte)(b - high)] - low);
            }
        }
    }

    /// <summary>A node's data, one array per block, following the trees that large data is split into.</summary>
    private List<byte[]> Data(ulong bid)
    {
        var blocks = new List<byte[]>();
        long total = 0;
        if (bid != 0) Gather(bid, 0);
        return blocks;

        void Gather(ulong id, int depth)
        {
            var block = Block(id);
            if ((id & 2) != 0 && block.Length >= 8 && block[0] == 1)
            {
                if (depth > 2) throw new InvalidDataException("The Outlook data file has a damaged data tree.");
                var count = U16(block, 2);
                for (var n = 0; n < count; n++) Gather(Id(block, 8 + n * IdSize), depth + 1);
                return;
            }
            total += block.Length;
            if (total > MaxNodeBytes || blocks.Count > 100_000) throw new InvalidDataException("An item is too large to read.");
            blocks.Add(block);
        }
    }

    private static byte[] Join(List<byte[]> blocks)
    {
        if (blocks.Count == 1) return blocks[0];
        var all = new byte[blocks.Sum(b => b.Length)];
        var at = 0;
        foreach (var block in blocks)
        {
            block.CopyTo(all, at);
            at += block.Length;
        }
        return all;
    }

    private Dictionary<uint, (ulong Data, ulong Sub)> Subnodes(ulong bid)
    {
        var found = new Dictionary<uint, (ulong, ulong)>();
        if (bid != 0) Gather(bid, 0);
        return found;

        void Gather(ulong id, int depth)
        {
            var block = Block(id);
            if (depth > 2 || block.Length < 4 || block[0] != 2) throw new InvalidDataException("The Outlook data file has a damaged item.");
            int level = block[1], count = U16(block, 2), start = _unicode ? 8 : 4;
            for (var n = 0; n < count; n++)
            {
                if (level > 0) Gather(Id(block, start + n * IdSize * 2 + IdSize), depth + 1);
                else
                {
                    var at = start + n * IdSize * 3;
                    found[U32(block, at)] = (Id(block, at + IdSize), Id(block, at + IdSize * 2));
                }
                if (found.Count > 100_000) throw new InvalidDataException("An item has too many parts.");
            }
        }
    }

    // ---- lists, tables and properties layer ----

    /// <summary>A node read as a heap, with the parts that did not fit in it.</summary>
    private sealed class Heap(PstReader reader, ulong data, ulong sub)
    {
        private readonly List<byte[]> _blocks = reader.Data(data);
        public Dictionary<uint, (ulong Data, ulong Sub)> Parts { get; } = reader.Subnodes(sub);

        public byte ClientType => _blocks.Count > 0 && _blocks[0].Length > 11 && _blocks[0][2] == 0xEC
            ? _blocks[0][3] : throw new InvalidDataException("The Outlook data file has a damaged item.");
        public uint UserRoot => U32(_blocks[0], 4);

        public ReadOnlySpan<byte> Allocation(uint hid)
        {
            if (hid == 0) return [];
            var block = _blocks[(int)(hid >> 16)];
            var index = (int)(hid >> 5 & 0x7FF);
            int map = U16(block, 0), count = U16(block, map);
            if (index < 1 || index > count) throw new InvalidDataException("The Outlook data file has a damaged item.");
            int from = U16(block, map + 4 + (index - 1) * 2), to = U16(block, map + 4 + index * 2);
            return block.AsSpan(from, to - from);
        }

        /// <summary>Data referred to by an HNID: an allocation in the heap, or a whole subnode.</summary>
        public byte[] Value(uint hnid) => (hnid & 0x1F) == 0 ? Allocation(hnid).ToArray()
            : Parts.TryGetValue(hnid, out var part) ? Join(reader.Data(part.Data)) : [];

        public List<byte[]> Blocks(uint hnid) => (hnid & 0x1F) == 0 ? [Allocation(hnid).ToArray()]
            : Parts.TryGetValue(hnid, out var part) ? reader.Data(part.Data) : [];

        /// <summary>The leaf records of the B-tree kept in a heap.</summary>
        public List<byte[]> Records(uint headerHid)
        {
            var header = Allocation(headerHid);
            if (header.Length < 8 || header[0] != 0xB5) throw new InvalidDataException("The Outlook data file has a damaged item.");
            int key = header[1], size = header[2], levels = header[3];
            var records = new List<byte[]>();
            if (key == 0 || size == 0 || levels > 4) return records;
            Gather(U32(header, 4), levels);
            return records;

            void Gather(uint hid, int level)
            {
                var block = Allocation(hid);
                var step = level > 0 ? key + 4 : key + size;
                for (var at = 0; at + step <= block.Length; at += step)
                {
                    var record = block.Slice(at, step).ToArray();
                    if (level > 0) Gather(U32(record, key), level - 1);
                    else records.Add(record);
                    if (records.Count > 100_000) throw new InvalidDataException("A table is too large to read.");
                }
            }
        }
    }

    /// <summary>The properties of one object, or one row of a table.</summary>
    private sealed class Properties(Heap? heap)
    {
        /// <summary>Property id to type and raw value: the value itself when small, otherwise an HNID.</summary>
        public Dictionary<ushort, (ushort Type, byte[] Value)> Values { get; } = [];
        public Encoding Ansi { get; set; } = Encoding.GetEncoding(1252);

        private byte[]? Variable(ushort id) =>
            Values.TryGetValue(id, out var p) && heap is not null && p.Value.Length >= 4 ? heap.Value(U32(p.Value, 0)) : null;

        public string Text(ushort id)
        {
            if (!Values.TryGetValue(id, out var p) || p.Type is not (0x1F or 0x1E) || Variable(id) is not { } bytes) return "";
            var text = p.Type == 0x1F ? Encoding.Unicode.GetString(bytes) : Ansi.GetString(bytes);
            return text.TrimEnd('\0');
        }

        public byte[]? Binary(ushort id) => Values.TryGetValue(id, out var p) && p.Type == 0x102 ? Variable(id) : null;

        public int? Number(ushort id) => Values.TryGetValue(id, out var p) && p.Type is 2 or 3 or 0xB && p.Value.Length > 0
            ? p.Value.Length >= 4 ? (int)U32(p.Value, 0) : p.Value.Length >= 2 ? U16(p.Value, 0) : p.Value[0]
            : null;

        public DateTime? Time(ushort id)
        {
            if (!Values.TryGetValue(id, out var p) || p.Type != 0x40) return null;
            // Times are eight bytes: in a property list they sit in the heap, in a table inside the row.
            var bytes = p.Value.Length >= 8 ? p.Value : Variable(id);
            if (bytes is not { Length: >= 8 }) return null;
            var ticks = (long)U64(bytes, 0);
            return ticks > 0 && ticks < DateTime.MaxValue.Ticks - new DateTime(1601, 1, 1).Ticks ? DateTime.FromFileTimeUtc(ticks) : null;
        }
    }

    private Properties PropertiesOf(ulong data, ulong sub) => PropertiesOf(new Heap(this, data, sub));

    private static Properties PropertiesOf(Heap heap)
    {
        if (heap.ClientType != 0xBC) throw new InvalidDataException("The Outlook data file has a damaged item.");
        var properties = new Properties(heap);
        foreach (var record in heap.Records(heap.UserRoot))
            if (record.Length == 8) properties.Values[U16(record, 0)] = (U16(record, 2), record[4..8]);
        var codepage = properties.Number(0x3FFD) ?? properties.Number(0x3FDE);
        if (codepage is > 0 and < 65536) properties.Ansi = EncodingFor(codepage.Value);
        return properties;
    }

    private static Encoding EncodingFor(int codepage)
    {
        try { return Encoding.GetEncoding(codepage); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return Encoding.GetEncoding(1252); }
    }

    private List<Properties> Rows(ulong data, ulong sub, Encoding ansi)
    {
        var heap = new Heap(this, data, sub);
        var rows = new List<Properties>();
        if (heap.ClientType != 0x7C) return rows;
        var info = heap.Allocation(heap.UserRoot).ToArray();
        int columns = info[1], rowSize = U16(info, 8), bitmap = U16(info, 6);
        var rowData = U32(info, 14);
        if (rowSize == 0 || rowData == 0) return rows;
        foreach (var block in heap.Blocks(rowData))
            for (var start = 0; start + rowSize <= block.Length && rows.Count < 20_000; start += rowSize)
            {
                var row = new Properties(heap) { Ansi = ansi };
                for (var c = 0; c < columns; c++)
                {
                    var at = 22 + c * 8;
                    var tag = U32(info, at);
                    int offset = U16(info, at + 4), size = info[at + 6], bit = info[at + 7];
                    if ((block[start + bitmap + bit / 8] >> (7 - bit % 8) & 1) == 0) continue;
                    row.Values[(ushort)(tag >> 16)] = ((ushort)tag, block.AsSpan(start + offset, size).ToArray());
                }
                rows.Add(row);
            }
        return rows;
    }

    // ---- messaging layer ----

    /// <summary>The folders that hold mail, with paths relative to the top of the mailbox. The top itself has an empty path.</summary>
    public List<PstFolder> Folders()
    {
        var subtree = IpmSubtree();
        var names = new Dictionary<uint, (string Name, string Class)>();
        var messages = _nodes.Where(n => (n.Key & 0x1F) == NormalMessage)
            .GroupBy(n => n.Value.Parent).ToDictionary(g => g.Key, g => g.Select(n => n.Key).Order().ToList());
        var folders = new List<PstFolder>();
        foreach (var (nid, node) in _nodes.Where(n => (n.Key & 0x1F) == NormalFolder).OrderBy(n => n.Key))
        {
            var path = new List<string>();
            var current = nid;
            var mail = true;
            while (current != subtree && current != RootFolder && path.Count < 32 && _nodes.TryGetValue(current, out var at))
            {
                var (name, kind) = Describe(current, at.Data, at.Sub);
                if (current == nid) mail = kind.Length == 0 || kind.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase)
                    || kind.StartsWith("IPF.Imap", StringComparison.OrdinalIgnoreCase);
                path.Insert(0, name);
                current = at.Parent;
            }
            // Outside the mailbox tree are Outlook's own search and bookkeeping folders.
            if (current != subtree && subtree != RootFolder || !mail || path.Count == 0 && nid != subtree) continue;
            folders.Add(new PstFolder([.. path], messages.GetValueOrDefault(nid) ?? []));
        }
        return folders;

        (string, string) Describe(uint nid, ulong data, ulong sub)
        {
            if (names.TryGetValue(nid, out var known)) return known;
            try
            {
                var p = PropertiesOf(data, sub);
                var name = p.Text(0x3001);
                return names[nid] = (name.Length > 0 ? name : "Folder", p.Text(0x3613));
            }
            catch (Exception e) when (e is InvalidDataException || IsDamage(e))
            {
                return names[nid] = ("Folder", "");
            }
        }
    }

    private uint IpmSubtree()
    {
        try
        {
            if (_nodes.TryGetValue(MessageStore, out var store) && PropertiesOf(store.Data, store.Sub).Binary(0x35E0) is { Length: >= 24 } id
                && _nodes.ContainsKey(U32(id, 20)))
                return U32(id, 20);
        }
        catch (Exception e) when (e is InvalidDataException || IsDamage(e)) { }
        return RootFolder;
    }

    /// <summary>Reads a message and rebuilds it as MIME. Returns null for items that are not email.</summary>
    /// <exception cref="InvalidDataException">The message is damaged or too large.</exception>
    public PstMessage? Read(uint node)
    {
        try
        {
            var (data, sub, _) = _nodes[node];
            return Read(data, sub, node, 0);
        }
        catch (Exception e) when (IsDamage(e))
        {
            throw new InvalidDataException("The message is damaged.", e);
        }
    }

    private PstMessage? Read(ulong data, ulong sub, uint node, int depth)
    {
        var heap = new Heap(this, data, sub);
        var p = PropertiesOf(heap);
        var kind = p.Text(0x001A);
        if (kind.Length > 0 && !kind.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase)
            && !kind.StartsWith("IPM.Schedule", StringComparison.OrdinalIgnoreCase)
            && !kind.StartsWith("REPORT", StringComparison.OrdinalIgnoreCase)) return null;

        var mime = new MimeMessage();
        mime.Headers.Clear();
        CopyTransportHeaders(p.Text(0x007D), mime);

        var subject = p.Text(0x0037);
        // Outlook may prefix the subject with a marker and the length of its "RE:" part.
        if (subject.Length >= 2 && subject[0] == '\u0001') subject = subject[2..];
        if (!mime.Headers.Contains(HeaderId.Subject)) mime.Subject = subject;

        var delivered = p.Time(0x0E06);
        var submitted = p.Time(0x0039);
        if (!mime.Headers.Contains(HeaderId.Date) && (submitted ?? delivered) is { } sent) mime.Date = new DateTimeOffset(sent, TimeSpan.Zero);
        if (!mime.Headers.Contains(HeaderId.From))
        {
            var from = Mailbox(p.Text(0x0042) is { Length: > 0 } n ? n : p.Text(0x0C1A), p.Text(0x5D02), p.Text(0x0065), p.Text(0x5D01), p.Text(0x0C1F));
            if (from is not null) mime.From.Add(from);
        }
        if (!mime.Headers.Contains(HeaderId.To) && !mime.Headers.Contains(HeaderId.Cc)) AddRecipients(heap, p.Ansi, mime);
        if (!mime.Headers.Contains(HeaderId.MessageId))
        {
            // Derived from the content, so that importing the same file again finds the same message.
            var id = p.Text(0x1035).Trim('<', '>', ' ');
            if (id.Length == 0)
                id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{subject}|{delivered:O}|{submitted:O}|{node}")))[..32].ToLowerInvariant() + "@pst-import";
            mime.Headers.Add(HeaderId.MessageId, $"<{new string(id.Where(c => c is > ' ' and < (char)127 and not ('<' or '>')).ToArray())}>");
        }
        if (!mime.Headers.Contains(HeaderId.InReplyTo) && p.Text(0x1042) is { Length: > 0 } reply)
            mime.Headers.Add(HeaderId.InReplyTo, new string(reply.Where(c => !char.IsControl(c)).ToArray()));

        mime.Body = Body(heap, p, depth);
        var flags = p.Number(0x0E07) ?? 0;
        return new PstMessage(mime, delivered ?? submitted, (flags & 1) != 0, p.Number(0x1090) == 2);
    }

    private static void CopyTransportHeaders(string text, MimeMessage mime)
    {
        if (text.Length == 0) return;
        // Some headers start with a title line from Outlook that is not a header.
        var lines = text.ReplaceLineEndings("\n").Split('\n').SkipWhile(l => !IsHeader(l)).TakeWhile(l => l.Length > 0).ToList();
        if (lines.Count == 0) return;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n\r\n"));
            foreach (var header in HeaderList.Load(stream))
                if (!header.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
                    && !header.Field.Equals("MIME-Version", StringComparison.OrdinalIgnoreCase))
                    mime.Headers.Add(header);
        }
        catch (FormatException)
        {
            // The properties of the message are used instead.
        }

        static bool IsHeader(string line)
        {
            var colon = line.IndexOf(':');
            return colon > 0 && line[..colon].All(c => c is > ' ' and < (char)127);
        }
    }

    /// <summary>An address, preferring Internet addresses over Exchange's internal ones.</summary>
    private static MailboxAddress? Mailbox(string name, params string[] candidates)
    {
        var address = candidates.Select(c => c.Trim()).FirstOrDefault(c =>
            c.Contains('@') && !c.Any(x => x is <= ' ' or '<' or '>' or '"' or ','));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim().Trim('\'');
        if (address is null && name.Length == 0) return null;
        return new MailboxAddress(name == address ? "" : name, address ?? "unknown@unknown.invalid");
    }

    private void AddRecipients(Heap heap, Encoding ansi, MimeMessage mime)
    {
        if (!heap.Parts.TryGetValue(0x692, out var table)) return;
        foreach (var row in Rows(table.Data, table.Sub, ansi))
        {
            var mailbox = Mailbox(row.Text(0x3001), row.Text(0x39FE), row.Text(0x3003));
            if (mailbox is null) continue;
            (row.Number(0x0C15) switch { 2 => mime.Cc, 3 => mime.Bcc, _ => mime.To }).Add(mailbox);
        }
    }

    private MimeEntity Body(Heap message, Properties p, int depth)
    {
        var builder = new BodyBuilder();
        var text = p.Text(0x1000);
        var html = p.Values.TryGetValue(0x1013, out var h) && h.Type == 0x102
            ? p.Binary(0x1013) is { } raw ? EncodingFor(p.Number(0x3FDE) ?? 65001).GetString(raw).TrimEnd('\0') : ""
            : p.Text(0x1013);
        if (text.Length > 0) builder.TextBody = text;
        if (html.Length > 0) builder.HtmlBody = html;
        if (text.Length == 0 && html.Length == 0) builder.TextBody = "";

        long total = 0;
        foreach (var (nid, part) in message.Parts.Where(n => (n.Key & 0x1F) == Attachment).OrderBy(n => n.Key))
        {
            var heap = new Heap(this, part.Data, part.Sub);
            var a = PropertiesOf(heap);
            a.Ansi = p.Ansi;
            var name = a.Text(0x3707) is { Length: > 0 } full ? full : a.Text(0x3704) is { Length: > 0 } shortName ? shortName : a.Text(0x3001);
            name = new string(name.Where(c => !char.IsControl(c) && c is not ('/' or '\\')).ToArray());

            if (a.Number(0x3705) == 5)
            {
                // A message attached to a message.
                if (depth >= 3 || !a.Values.TryGetValue(0x3701, out var value) || value.Type != 0x000D) continue;
                var reference = heap.Allocation(U32(value.Value, 0));
                if (reference.Length < 4 || !heap.Parts.TryGetValue(U32(reference, 0), out var inner)) continue;
                if (Read(inner.Data, inner.Sub, nid, depth + 1) is { } embedded)
                    builder.Attachments.Add(new MessagePart { Message = embedded.Mime });
                continue;
            }

            if (a.Binary(0x3701) is not { } content) continue;
            if ((total += content.Length) > MaxNodeBytes) throw new InvalidDataException("The attachments are too large.");
            if (!ContentType.TryParse(a.Text(0x370E), out var type)) type = new ContentType("application", "octet-stream");
            if (name.Length == 0) name = "attachment";
            var id = a.Text(0x3712).Trim('<', '>', ' ');
            var inline = id.Length > 0 && !id.Any(char.IsControl) && html.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase);
            var entity = (inline ? builder.LinkedResources : builder.Attachments).Add(name, content, type);
            if (inline) entity.ContentId = id;
        }
        return builder.ToMessageBody();
    }
}
