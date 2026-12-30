using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// Outlook's rules (MS-OXORULE) and folder permissions (MS-OXCPERM) dialogs. The server has its own, simpler
/// model of both, so what cannot be said in it is refused rather than half kept.
/// </summary>
public sealed partial class RopProcessor
{
    private const int FlagStatus = 0x1090, MemberId = 0x6671, MemberName = 0x6672, MemberRights = 0x6673;

    private bool Access(int rop, int index, MapiReader r, MapiWriter w, uint[] handles)
    {
        switch (rop)
        {
            case 0x3E or 0x3F: // GetPermissionsTable, GetRulesTable
            {
                int output = r.U8();
                r.U8();
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null || mailbox.IsShared)
                {
                    Head(w, rop, output, folder is null ? MapiError.NullObject : MapiError.NoAccess);
                    return true;
                }
                var box = mailbox;
                SetHandle(handles, output, new MapiTable(() => rop == 0x3F ? RuleRows(box, folder) : PermissionRows(box, folder))
                    { Notifies = false });
                Head(w, rop, output);
                return true;
            }

            case 0x41: // ModifyRules
            {
                var flags = r.U8();
                int count = r.U16();
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                var changes = new List<(int Flags, Dictionary<int, object> Values)>();
                try
                {
                    for (var i = 0; i < count; i++) changes.Add((r.U8(), RuleValues(r)));
                }
                catch (NotSupportedException)
                {
                    // The rest of the request cannot be told apart from this.
                    Head(w, rop, index, MapiError.NotSupported);
                    return false;
                }
                Head(w, rop, index, folder is null ? MapiError.NullObject : mailbox.IsShared || folder.Type != FolderType.Inbox
                    ? MapiError.NoAccess : SaveRules((flags & 1) != 0, changes));
                return true;
            }

            case 0x40: // ModifyPermissions
            {
                var flags = r.U8();
                int count = r.U16();
                var changes = new List<(int Flags, Dictionary<int, object> Values)>();
                for (var i = 0; i < count; i++) changes.Add((r.U8(), Values(r)));
                var folder = Object<FolderHandle>(handles, index)?.Folder;
                Head(w, rop, index, folder is null ? MapiError.NullObject : mailbox.IsShared
                    ? MapiError.NoAccess : SavePermissions(folder, (flags & 1) != 0, changes));
                return true;
            }

            default:
                return false;
        }
    }

    // ---- rules ----

    private static List<MailRule> NumberedRules(MailStore store, long userId)
    {
        var rules = MailRules.Load(store, userId);
        var next = rules.Count == 0 ? 0 : rules.Max(x => x.Id);
        var seen = new HashSet<long>();
        for (var i = 0; i < rules.Count; i++)
            if (rules[i].Id <= 0 || !seen.Add(rules[i].Id)) rules[i] = rules[i] with { Id = ++next };
        return rules;
    }

    private static List<IPropertyObject> RuleRows(MapiMailbox box, MapiFolder folder)
    {
        if (folder.Type != FolderType.Inbox) return [];
        return NumberedRules(box.Store, box.User.Id).Select((rule, i) => (IPropertyObject)new PropertyBag
        {
            [0x6674] = rule.Id,
            [0x6676] = i + 1,
            [0x6677] = (rule.Disabled ? 0 : 0x01) | (rule.Stop ? 0x10 : 0),
            [0x6678] = 0,
            [0x6682] = rule.Name ?? "",
            [0x6681] = "RuleOrganizer",
            [0x6683] = 0,
            [0x6679] = new RuleCondition(Condition(rule)),
            [0x6680] = new RuleActions(Actions(box, rule))
        }).ToList();
    }

    private static byte[] Condition(MailRule rule)
    {
        var tests = rule.Tests.ToList();
        if (tests.Count == 1) return Condition(tests[0]);
        var all = new MapiWriter().U8(rule.AnyOf ? 0x01 : 0x00).U16(tests.Count);
        foreach (var test in tests) all.Bytes(Condition(test));
        return all.ToArray();
    }

    private static byte[] Condition(RuleTest rule)
    {
        var text = rule.Contains ?? "";
        static MapiWriter Contains(MapiWriter w, uint tag, string value) =>
            w.U8(0x03).U16(1).U16(1).U32(tag).U32(tag).Unicode(value);
        static MapiWriter To(MapiWriter w, string value) => Contains(w.U8(0x09).U32(0x0E12000D), 0x3003001F, value);
        var w = new MapiWriter();
        if (text.Length == 0) w.U8(0x08).U32(0x001A001F); // every message has a class
        else if (rule.Field == "subject") Contains(w, 0x0037001F, text);
        else if (rule.Field == "from") Contains(w, 0x0C1F001F, text);
        else if (rule.Field == "to") To(w, text);
        else if (rule.Field == "body") Contains(w, 0x1000001F, text);
        else To(Contains(Contains(w.U8(0x01).U16(3), 0x0037001F, text), 0x0C1F001F, text), text);
        return w.ToArray();
    }

    private static byte[] Actions(MapiMailbox box, MailRule rule)
    {
        var blocks = new List<byte[]>();
        void Add(int type, byte[] data) =>
            blocks.Add(new MapiWriter().U16(9 + data.Length).U8(type).U32(0).U32(0).Bytes(data).ToArray());
        if (rule.MoveTo is { } target && box.Stored(target) is { } folder)
            Add(0x01, new MapiWriter().U8(1).U16(1).U8(0).U16(21).U8(1).U64(folder.Id).U64(0).U32(0).ToArray());
        if (rule.CopyTo is { } copy && box.Stored(copy) is { } into)
            Add(0x02, new MapiWriter().U8(1).U16(1).U8(0).U16(21).U8(1).U64(into.Id).U64(0).U32(0).ToArray());
        if (rule.Delete) Add(0x0A, []);
        if (rule.MarkRead) Add(0x0B, []);
        if (rule.Flag) Add(0x09, new MapiWriter().U32(FlagStatus << 16 | 0x0003).U32(2).ToArray());
        if (!string.IsNullOrEmpty(rule.ForwardTo))
            Add(0x07, new MapiWriter().U16(1).U8(0).U16(3)
                .U32(0x3001001F).Unicode(rule.ForwardTo).U32(0x3003001F).Unicode(rule.ForwardTo).U32(0x0C150003).U32(1).ToArray());
        var w = new MapiWriter().U16(blocks.Count);
        foreach (var block in blocks) w.Bytes(block);
        return w.ToArray();
    }

    // A condition as Outlook wrote it, kept as a tree so that it can be recognised.
    private sealed record Clause(int Kind, int Property = 0, string Text = "", List<Clause>? Parts = null);
    // An action Outlook wrote: its type and what goes with it.
    private sealed record Step(int Type, ulong Folder = 0, List<string>? Addresses = null, int Property = 0, object? Value = null);

    private static Dictionary<int, object> RuleValues(MapiReader r)
    {
        int count = r.U16();
        var values = new Dictionary<int, object>();
        for (var i = 0; i < count; i++)
        {
            var tag = r.U32();
            var type = (int)(tag & 0xFFFF);
            values[(int)(tag >> 16)] = type switch
            {
                PropType.Restriction => ReadClause(r, 0),
                PropType.RuleAction => ReadSteps(r),
                _ => PropValue.Read(r, type)
            };
        }
        return values;
    }

    private static Clause ReadClause(MapiReader r, int depth)
    {
        if (depth > 8) throw new NotSupportedException();
        int kind = r.U8();
        switch (kind)
        {
            case 0x00 or 0x01:
            {
                int count = r.U16();
                if (count > 100) throw new NotSupportedException();
                return new(kind, Parts: Enumerable.Range(0, count).Select(_ => ReadClause(r, depth + 1)).ToList());
            }
            case 0x02:
                return new(kind, Parts: [ReadClause(r, depth + 1)]);
            case 0x03:
            {
                r.U32();
                var tag = r.U32();
                var valueTag = r.U32();
                var value = PropValue.Read(r, (int)(valueTag & 0xFFFF));
                var text = value switch
                {
                    string s => s,
                    byte[] b => Encoding.ASCII.GetString(b).TrimEnd('\0'),
                    _ => ""
                };
                // Addresses arrive as search keys ("SMTP:NAME@HOST") or directory names.
                if (value is byte[] && text.IndexOf(':') is > 0 and var colon) text = text[(colon + 1)..].ToLowerInvariant();
                return new(kind, (int)(tag >> 16), MapiMailbox.EmailOfDn(text) ?? text);
            }
            case 0x04:
            {
                r.U8();
                var tag = r.U32();
                PropValue.Read(r, (int)(r.U32() & 0xFFFF));
                return new(kind, (int)(tag >> 16));
            }
            case 0x06:
                r.U8();
                r.U32();
                r.U32();
                return new(kind);
            case 0x08:
                return new(kind, (int)(r.U32() >> 16));
            case 0x09:
            {
                var tag = r.U32();
                return new(kind, (int)(tag >> 16), Parts: [ReadClause(r, depth + 1)]);
            }
            case 0x0A: // a note around the real condition
            {
                int count = r.U8();
                for (var i = 0; i < count; i++) PropValue.Read(r, (int)(r.U32() & 0xFFFF));
                return r.U8() == 0 ? new(0x08, Pid.MessageClass) : ReadClause(r, depth + 1);
            }
            default:
                throw new NotSupportedException();
        }
    }

    private static List<Step> ReadSteps(MapiReader r)
    {
        int count = r.U16();
        if (count > 20) throw new NotSupportedException();
        var steps = new List<Step>();
        for (var i = 0; i < count; i++)
        {
            var block = new MapiReader(r.Bytes(r.U16()));
            int type = block.U8();
            var flavor = block.U32();
            block.U32();
            var step = new Step(type);
            if (type is 0x01 or 0x02) // move or copy
            {
                var here = block.U8() != 0;
                block.Bytes(block.U16());
                block.U16();
                if (here && block.U8() == 1) step = step with { Folder = block.U64() };
            }
            else if (type == 0x07 && flavor == 0) // forward
            {
                int people = block.U16();
                var addresses = new List<string>();
                for (var p = 0; p < Math.Min(people, 10); p++)
                {
                    block.U8();
                    var values = Values(block);
                    var address = values.GetValueOrDefault(Pid.SmtpAddress) as string ?? values.GetValueOrDefault(Pid.EmailAddress) as string ?? "";
                    addresses.Add(MapiMailbox.EmailOfDn(address) ?? address);
                }
                step = step with { Addresses = addresses };
            }
            else if (type == 0x09) // set a property
            {
                var tag = block.U32();
                step = step with { Property = (int)(tag >> 16), Value = PropValue.Read(block, (int)(tag & 0xFFFF)) };
            }
            steps.Add(step);
        }
        return steps;
    }

    // Which of the server's rule conditions a restriction amounts to, or null if none. With Any, one is enough.
    private static (bool Any, List<RuleTest> Tests)? Meaning(Clause c)
    {
        static (bool, List<RuleTest>) One(string field, string text) => (false, [new RuleTest(field, text)]);
        static string? FieldOf(int property) => property switch
        {
            0x0037 or 0x0E1D or 0x0070 => "subject",
            0x0C1A or 0x0C1F or 0x0042 or 0x0065 or 0x5D01 or 0x5D02 or 0x0C1D or 0x003B => "from",
            0x3001 or 0x3003 or 0x39FE or 0x300B or 0x0E04 or 0x0E03 => "to",
            0x1000 => "body",
            _ => null
        };
        switch (c.Kind)
        {
            case 0x03:
                return FieldOf(c.Property) is { } field && c.Text.Length > 0 ? One(field, c.Text) : null;
            case 0x08:
                return c.Property == Pid.MessageClass ? One("any", "") : null;
            case 0x09:
                return c.Property == 0x0E12 && Meaning(c.Parts![0]) is { Tests: [{ Field: "to" }] } within ? within : null;
            case 0x00: // "all of these": the checks that are always true may be left aside
            {
                var real = c.Parts!.Where(p => !(p.Kind == 0x08 && p.Property == Pid.MessageClass)).ToList();
                if (real.Count == 0) return One("any", "");
                if (real.Count == 1) return Meaning(real[0]);
                var parts = real.Select(Meaning).ToList();
                // "All of these" cannot also hold a choice between several.
                if (parts.Any(p => p is null || p.Value.Any)) return null;
                return (false, parts.SelectMany(p => p!.Value.Tests).ToList());
            }
            case 0x01: // "any of these"
            {
                var parts = c.Parts!.Select(Meaning).ToList();
                if (parts.Count == 0 || parts.Any(p => p is null || !p.Value.Any && p.Value.Tests.Count > 1)) return null;
                var tests = parts.SelectMany(p => p!.Value.Tests).Distinct().ToList();
                if (tests.Count == 1) return (false, tests);
                // One word looked for in the subject, the sender and the recipients is the "anything" condition.
                if (tests.Count == 3 && tests.Select(t => t.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 &&
                    tests.Select(t => t.Field).Order().SequenceEqual(["from", "subject", "to"]))
                    return One("any", tests[0].Contains);
                return (true, tests);
            }
            default:
                return null;
        }
    }

    private MailRule? Rule(Dictionary<int, object> values, MailRule? old)
    {
        var rule = old ?? new MailRule("", "any", "");
        if (values.GetValueOrDefault(0x6682) is string name) rule = rule with { Name = name };
        if (values.GetValueOrDefault(0x6677) is int state)
            rule = rule with { Disabled = (state & 0x01) == 0, Stop = (state & 0x10) != 0 };
        if ((values.GetValueOrDefault(0x6677) is int oof && (oof & 0x04) != 0)) return null; // only while out of office
        if (values.GetValueOrDefault(0x6679) is Clause condition)
        {
            if (Meaning(condition) is not { } meaning) return null;
            var first = meaning.Tests[0];
            rule = rule with
            {
                Field = first.Field, Contains = first.Contains, AnyOf = meaning.Any,
                More = meaning.Tests.Count > 1 ? meaning.Tests.Skip(1).ToList() : null
            };
        }
        else if (old is null) return null;
        if (values.GetValueOrDefault(0x6680) is not List<Step> steps) return old is null ? null : rule;
        rule = rule with { MoveTo = null, MarkRead = false, Flag = false, Delete = false, ForwardTo = null, CopyTo = null };
        foreach (var step in steps)
        {
            switch (step.Type)
            {
                case 0x01 when mailbox.Folder(step.Folder) is { DbId: not 0 } folder:
                    rule = folder.Type == FolderType.Deleted ? rule with { Delete = true } : rule with { MoveTo = folder.DbId };
                    break;
                case 0x02 when mailbox.Folder(step.Folder) is { DbId: not 0 } into:
                    rule = rule with { CopyTo = into.DbId };
                    break;
                case 0x07 when step.Addresses is [var address]:
                    rule = rule with { ForwardTo = address };
                    break;
                case 0x09 when step.Property == FlagStatus && step.Value is 2:
                    rule = rule with { Flag = true };
                    break;
                case 0x0A:
                    rule = rule with { Delete = true };
                    break;
                case 0x0B:
                    rule = rule with { MarkRead = true };
                    break;
                default:
                    return null;
            }
        }
        return rule;
    }

    private uint SaveRules(bool replace, List<(int Flags, Dictionary<int, object> Values)> changes)
    {
        var user = mailbox.User.Id;
        var rules = NumberedRules(mailbox.Store, user).Select((x, i) => (Order: (i + 1) * 1.0, Rule: x)).ToList();
        var next = rules.Count == 0 ? 0 : rules.Max(x => x.Rule.Id);
        if (replace) rules.Clear();
        foreach (var (flags, values) in changes)
        {
            var id = values.GetValueOrDefault(0x6674) as long? ?? 0;
            var at = rules.FindIndex(x => x.Rule.Id == id);
            if ((flags & 0x04) != 0)
            {
                if (at >= 0) rules.RemoveAt(at);
                continue;
            }
            var adding = (flags & 0x01) != 0;
            if (!adding && at < 0) return MapiError.NotFound;
            if (Rule(values, adding ? null : rules[at].Rule) is not { } rule)
            {
                log.LogInformation("MAPI rule from {Email} refused: the server cannot do what it asks", mailbox.User.Email);
                return MapiError.NotSupported;
            }
            var order = values.GetValueOrDefault(0x6676) is int sequence ? sequence : adding ? rules.Count + 1.5 : rules[at].Order;
            if (adding) rules.Add((order, rule with { Id = ++next }));
            else rules[at] = (order, rule);
        }
        try { MailRules.Save(mailbox.Store, user, rules.OrderBy(x => x.Order).Select(x => x.Rule).ToList()); }
        catch (ArgumentException e)
        {
            log.LogInformation("MAPI rules from {Email} refused: {Reason}", mailbox.User.Email, e.Message);
            return MapiError.InvalidParameter;
        }
        return MapiError.Success;
    }

    // ---- permissions ----

    // Sharing is per mailbox and kind of data, so it is changed where that is what a person would mean: on the
    // calendar, on the contacts, and for all mail at the top of the mailbox.
    private static FolderKind? SharedKind(MapiFolder folder) =>
        folder.Id == MapiMailbox.MakeId(MapiMailbox.IpmSubtree) ? FolderKind.Mail
        : folder.DbId == 0 ? null
        : FolderType.KindOf(folder.Type) is var kind && kind is FolderKind.Mail or FolderKind.Calendar or FolderKind.Contacts ? kind : null;

    private static bool CanChangePermissions(MapiFolder folder) =>
        folder.Id == MapiMailbox.MakeId(MapiMailbox.IpmSubtree) || folder.Type is FolderType.Calendar or FolderType.Contacts;

    // Read any, and visible; an editor can also create, change and delete.
    private static int Rights(Access level) => level switch { Storage.Access.Write => 0x47B, Storage.Access.Read => 0x401, _ => 0 };

    private static Access Level(int rights) =>
        (rights & 0x62) == 0x62 ? Storage.Access.Write : (rights & 0x01) != 0 ? Storage.Access.Read : Storage.Access.None;

    private static List<IPropertyObject> PermissionRows(MapiMailbox box, MapiFolder folder)
    {
        if (SharedKind(folder) is not { } kind) return [];
        static PropertyBag Row(long id, string name, int rights, byte[] entry) => new()
        {
            [MemberId] = id, [MemberName] = name, [MemberRights] = rights, [Pid.EntryId] = entry
        };
        List<IPropertyObject> rows = [Row(0, "", 0, []), Row(-1, "Anonymous", 0, [])];
        foreach (var share in box.Store.Shares(box.User.Id))
        {
            if (share.For(kind) == Storage.Access.None) continue;
            var (name, address) = share.UserId is { } u && box.Store.GetUser(u) is { } person ? (person.DisplayName, person.Email)
                : share.GroupId is { } g && box.Store.GetGroup(g) is { } group ? (group.Name, group.Address ?? group.Name) : ("", "");
            if (name.Length > 0)
                rows.Add(Row(share.Id, name, Rights(share.For(kind)), MapiMailbox.AddressBookEntryId(MapiMailbox.DnOf(address))));
        }
        return rows;
    }

    private uint SavePermissions(MapiFolder folder, bool replace, List<(int Flags, Dictionary<int, object> Values)> changes)
    {
        if (SharedKind(folder) is not { } kind || !CanChangePermissions(folder)) return MapiError.NoAccess;
        var store = mailbox.Store;
        var owner = mailbox.User.Id;
        var shares = store.Shares(owner);
        var wanted = new Dictionary<(long? User, long? Group), Access>();
        if (replace)
            foreach (var share in shares.Where(s => s.For(kind) != Storage.Access.None))
                wanted[(share.UserId, share.GroupId)] = Storage.Access.None;
        foreach (var (flags, values) in changes)
        {
            var rights = values.GetValueOrDefault(MemberRights) as int? ?? 0;
            (long?, long?) who;
            if ((flags & 0x01) != 0) // add
            {
                if (values.GetValueOrDefault(Pid.EntryId) is not byte[] { Length: > 29 } entry ||
                    MapiMailbox.EmailOfDn(Encoding.ASCII.GetString(entry, 28, entry.Length - 28).TrimEnd('\0')) is not { } address)
                    return MapiError.InvalidParameter;
                if (store.FindRecipient(address) is { } person) who = (person.Id, null);
                else if (store.FindGroup(address) is { } group) who = (null, group.Id);
                else return MapiError.UnknownUser;
            }
            else
            {
                var id = values.GetValueOrDefault(MemberId) as long? ?? 0;
                // Everyone, or anyone at all, cannot be given access.
                if (id is 0 or -1)
                {
                    if (Level(rights) != Storage.Access.None) return MapiError.NotSupported;
                    continue;
                }
                if (shares.FirstOrDefault(s => s.Id == id) is not { } share) return MapiError.NotFound;
                who = (share.UserId, share.GroupId);
            }
            wanted[who] = (flags & 0x04) != 0 ? Storage.Access.None : Level(rights);
        }
        try
        {
            foreach (var ((userId, groupId), level) in wanted)
            {
                var now = store.Shares(owner).FirstOrDefault(s => s.UserId == userId && s.GroupId == groupId);
                store.SaveShare(owner, userId, groupId,
                    kind == FolderKind.Mail ? level : now?.Mail ?? Storage.Access.None,
                    kind == FolderKind.Calendar ? level : now?.Calendar ?? Storage.Access.None,
                    kind == FolderKind.Contacts ? level : now?.Contacts ?? Storage.Access.None, now?.SendAs ?? false,
                    now?.OnBehalf ?? false, now?.Invitations ?? false,
                    now?.Tasks ?? Storage.Access.None, now?.Notes ?? Storage.Access.None);
                log.LogInformation("MAPI: {Email} set {Kind} access for user {User} group {Group} to {Level}",
                    mailbox.User.Email, kind, userId, groupId, level);
            }
        }
        catch (ArgumentException) { return MapiError.InvalidParameter; }
        return MapiError.Success;
    }
}
