using System.Text;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// The address book (MS-OXNSPI carried as MS-OXCMAPIHTTP requests): one list holding every mailbox and every
/// distribution list with an address. Outlook looks itself up here while setting up a profile.
/// </summary>
public static class Nspi
{
    /// <summary>The provider id inside permanent address book entry ids.</summary>
    public static readonly byte[] Provider =
        [0xDC, 0xA7, 0x40, 0xC8, 0xC0, 0x42, 0x10, 0x1A, 0xB4, 0xB9, 0x08, 0x00, 0x2B, 0x2F, 0xE1, 0x82];

    private static readonly Guid ServerGuid = new("6d5e1f0a-33c4-4b7b-9a0e-7f2f3c8b1a55");

    private const uint Beginning = 0, Current = 1, End = 2, ErrorsReturned = 0x00040380;
    private const uint Unresolved = 0, Ambiguous = 1, Resolved = 2;

    private sealed record Entry(uint Id, string Name, string Email, IPropertyObject Properties);

    private struct Stat
    {
        public uint SortType, Container, CurrentRec;
        public int Delta;
        public uint Position, Total, CodePage, TemplateLocale, SortLocale;

        public static Stat Read(MapiReader r) => new()
        {
            SortType = r.U32(), Container = r.U32(), CurrentRec = r.U32(), Delta = unchecked((int)r.U32()),
            Position = r.U32(), Total = r.U32(), CodePage = r.U32(), TemplateLocale = r.U32(), SortLocale = r.U32()
        };

        public readonly void Write(MapiWriter w) => w.U32(SortType).U32(Container).U32(CurrentRec)
            .U32(unchecked((uint)Delta)).U32(Position).U32(Total).U32(CodePage).U32(TemplateLocale).U32(SortLocale);
    }

    // The columns sent when Outlook does not say which it wants.
    private static readonly uint[] DefaultColumns =
    [
        0x0FF90102, 0x0FFE0003, 0x39000003, 0x0FFF0102, 0x3001001F, 0x3002001F, 0x3003001F, 0x39FE001F
    ];

    private static List<Entry> Entries(MailStore store)
    {
        var list = new List<Entry>();
        var profiles = store.Profiles();
        var company = store.Organization().Company;
        foreach (var user in store.Users().Where(u => u.Enabled))
        {
            var entry = Make(0x1000 + (uint)user.Id, user.DisplayName, user.Email, group: false);
            var person = profiles.GetValueOrDefault(user.Id) ?? new Profile();
            foreach (var (tag, value) in new[] { (Pid.GivenName, person.FirstName), (Pid.Surname, person.LastName), (Pid.JobTitle, person.JobTitle),
                         (Pid.DepartmentName, person.Department), (Pid.OfficeLocation, person.Office), (Pid.BusinessPhone, person.Phone),
                         (Pid.MobilePhone, person.Mobile), (Pid.CompanyName, company) })
                if (value.Length > 0) ((PropertyBag)entry.Properties)[tag] = value;
            list.Add(entry);
        }
        foreach (var group in store.Groups())
            if (group.Address is { Length: > 0 } address)
                list.Add(Make(0x1000000 + (uint)group.Id, group.Name, address, group: true));
        return [.. list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static Entry Make(uint id, string name, string email, bool group)
    {
        var dn = MapiMailbox.DnOf(email);
        var displayType = group ? 1 : 0;
        var entryId = MapiMailbox.AddressBookEntryId(dn, displayType);
        var account = email[..Math.Max(0, email.IndexOf('@'))];
        return new(id, name, email, new PropertyBag
        {
            [Pid.DisplayName] = name,
            [Pid.TransmittableDisplayName] = name,
            [Pid.AddressBookDisplayNamePrintable] = account,
            [Pid.Account] = account,
            [Pid.SmtpAddress] = email,
            [Pid.EmailAddress] = dn,
            [Pid.AddressType] = "EX",
            [Pid.ObjectType] = group ? 8 : 6,
            [Pid.DisplayType] = displayType,
            [Pid.EntryId] = entryId,
            [Pid.TemplateId] = entryId,
            [Pid.RecordKey] = entryId,
            [Pid.SearchKey] = Encoding.ASCII.GetBytes($"EX:{dn}".ToUpperInvariant() + "\0"),
            [Pid.InstanceKey] = BitConverter.GetBytes(id),
            [Pid.AddressBookObjectDn] = dn,
            [Pid.SendRichInfo] = false
        });
    }

    private static uint[]? Tags(MapiReader r)
    {
        if (r.U8() == 0) return null;
        var count = r.U32();
        if (count > 1000) throw new InvalidDataException("Too many columns.");
        var tags = new uint[count];
        for (var i = 0; i < count; i++) tags[i] = r.U32();
        return tags;
    }

    private static void WriteTags(MapiWriter w, uint[] tags)
    {
        w.U32((uint)tags.Length);
        foreach (var tag in tags) w.U32(tag);
    }

    // In the address book, strings, binary values and lists are preceded by a byte saying they are there.
    private static void Value(MapiWriter w, int type, object value)
    {
        if (type is PropType.Unicode or PropType.String8 or PropType.Binary || (type & PropType.Multiple) != 0) w.U8(0xFF);
        PropValue.Write(w, type, value, wide: true);
    }

    private static object? Lookup(Entry entry, uint tag) =>
        entry.Properties.Get((int)(tag >> 16)) is { } v && PropValue.Fits(v, (int)(tag & 0xFFFF)) ? v : null;

    private static void Row(MapiWriter w, Entry entry, uint[] tags)
    {
        var flagged = tags.Any(t => Lookup(entry, t) is null);
        w.U8(flagged ? 1 : 0);
        foreach (var tag in tags)
        {
            var type = (int)(tag & 0xFFFF);
            var value = Lookup(entry, tag);
            var actual = type != PropType.Unspecified ? type : value is null ? PropType.Error : PropValue.TypeOf(value);
            if (type == PropType.Unspecified) w.U16(actual);
            if (flagged) w.U8(value is null ? 0x0A : 0);
            if (value is null) w.U32(MapiError.NotFound);
            else Value(w, actual, value);
        }
    }

    private static void Rows(MapiWriter w, IReadOnlyCollection<Entry> entries, uint[] columns)
    {
        WriteTags(w, columns);
        w.U32((uint)entries.Count);
        foreach (var entry in entries) Row(w, entry, columns);
    }

    // Moves the table position the way the STAT block describes (MS-OXNSPI 3.1.4.5).
    private static int Seek(ref Stat stat, List<Entry> entries)
    {
        var count = entries.Count;
        long position = stat.CurrentRec switch
        {
            Beginning => 0,
            End => count,
            Current => stat.Total == 0 ? 0 : (long)stat.Position * count / stat.Total,
            _ => Math.Max(0, entries.FindIndex(IdIs(stat.CurrentRec)))
        };
        position = Math.Clamp(position + stat.Delta, 0, count);
        Place(ref stat, entries, (int)position);
        return (int)position;
    }

    private static Predicate<Entry> IdIs(uint id) => e => e.Id == id;

    private static void Place(ref Stat stat, List<Entry> entries, int position)
    {
        stat.CurrentRec = position < entries.Count ? entries[position].Id : End;
        stat.Delta = 0;
        stat.Position = (uint)position;
        stat.Total = (uint)entries.Count;
    }

    private static List<Entry> Matches(List<Entry> entries, string name)
    {
        if (name.StartsWith('='))
        {
            var exact = name[1..];
            return entries.Where(e => e.Email.Equals(exact, StringComparison.OrdinalIgnoreCase) ||
                                      e.Name.Equals(exact, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        // Outlook asks about itself by distinguished name or address while setting up.
        var email = MapiMailbox.EmailOfDn(name) ?? (name.StartsWith("SMTP:", StringComparison.OrdinalIgnoreCase) ? name[5..] : name);
        var full = entries.Where(e => e.Email.Equals(email, StringComparison.OrdinalIgnoreCase)).ToList();
        return full.Count > 0 ? full : entries.Where(e =>
            e.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
            e.Email.StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
            e.Name.Contains(" " + name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// Answers one request with the body that follows the status code, or null for a request this server does
    /// not offer.
    /// </summary>
    public static byte[]? Execute(string type, MapiReader r, MailStore store, User user, string url)
    {
        var w = new MapiWriter().U32(0); // status
        switch (type.ToLowerInvariant())
        {
            case "bind":
                w.U32(0).Guid(ServerGuid);
                break;

            case "unbind":
                w.U32(0);
                break;

            case "getspecialtable":
            {
                var flags = r.U32();
                var codePage = r.U8() == 0 ? 1252 : Stat.Read(r).CodePage;
                w.U32(0).U32(codePage).U8(1).U32(1).U8(1);
                if ((flags & 0x2) != 0) // the templates for making new addresses: none
                {
                    w.U32(0);
                    break;
                }
                var values = new (uint Tag, object Value)[]
                {
                    (0x0FFF0102, MapiMailbox.AddressBookEntryId("/", 0x100)), (0x36000003, 0x9), (0x30050003, 0),
                    (0xFFFD0003, 0), (0x3001001F, "Global Address List"), (0xFFFB000B, false)
                };
                w.U32(1).U32((uint)values.Length);
                foreach (var (tag, value) in values)
                {
                    w.U16((int)(tag & 0xFFFF)).U16((int)(tag >> 16));
                    Value(w, (int)(tag & 0xFFFF), value);
                }
                break;
            }

            case "updatestat":
            {
                r.U32();
                if (r.U8() == 0) return null;
                var stat = Stat.Read(r);
                var wantsDelta = r.U8() != 0;
                var entries = Entries(store);
                var before = (int)Math.Min(stat.Position, (uint)entries.Count);
                var after = Seek(ref stat, entries);
                w.U32(0).U8(1);
                stat.Write(w);
                w.Bool(wantsDelta);
                if (wantsDelta) w.U32(unchecked((uint)(after - before)));
                break;
            }

            case "queryrows":
            {
                r.U32();
                if (r.U8() == 0) return null;
                var stat = Stat.Read(r);
                var explicitCount = r.U32();
                if (explicitCount > 1000) return null;
                var ids = Enumerable.Range(0, (int)explicitCount).Select(_ => r.U32()).ToList();
                var wanted = (int)Math.Min(r.U32(), 200);
                var columns = Tags(r) ?? DefaultColumns;
                var entries = Entries(store);
                List<Entry> rows;
                if (ids.Count > 0)
                    rows = ids.Select(id => entries.Find(IdIs(id))).Where(e => e is not null).Select(e => e!).ToList();
                else
                {
                    var position = Seek(ref stat, entries);
                    rows = entries.Skip(position).Take(wanted).ToList();
                    Place(ref stat, entries, position + rows.Count);
                }
                w.U32(0).U8(1);
                stat.Write(w);
                w.U8(1);
                Rows(w, rows, columns);
                break;
            }

            case "resolvenames":
            {
                r.U32();
                var codePage = r.U8() == 0 ? 1252 : Stat.Read(r).CodePage;
                var columns = Tags(r) ?? DefaultColumns;
                var names = new List<string>();
                if (r.U8() != 0)
                {
                    var count = r.U32();
                    if (count > 200) return null;
                    for (var i = 0; i < count; i++) names.Add(r.Unicode());
                }
                var entries = Entries(store);
                var found = new List<Entry>();
                var results = names.Select(name =>
                {
                    var matches = Matches(entries, name);
                    if (matches.Count == 1) found.Add(matches[0]);
                    return matches.Count switch { 0 => Unresolved, 1 => Resolved, _ => Ambiguous };
                }).ToList();
                w.U32(0).U32(codePage).U8(1).U32((uint)results.Count);
                foreach (var result in results) w.U32(result);
                w.U8(1);
                Rows(w, found, columns);
                break;
            }

            case "dntomid":
            {
                r.U32();
                var names = new List<string>();
                if (r.U8() != 0)
                {
                    var count = r.U32();
                    if (count > 1000) return null;
                    for (var i = 0; i < count; i++) names.Add(r.Ascii());
                }
                var entries = Entries(store);
                w.U32(0).U8(1).U32((uint)names.Count);
                foreach (var name in names)
                {
                    var email = MapiMailbox.EmailOfDn(name);
                    w.U32(entries.Find(e => e.Email.Equals(email, StringComparison.OrdinalIgnoreCase))?.Id ?? 0);
                }
                break;
            }

            case "getmatches":
            {
                r.U32();
                if (r.U8() == 0) return null;
                var stat = Stat.Read(r);
                if (r.U8() != 0)
                {
                    var count = r.U32();
                    if (count > 1000) return null;
                    r.Bytes((int)count * 4);
                }
                r.U32(); // interface options
                if (r.U8() != 0) // a search filter, which is not understood
                {
                    w.U32(MapiError.NotSupported).U8(0).U8(0).U8(0);
                    break;
                }
                if (r.U8() != 0) r.Bytes(20); // property name
                r.U32();
                var columns = Tags(r) ?? DefaultColumns;
                var entries = Entries(store);
                var match = entries.Where(e => e.Id == stat.CurrentRec).ToList();
                w.U32(0).U8(1);
                stat.Write(w);
                w.U8(1).U32((uint)match.Count);
                foreach (var e in match) w.U32(e.Id);
                w.U8(1);
                Rows(w, match, columns);
                break;
            }

            case "getprops":
            {
                r.U32();
                if (r.U8() == 0) return null;
                var stat = Stat.Read(r);
                var columns = Tags(r);
                var entries = Entries(store);
                var entry = entries.Find(IdIs(stat.CurrentRec)) ??
                            entries.Find(e => e.Email.Equals(user.Email, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    w.U32(MapiError.NotFound).U32(stat.CodePage).U8(0);
                    break;
                }
                columns ??= entry.Properties.Ids
                    .Select(id => (uint)(id << 16 | PropValue.TypeOf(entry.Properties.Get(id)!))).ToArray();
                w.U32(columns.Any(t => Lookup(entry, t) is null) ? ErrorsReturned : 0).U32(stat.CodePage).U8(1)
                    .U32((uint)columns.Length);
                foreach (var tag in columns)
                {
                    var value = Lookup(entry, tag);
                    var declared = (int)(tag & 0xFFFF);
                    var actual = value is null ? PropType.Error
                        : declared != PropType.Unspecified ? declared : PropValue.TypeOf(value);
                    w.U16(actual).U16((int)(tag >> 16));
                    if (value is null) w.U32(MapiError.NotFound);
                    else Value(w, actual, value);
                }
                break;
            }

            case "getmailboxurl" or "getaddressbookurl":
                w.U32(0).Unicode(url);
                break;

            default:
                return null;
        }
        return w.U32(0).ToArray(); // no auxiliary data
    }
}
