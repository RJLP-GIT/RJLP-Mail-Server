namespace RJLP.MailServer.Mapi;

/// <summary>
/// A set of identifiers, each a replica and a six byte counter, held as ranges. This is how Outlook and the
/// server tell each other what a cache already holds (MS-OXCFXICS 2.2.2).
/// </summary>
public sealed class IdSet
{
    private readonly Dictionary<Guid, List<(ulong Low, ulong High)>> _ranges = [];

    public void Add(Guid replica, ulong low, ulong high)
    {
        if (high < low) return;
        if (!_ranges.TryGetValue(replica, out var list)) _ranges[replica] = list = [];
        var at = First(list, low == 0 ? 0 : low - 1);
        while (at < list.Count && list[at].Low <= high + 1)
        {
            low = Math.Min(low, list[at].Low);
            high = Math.Max(high, list[at].High);
            list.RemoveAt(at);
        }
        list.Insert(at, (low, high));
    }

    public void Add(Guid replica, ulong value) => Add(replica, value, value);

    public bool Contains(Guid replica, ulong value) =>
        _ranges.TryGetValue(replica, out var list) && First(list, value) is var at && at < list.Count && list[at].Low <= value;

    // The first range that ends at or after a value; they are in order and do not touch.
    private static int First(List<(ulong Low, ulong High)> list, ulong value)
    {
        int low = 0, high = list.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (list[mid].High < value) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    /// <summary>Every value of a replica that is not in <paramref name="keep"/>, as ranges.</summary>
    public IEnumerable<(ulong Low, ulong High)> Except(Guid replica, IEnumerable<ulong> keep)
    {
        if (!_ranges.TryGetValue(replica, out var list)) yield break;
        var kept = keep.Order().ToList();
        foreach (var (low, high) in list)
        {
            var from = low;
            var at = kept.BinarySearch(low);
            for (at = at < 0 ? ~at : at; at < kept.Count && kept[at] <= high; at++)
            {
                if (kept[at] > from) yield return (from, kept[at] - 1);
                from = kept[at] + 1;
            }
            if (from <= high) yield return (from, high);
        }
    }

    private static void WriteGlobset(MapiWriter w, IEnumerable<(ulong Low, ulong High)> ranges)
    {
        foreach (var (low, high) in ranges)
        {
            w.U8(0x52); // a range
            WriteCounter(w, low);
            WriteCounter(w, high);
        }
        w.U8(0x00);
    }

    private static void WriteCounter(MapiWriter w, ulong value)
    {
        for (var i = 5; i >= 0; i--) w.U8((int)(value >> (8 * i)) & 0xFF);
    }

    /// <summary>The form used for synchronisation state: a replica GUID before each set.</summary>
    public byte[] Serialize()
    {
        var w = new MapiWriter();
        foreach (var (guid, list) in _ranges.OrderBy(p => Convert.ToHexString(p.Key.ToByteArray()), StringComparer.Ordinal))
        {
            w.Guid(guid);
            WriteGlobset(w, list);
        }
        return w.ToArray();
    }

    /// <summary>The form used for deletions and read marks: the two byte replica number (1) before the set.</summary>
    public static byte[] SerializeShort(IEnumerable<(ulong Low, ulong High)> ranges)
    {
        var w = new MapiWriter().U16(1);
        WriteGlobset(w, ranges);
        return w.ToArray();
    }

    public static IdSet Parse(byte[] data)
    {
        var set = new IdSet();
        var r = new MapiReader(data);
        while (r.Remaining >= 17)
        {
            var guid = r.Guid();
            var common = new List<byte>(6);
            var pushes = new Stack<int>();
            ulong Value(IEnumerable<byte> tail) => common.Concat(tail).Aggregate(0UL, (v, b) => v << 8 | b);
            for (var command = r.U8(); command != 0; command = r.U8())
            {
                if (command is >= 1 and <= 6)
                {
                    if (common.Count + command > 6) throw new InvalidDataException("A damaged id set.");
                    common.AddRange(r.Bytes(command));
                    if (common.Count == 6) // a complete value: nothing stays on the stack
                    {
                        set.Add(guid, Value([]));
                        common.RemoveRange(6 - command, command);
                    }
                    else pushes.Push(command);
                }
                else if (command == 0x50 && pushes.Count > 0)
                {
                    var count = pushes.Pop();
                    common.RemoveRange(common.Count - count, count);
                }
                else if (command == 0x42 && common.Count == 5)
                {
                    var start = r.U8();
                    var bits = r.U8();
                    set.Add(guid, Value([start]));
                    for (var i = 0; i < 8; i++)
                        if ((bits & 1 << i) != 0) set.Add(guid, Value([(byte)(start + i + 1)]));
                }
                else if (command == 0x52)
                {
                    var low = Value(r.Bytes(6 - common.Count));
                    var high = Value(r.Bytes(6 - common.Count));
                    set.Add(guid, low, high);
                }
                else throw new InvalidDataException("A damaged id set.");
            }
        }
        return set;
    }
}

/// <summary>Writes a FastTransfer stream (MS-OXCFXICS 2.2.4): markers and tagged property values.</summary>
public sealed class FastTransferWriter(Func<int, (Guid Set, uint Lid, string? Name)?> named)
{
    public const uint StartRecipient = 0x40030003, EndRecipient = 0x40040003, NewAttach = 0x40000003, EndAttach = 0x400E0003, StartEmbed = 0x40010003, EndEmbed = 0x40020003,
        Change = 0x40120003, Deletions = 0x40130003, End = 0x40140003, ReadChanges = 0x402F0003, Message = 0x40150003,
        StateBegin = 0x403A0003, StateEnd = 0x403B0003, DeleteProperties = 0x40160003,
        StartSubfolder = 0x400A0003, EndFolder = 0x400B0003, StartMessage = 0x400C0003, EndMessage = 0x400D0003,
        StartAssociated = 0x40100003;

    private readonly MapiWriter _w = new();
    // The stretches that must arrive whole.
    private readonly List<(int Start, int End)> _whole = [];
    private byte[]? _done;
    public int Length => _w.Length;
    public byte[] ToArray() => _done ??= _w.ToArray();
    public ReadOnlySpan<byte> Slice(int start, int length) => ToArray().AsSpan(start, length);

    /// <summary>Where a piece starting at <paramref name="from"/> and no longer than <paramref name="room"/> may end.</summary>
    public int Cut(int from, int room)
    {
        var end = from + room;
        if (end >= Length) return Length;
        // Stretches are recorded in order, so the one holding the end is found by halving.
        int low = 0, high = _whole.Count - 1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            if (_whole[mid].End <= end) low = mid + 1;
            else if (_whole[mid].Start >= end) high = mid - 1;
            else return Math.Max(from, _whole[mid].Start);
        }
        return end;
    }

    private void Whole(Action write)
    {
        var start = _w.Length;
        write();
        _whole.Add((start, _w.Length));
    }

    public void Marker(uint marker) => Whole(() => _w.U32(marker));

    public void Property(int id, object value) => Property(id, PropValue.TypeOf(value), value);

    /// <param name="declared">The type named in the tag, where it differs from how the value is written.</param>
    public void Property(int id, int type, object value, int? declared = null)
    {
        Whole(() =>
        {
            _w.U16(declared ?? type).U16(id);
            if (id >= 0x8000)
            {
                var name = named(id) ?? (Guid.Empty, (uint)id, null);
                _w.Guid(name.Set);
                if (name.Name is null) _w.U8(0).U32(name.Lid);
                else _w.U8(1).Unicode(name.Name);
            }
        });
        Value(type, value);
    }

    private void Value(int type, object value)
    {
        if ((type & PropType.Multiple) != 0)
        {
            var items = (Array)value;
            Whole(() => _w.U32((uint)items.Length));
            foreach (var item in items) Value(type & ~PropType.Multiple, item!);
            return;
        }
        switch (type)
        {
            case PropType.Boolean: Whole(() => _w.U16((bool)value ? 1 : 0)); break;
            case PropType.Unicode or PropType.String8 or PropType.Binary or PropType.ServerId or PropType.Object:
                var bytes = value switch
                {
                    byte[] b => b,
                    string s when type == PropType.String8 => [.. System.Text.Encoding.UTF8.GetBytes(s), 0],
                    string s => [.. System.Text.Encoding.Unicode.GetBytes(s), 0, 0],
                    _ => []
                };
                Whole(() => _w.U32((uint)bytes.Length));
                _w.Bytes(bytes); // may be cut anywhere
                break;
            default: Whole(() => PropValue.Write(_w, type, value)); break;
        }
    }
}
