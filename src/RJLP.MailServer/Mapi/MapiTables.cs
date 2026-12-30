namespace RJLP.MailServer.Mapi;

/// <summary>A table Outlook is paging through: folders, messages or attachments.</summary>
public sealed class MapiTable(Func<List<IPropertyObject>> load)
{
    private List<IPropertyObject>? _rows;
    private Func<IPropertyObject, bool>? _restriction;
    private List<(int Id, bool Descending)> _sort = [];

    public uint[] Columns { get; set; } = [];
    public int Position { get; set; }
    /// <summary>False for a table whose client asked not to be told of changes.</summary>
    public bool Notifies { get; init; } = true;
    /// <summary>The mailbox's change count when the rows were last read.</summary>
    public long Version { get; set; }

    public List<IPropertyObject> Rows
    {
        get
        {
            if (_rows is not null) return _rows;
            IEnumerable<IPropertyObject> rows = load();
            if (_restriction is not null) rows = rows.Where(_restriction);
            IOrderedEnumerable<IPropertyObject>? ordered = null;
            var comparer = Comparer<object?>.Create(MapiValues.Compare);
            foreach (var (id, descending) in _sort)
            {
                Func<IPropertyObject, object?> key = row => row.Get(id);
                ordered = ordered is null
                    ? descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer)
                    : descending ? ordered.ThenByDescending(key, comparer) : ordered.ThenBy(key, comparer);
            }
            return _rows = (ordered ?? rows).ToList();
        }
    }

    public void Sort(List<(int, bool)> order)
    {
        _sort = order;
        Reload();
        Position = 0;
    }

    public void Restrict(Func<IPropertyObject, bool>? restriction)
    {
        _restriction = restriction;
        Reload();
        Position = 0;
    }

    public void Reload() => _rows = null;
}

/// <summary>Something with rows of its own that a search can look into.</summary>
public interface ISubObjects
{
    IEnumerable<IPropertyObject> Sub(int id);
}

/// <summary>Comparing property values, and the search conditions built from them (MS-OXCDATA 2.12).</summary>
public static class MapiValues
{
    public static int Compare(object? a, object? b) => (a, b) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string x, string y) => string.Compare(x, y, StringComparison.OrdinalIgnoreCase),
        (DateTime x, DateTime y) => x.CompareTo(y),
        (bool x, bool y) => x.CompareTo(y),
        (byte[] x, byte[] y) => x.AsSpan().SequenceCompareTo(y),
        (short or int or long, short or int or long) => Convert.ToInt64(a).CompareTo(Convert.ToInt64(b)),
        _ => 0
    };

    /// <summary>Reads a restriction. Returns null if it uses something this server cannot evaluate.</summary>
    public static Func<IPropertyObject, bool>? ReadRestriction(MapiReader r, int depth = 0)
    {
        if (depth > 16) return null;
        var kind = r.U8();
        switch (kind)
        {
            case 0x00 or 0x01:
            {
                var count = r.U16();
                var parts = new List<Func<IPropertyObject, bool>>();
                for (var i = 0; i < count; i++)
                {
                    if (ReadRestriction(r, depth + 1) is not { } part) return null;
                    parts.Add(part);
                }
                return kind == 0 ? o => parts.All(p => p(o)) : o => parts.Any(p => p(o));
            }
            case 0x02:
                return ReadRestriction(r, depth + 1) is { } inner ? o => !inner(o) : null;
            case 0x03: // text content
            {
                var level = r.U16();
                var options = r.U16();
                var tag = r.U32();
                var valueTag = r.U32();
                if (PropValue.Read(r, (int)(valueTag & 0xFFFF)) is not string wanted) return null;
                var comparison = (options & 1) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                bool Matches(string text) => level switch
                {
                    0 => text.Equals(wanted, comparison),
                    2 => text.StartsWith(wanted, comparison),
                    _ => text.Contains(wanted, comparison)
                };
                return o => o.Get((int)(tag >> 16)) switch
                {
                    string text => Matches(text),
                    string[] many => many.Any(Matches), // categories
                    _ => false
                };
            }
            case 0x04: // property against a value
            {
                var operation = r.U8();
                var tag = r.U32();
                var valueTag = r.U32();
                var wanted = PropValue.Read(r, (int)(valueTag & 0xFFFF));
                if (operation > 5) return null;
                return o =>
                {
                    return o.Get((int)(tag >> 16)) is { } value && Holds(operation, Compare(value, wanted));
                };
            }
            case 0x05: // one property against another
            {
                var operation = r.U8();
                var first = (int)(r.U32() >> 16);
                var second = (int)(r.U32() >> 16);
                if (operation > 5) return null;
                return o => o.Get(first) is { } a && o.Get(second) is { } b && Holds(operation, Compare(a, b));
            }
            case 0x07: // the size of a value
            {
                var operation = r.U8();
                var tag = r.U32();
                long size = r.U32();
                if (operation > 5) return null;
                return o => o.Get((int)(tag >> 16)) is { } value && Holds(operation, ((long)Size(value)).CompareTo(size));
            }
            case 0x09: // any one of the recipients or attachments
            {
                var id = (int)(r.U32() >> 16);
                if (ReadRestriction(r, depth + 1) is not { } within) return null;
                return o => o is ISubObjects parts && parts.Sub(id).Any(within);
            }
            case 0x0B: // at most so many rows; the limit itself is not applied
            {
                r.U32();
                return ReadRestriction(r, depth + 1);
            }
            case 0x06: // bit mask
            {
                var operation = r.U8();
                var tag = r.U32();
                var mask = r.U32();
                return o => o.Get((int)(tag >> 16)) is int value && ((value & mask) == 0) == (operation == 0);
            }
            case 0x08: // exists
            {
                var tag = r.U32();
                return o => o.Get((int)(tag >> 16)) is not null;
            }
            case 0x0A: // comment: notes wrapped around another restriction
            {
                var count = r.U8();
                for (var i = 0; i < count; i++) PropValue.Read(r, (int)(r.U32() & 0xFFFF));
                return r.U8() == 0 ? _ => true : ReadRestriction(r, depth + 1);
            }
            default:
                return null;
        }
    }

    private static bool Holds(int operation, int c) =>
        operation switch { 0 => c < 0, 1 => c <= 0, 2 => c > 0, 3 => c >= 0, 4 => c == 0, _ => c != 0 };

    /// <summary>Writes a PropertyRow: the values of an object for a list of property tags.</summary>
    /// <param name="limit">Largest string or binary value; longer ones are cut short in tables, or refused.</param>
    public static void WriteRow(MapiWriter w, IPropertyObject o, uint[] tags, int limit, bool truncate)
    {
        var values = new (int Type, object? Value, uint Error)[tags.Length];
        var flagged = false;
        for (var i = 0; i < tags.Length; i++)
        {
            var type = (int)(tags[i] & 0xFFFF);
            var value = o.Get((int)(tags[i] >> 16));
            var error = MapiError.NotFound;
            if (value is not null && !PropValue.Fits(value, type)) value = null;
            if (value is not null && Size(value) > limit)
            {
                if (truncate) value = value switch { string s => s[..(limit / 2)], byte[] b => b[..limit], _ => value };
                else (value, error) = (null, MapiError.NotEnoughMemory);
            }
            values[i] = (type, value, error);
            flagged |= value is null;
        }
        w.U8(flagged ? 1 : 0);
        foreach (var (type, value, error) in values)
        {
            var actual = type != PropType.Unspecified ? type : value is null ? PropType.Error : PropValue.TypeOf(value);
            if (type == PropType.Unspecified) w.U16(actual);
            if (!flagged) PropValue.Write(w, actual, value!);
            else if (value is null) w.U8(0x0A).U32(error);
            else
            {
                w.U8(0);
                PropValue.Write(w, actual, value);
            }
        }
    }

    public static int Size(object value) => value switch
    {
        string s => (s.Length + 1) * 2,
        byte[] b => b.Length,
        _ => 8
    };
}
