using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mapi;

/// <summary>One person a message is addressed to. Type is 1 for To, 2 for Cc and 3 for Bcc.</summary>
public sealed record MapiRecipient(int Type, string Name, string Email);

/// <summary>An attachment, numbered from 0 within its message.</summary>
public sealed class MapiAttachment(int number) : IPropertyObject
{
    /// <summary>PidTagAttachMethod of an attachment that is itself a message.</summary>
    public const int EmbeddedMethod = 5;

    public int Number => number;
    public PropertyBag Properties { get; } = new() { [Pid.AttachNumber] = number, [Pid.ObjectType] = 7 };
    /// <summary>The attached message, once it has been made or opened.</summary>
    public MapiMessage? Embedded { get; set; }
    /// <summary>The MIME of a message that arrived attached to another.</summary>
    public byte[]? Source { get; set; }
    public object? Get(int id)
    {
        if (id != Pid.AttachSize) return Properties.Get(id);
        return (Properties.Get(Pid.AttachData) as byte[])?.Length ?? Source?.Length ?? 0;
    }
    public IEnumerable<int> Ids => Properties.Ids.Append(Pid.AttachSize).Distinct();
}

/// <summary>
/// A message open in Outlook: either read from the store's MIME, or being written. What Outlook sets is kept
/// in <see cref="Changes"/> until it is saved.
/// </summary>
public sealed class MapiMessage : IPropertyObject
{
    private readonly MapiMailbox _mailbox;
    private PropertyBag _read = new();

    /// <summary>The stored message, or 0 until first saved.</summary>
    public long DbId { get; private set; }
    public MapiFolder Folder { get; private set; }
    public List<MapiRecipient> Recipients { get; } = [];
    public List<MapiAttachment> Attachments { get; } = [];
    public PropertyBag Changes { get; } = new();
    /// <summary>True for Outlook's own settings messages (views and the like).</summary>
    public bool Associated { get; init; }
    /// <summary>The message this one is attached to.</summary>
    public MapiMessage? Parent { get; private init; }
    private FolderKind _kind;
    private bool _contentChanged;
    /// <summary>The number Outlook chose for a message it uploads.</summary>
    public long? OutlookId { get; set; }
    /// <summary>The synchronisation this message is being uploaded through, to be told of it once saved.</summary>
    internal object? Imported { get; set; }

    private MapiMessage(MapiMailbox mailbox, MapiFolder folder) =>
        (_mailbox, Folder, _kind) = (mailbox, folder, FolderType.KindOf(folder.Type));

    public static MapiMessage New(MapiMailbox mailbox, MapiFolder folder, bool associated) =>
        new(mailbox, folder) { Associated = associated };

    public bool IsItem => !Associated && _kind != FolderKind.Mail;
    /// <summary>The kind of numbered object this is stored as.</summary>
    public int Kind => Associated ? MailStore.MapiSettingKind : IsItem ? MailStore.MapiItemKind : MailStore.MapiMessageKind;

    /// <summary>What an item is, told by its fields: in Deleted Items the folder does not say.</summary>
    public static FolderKind KindOfItem(List<Wbxml.WbxmlNode> fields, MapiFolder folder)
    {
        if (FolderType.KindOf(folder.Type) != FolderKind.Mail) return FolderType.KindOf(folder.Type);
        if (fields.Any(f => f.Name.StartsWith("Calendar:", StringComparison.Ordinal))) return FolderKind.Calendar;
        if (fields.Any(f => f.Name.StartsWith("Contacts:", StringComparison.Ordinal))) return FolderKind.Contacts;
        if (fields.Any(f => f.Name.StartsWith("Tasks:", StringComparison.Ordinal))) return FolderKind.Tasks;
        return FolderKind.Notes;
    }
    /// <summary>The identifier of a message that has been saved.</summary>
    public ulong Id => _mailbox.IdOf(Kind, DbId);

    public static MapiMessage? Open(MapiMailbox mailbox, int kind, long dbId)
    {
        var store = mailbox.Store;
        if (kind == MailStore.MapiSettingKind) return OpenSetting(mailbox, dbId);
        if (kind == MailStore.MapiItemKind)
        {
            if (store.GetItem(mailbox.User.Id, dbId) is not { } item ||
                mailbox.Stored(item.FolderId) is not { } home || !mailbox.ShowsItemsIn(home)) return null;
            var fields = Eas.PimData.Parse(item.Data);
            var opened = new MapiMessage(mailbox, home) { DbId = dbId };
            opened._kind = KindOfItem(fields, home);
            opened._read = ItemSummary(mailbox, home, item, opened.Recipients);
            MapiItem.Attach(mailbox, opened, opened._kind, fields);
            if (opened.Attachments.Any(a => a.Get(Pid.AttachmentHidden) is not true)) opened._read[Pid.HasAttachments] = true;
            return opened;
        }
        if (store.GetMessage(mailbox.User.Id, dbId) is not { } info ||
            mailbox.Stored(info.FolderId) is not { } folder) return null;
        var message = new MapiMessage(mailbox, folder) { DbId = dbId };
        message.Parse(info, store.GetRaw(mailbox.User.Id, dbId) ?? []);
        return message;
    }

    /// <summary>The properties of a calendar, contact, task or note item.</summary>
    public static PropertyBag ItemSummary(MapiMailbox mailbox, MapiFolder folder, PimItem item, List<MapiRecipient>? recipients = null)
    {
        var changed = mailbox.Store.ChangeNumbers(MailStore.MapiItemKind, item.Id).Change;
        var bag = Common(mailbox, folder, mailbox.IdOf(MailStore.MapiItemKind, item.Id), changed);
        var people = recipients ?? [];
        MapiItem.Fill(bag, mailbox, KindOfItem(Eas.PimData.Parse(item.Data), folder), item, people);
        var when = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(changed);
        bag[Pid.MessageFlags] = 0x1;
        bag[Pid.Read] = true;
        bag[Pid.DisplayTo] = string.Join("; ", people.Where(r => r.Type == 1).Select(r => r.Name));
        bag[Pid.DisplayCc] = string.Join("; ", people.Where(r => r.Type == 2).Select(r => r.Name));
        bag[Pid.MessageDeliveryTime] = when;
        bag[Pid.CreationTime] = when;
        bag[Pid.LastModificationTime] = when;
        bag[Pid.MessageSize] = item.Data.Length;
        bag[Pid.HasAttachments] = false;
        return bag;
    }

    // Associated (settings) messages are numbered and stored apart from mail.
    private static MapiMessage? OpenSetting(MapiMailbox mailbox, long dbId)
    {
        if (mailbox.IsShared || mailbox.Store.Setting(mailbox.User.Id, dbId) is not { } stored) return null;
        var id = MapiMailbox.MakeId((ulong)stored.Folder);
        var folder = mailbox.Folder(id) ?? new MapiFolder(id, 0, "", 0, 0);
        var message = new MapiMessage(mailbox, folder) { DbId = dbId, Associated = true };
        message._read = SettingSummary(mailbox, folder, dbId, stored.Data);
        return message;
    }

    /// <summary>The properties of one of Outlook's settings messages.</summary>
    public static PropertyBag SettingSummary(MapiMailbox mailbox, MapiFolder folder, long dbId, byte[] data)
    {
        var change = mailbox.Store.ChangeNumbers(MailStore.MapiSettingKind, dbId).Change;
        var bag = Common(mailbox, folder, mailbox.IdOf(MailStore.MapiSettingKind, dbId), change);
        foreach (var (id, value) in MapiStored.Read(data))
            if (!bag.Has(id)) bag[id] = value;
        bag[Pid.MessageFlags] = 0x41; // read, and an associated message
        bag[Pid.Read] = true;
        bag[Pid.MessageSize] = data.Length;
        bag[Pid.HasAttachments] = false;
        if (!bag.Has(Pid.LastModificationTime)) bag[Pid.LastModificationTime] = DateTime.UnixEpoch;
        if (!bag.Has(Pid.MessageClass)) bag[Pid.MessageClass] = "IPM.Configuration";
        return bag;
    }

    // Says where a copy is, so it is worked out rather than kept.
    private static readonly HashSet<int> Computed =
    [
        Pid.Mid, Pid.FolderId, Pid.ParentFolderId, Pid.InstId, Pid.InstanceNum, Pid.RowType, Pid.ObjectType, Pid.Access,
        Pid.AccessLevel, Pid.EntryId, Pid.ParentEntryId, Pid.InstanceKey, Pid.RecordKey, Pid.SourceKey, Pid.ParentSourceKey,
        Pid.ChangeKey, Pid.PredecessorChangeList, Pid.SearchKey, Pid.MessageSize
    ];

    private uint SaveSetting()
    {
        if (_mailbox.IsShared) return MapiError.NoAccess;
        var folder = (long)MapiMailbox.CounterOf(Folder.Id);
        // Folders that last only as long as the session have nowhere to keep anything.
        if (folder is >= 0x0600_0000_0000 and < 0x0700_0000_0000) return MapiError.Success;
        Changes[Pid.LastModificationTime] = DateTime.UtcNow;
        var data = MapiStored.Write(Ids.Where(id => !Computed.Contains(id) && Get(id) is not null).Select(id => (id, Get(id)!)));
        if (data.Length > 256 * 1024) return MapiError.TooBig;
        var isNew = DbId == 0;
        var saved = _mailbox.Store.SaveSetting(_mailbox.User.Id, folder, DbId, data);
        if (saved == 0) return isNew ? MapiError.TooBig : MapiError.NotFound;
        DbId = saved;
        Keep(isNew);
        return MapiError.Success;
    }

    /// <summary>The message held by an attachment, made if <paramref name="create"/> and there is none.</summary>
    public MapiMessage? Embed(MapiAttachment attachment, bool create)
    {
        if (attachment.Embedded is { } held) return held;
        if (attachment.Source is { } raw)
        {
            var read = new MapiMessage(_mailbox, Folder) { Parent = this };
            read._kind = FolderKind.Mail;
            read.Parse(new MessageInfo(0, Folder.DbId, "", "", "", DateTime.UtcNow.Ticks, true, false, raw.Length), raw, embedded: true);
            return attachment.Embedded = read;
        }
        if (!create) return null;
        attachment.Properties[Pid.AttachMethod] = MapiAttachment.EmbeddedMethod;
        var made = new MapiMessage(_mailbox, Folder) { Parent = this };
        made._kind = FolderKind.Mail;
        ContentChanged();
        return attachment.Embedded = made;
    }

    /// <summary>An attached message whose properties are already known, such as a changed occurrence.</summary>
    public MapiMessage Embed(PropertyBag properties)
    {
        var made = new MapiMessage(_mailbox, Folder) { Parent = this, _read = properties };
        made._kind = FolderKind.Mail;
        return made;
    }

    // What every message and item has: where it is and how it is told apart from others.
    private static PropertyBag Common(MapiMailbox mailbox, MapiFolder folder, ulong id, long change) => new()
    {
        [Pid.Mid] = (long)id,
        [Pid.FolderId] = (long)folder.Id,
        [Pid.ParentFolderId] = (long)folder.Id,
        [Pid.InstId] = (long)id,
        [Pid.InstanceNum] = 0,
        [Pid.RowType] = 1,
        [Pid.MessageStatus] = 0,
        [Pid.Priority] = 0,
        [Pid.ObjectType] = 5,
        [Pid.Access] = mailbox.CanWrite(folder) ? 0x3 : 0x2,
        [Pid.AccessLevel] = mailbox.CanWrite(folder) ? 1 : 0,
        [Pid.EntryId] = mailbox.MessageEntryId(folder.Id, id),
        [Pid.ParentEntryId] = mailbox.FolderEntryId(folder.Id),
        [Pid.InstanceKey] = (byte[])[.. MapiMailbox.Counter(id), 0, 0],
        [Pid.RecordKey] = mailbox.SourceKey(id),
        [Pid.SourceKey] = mailbox.SourceKey(id),
        [Pid.ParentSourceKey] = mailbox.SourceKey(folder.Id),
        [Pid.ChangeKey] = mailbox.SourceKey(MapiMailbox.MakeId((ulong)change)),
        [Pid.SearchKey] = mailbox.SourceKey(id)
    };

    /// <summary>The properties a list of messages needs, taken from what is stored without reading the content.</summary>
    public static PropertyBag Summary(MapiMailbox mailbox, MapiFolder folder, MessageInfo info)
    {
        var id = mailbox.IdOf(MailStore.MapiMessageKind, info.Id);
        var (name, email) = Person(info.From);
        var flags = (info.Read ? 0x1 : 0) | (IsUnsent(folder) ? 0x8 : 0);
        var (prefix, subject) = SplitSubject(info.Subject);
        var bag = Common(mailbox, folder, id, mailbox.Store.ChangeNumbers(MailStore.MapiMessageKind, info.Id).Change);
        foreach (var (property, value) in new (int, object)[]
        {
            (Pid.MessageClass, "IPM.Note"),
            (Pid.Subject, info.Subject),
            (Pid.SubjectPrefix, prefix),
            (Pid.NormalizedSubject, subject),
            (Pid.ConversationTopic, subject),
            (Pid.SenderName, name),
            (Pid.SentRepresentingName, name),
            (Pid.SenderEmail, email),
            (Pid.SentRepresentingEmail, email),
            (Pid.SenderSmtp, email),
            (Pid.SentRepresentingSmtp, email),
            (Pid.SenderAddressType, "SMTP"),
            (Pid.SentRepresentingAddressType, "SMTP"),
            (Pid.DisplayTo, info.To),
            (Pid.DisplayCc, ""),
            (Pid.DisplayBcc, ""),
            (Pid.MessageDeliveryTime, info.Received),
            (Pid.ClientSubmitTime, info.Received),
            (Pid.CreationTime, info.Received),
            (Pid.LastModificationTime, info.Received),
            (Pid.MessageFlags, flags),
            (Pid.Read, info.Read),
            (Pid.MessageSize, info.Size),
            (Pid.Importance, 1),
            (Pid.Sensitivity, 0),
            (Pid.HasAttachments, false),
        }) bag[property] = value;
        if (info.Flagged) bag[Pid.FlagStatus] = 2;
        return bag;
    }

    private static bool IsUnsent(MapiFolder folder) => folder.Type is FolderType.Drafts or FolderType.Outbox;

    private static (string Name, string Email) Person(string header) =>
        InternetAddressList.TryParse(header, out var list) && list.Mailboxes.FirstOrDefault() is { } m
            ? (string.IsNullOrEmpty(m.Name) ? m.Address : m.Name, m.Address)
            : (header, header);

    private static (string Prefix, string Subject) SplitSubject(string subject)
    {
        var colon = subject.IndexOf(": ", StringComparison.Ordinal);
        return colon is > 0 and <= 3 && subject[..colon].All(char.IsLetter)
            ? (subject[..(colon + 2)], subject[(colon + 2)..]) : ("", subject);
    }

    private void Parse(MessageInfo info, byte[] raw, bool embedded = false)
    {
        _read = Summary(_mailbox, Folder, info);
        MimeMessage mime;
        try { mime = MimeMessage.Load(new MemoryStream(raw)); }
        catch (FormatException)
        {
            _read[Pid.Body] = Encoding.UTF8.GetString(raw);
            return;
        }
        using (mime)
        {
            // An attached message is described by its own headers: there is no stored record of it.
            if (embedded)
            {
                var (name, email) = Person(mime.From.ToString());
                var (prefix, subject) = SplitSubject(mime.Subject ?? "");
                _read[Pid.Subject] = mime.Subject ?? "";
                _read[Pid.SubjectPrefix] = prefix;
                _read[Pid.NormalizedSubject] = subject;
                _read[Pid.ConversationTopic] = subject;
                _read[Pid.SenderName] = name;
                _read[Pid.SentRepresentingName] = name;
                _read[Pid.SenderEmail] = email;
                _read[Pid.SentRepresentingEmail] = email;
                _read[Pid.SenderSmtp] = email;
                _read[Pid.SentRepresentingSmtp] = email;
                _read[Pid.MessageDeliveryTime] = mime.Date == default ? DateTime.UnixEpoch : mime.Date.UtcDateTime;
            }
            foreach (var (type, list) in new[] { (1, mime.To), (2, mime.Cc), (3, mime.Bcc) })
                foreach (var m in list.Mailboxes)
                    Recipients.Add(new(type, string.IsNullOrEmpty(m.Name) ? m.Address : m.Name, m.Address));
            string Names(int type) => string.Join("; ", Recipients.Where(r => r.Type == type).Select(r => r.Name));
            _read[Pid.DisplayTo] = Names(1);
            _read[Pid.DisplayCc] = Names(2);
            _read[Pid.DisplayBcc] = Names(3);
            var html = mime.HtmlBody;
            _read[Pid.Body] = mime.TextBody ?? (html is null ? "" : System.Net.WebUtility.HtmlDecode(
                System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", " ",
                    System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))));
            if (html is not null) _read[Pid.Html] = Encoding.UTF8.GetBytes(html);
            _read[Pid.NativeBody] = html is null ? 1 : 3;
            _read[Pid.InternetCodepage] = 65001;
            _read[Pid.MessageCodepage] = 65001;
            _read[Pid.RtfInSync] = false;
            if (mime.MessageId is { } messageId) _read[Pid.InternetMessageId] = $"<{messageId}>";
            _read[Pid.TransportHeaders] = string.Join("\r\n", mime.Headers.Select(h => $"{h.Field}: {h.Value}"));
            if (mime.Date != default) _read[Pid.ClientSubmitTime] = mime.Date.UtcDateTime;

            var meeting = Calendaring.MeetingCalendar.Read(mime);
            if (meeting is not null && !embedded) MapiMeeting.Apply(_read, _mailbox, mime, meeting);

            foreach (var part in mime.BodyParts)
            {
                // Everything that is not one of the two bodies.
                var file = part as MimePart;
                if (part is TextPart text && !text.IsAttachment && text.FileName is null) continue;
                // The calendar file of an invitation is what made it one.
                if (meeting is not null && (part.ContentType.IsMimeType("text", "calendar") || part.ContentType.IsMimeType("application", "ics")))
                    continue;
                var content = new MemoryStream();
                if (part is MessagePart attached)
                {
                    attached.Message?.WriteCrlf(content);
                    var title = attached.Message?.Subject is { Length: > 0 } s ? s : "Attached message";
                    var held = new MapiAttachment(Attachments.Count) { Source = content.ToArray() };
                    held.Properties[Pid.AttachMethod] = MapiAttachment.EmbeddedMethod;
                    held.Properties[Pid.DisplayName] = title;
                    held.Properties[Pid.RenderingPosition] = -1;
                    held.Properties[Pid.AttachFlags] = 0;
                    Attachments.Add(held);
                    continue;
                }
                file?.Content?.DecodeTo(content);
                var name = file?.FileName ?? part.ContentDisposition?.FileName ?? "attachment";
                var attachment = new MapiAttachment(Attachments.Count);
                var p = attachment.Properties;
                p[Pid.AttachMethod] = 1;
                p[Pid.AttachLongFilename] = name;
                p[Pid.AttachFilename] = name;
                p[Pid.DisplayName] = name;
                p[Pid.AttachExtension] = Path.GetExtension(name);
                p[Pid.AttachMimeTag] = part.ContentType.MimeType;
                p[Pid.AttachData] = content.ToArray();
                p[Pid.RenderingPosition] = -1;
                p[Pid.AttachFlags] = 0;
                if (part.ContentId is { } cid)
                {
                    p[Pid.AttachContentId] = cid;
                    if (html?.Contains($"cid:{cid}", StringComparison.OrdinalIgnoreCase) == true) p[Pid.AttachFlags] = 4;
                }
                Attachments.Add(attachment);
            }
        }
        if (Attachments.Count > 0)
        {
            _read[Pid.HasAttachments] = true;
            _read[Pid.MessageFlags] = (int)_read.Get(Pid.MessageFlags)! | 0x10;
        }
    }

    public object? Get(int id) => Changes.Get(id) ?? _read.Get(id);
    public IEnumerable<int> Ids => _read.Ids.Union(Changes.Ids);

    public void Set(int id, object? value)
    {
        Changes[id] = value;
        if (value is null) _read[id] = null; // or what was read would show through again
        if (id is not (Pid.FlagStatus or Pid.Read or Pid.MessageFlags)) _contentChanged = true;
    }

    public void ContentChanged() => _contentChanged = true;

    public string Subject => Get(Pid.Subject) as string ??
        (Get(Pid.SubjectPrefix) as string ?? "") + (Get(Pid.NormalizedSubject) as string ?? Get(Pid.ConversationTopic) as string ?? "");

    /// <summary>The message as MIME, always from the signed-in person.</summary>
    /// <param name="outgoing">
    /// False when keeping mail Outlook received elsewhere and is uploading: it keeps its own sender.
    /// </param>
    public byte[] ToMime(bool outgoing = true, User? from = null, int depth = 0)
    {
        using var mime = new MimeMessage();
        var sender = Get(Pid.SentRepresentingSmtp) as string ?? Get(Pid.SenderSmtp) as string ??
                     Get(Pid.SentRepresentingEmail) as string ?? Get(Pid.SenderEmail) as string;
        if (!outgoing && sender is not null && MailboxAddress.TryParse(sender, out var other) && other.Address.Contains('@'))
            mime.From.Add(new MailboxAddress(Get(Pid.SentRepresentingName) as string ?? Get(Pid.SenderName) as string, other.Address));
        else mime.From.Add(new MailboxAddress((from ?? _mailbox.User).DisplayName, (from ?? _mailbox.User).Email));
        foreach (var r in Recipients)
        {
            var list = r.Type switch { 2 => mime.Cc, 3 => mime.Bcc, _ => mime.To };
            if (MailboxAddress.TryParse(r.Email, out var address)) list.Add(new MailboxAddress(r.Name, address.Address));
        }
        mime.Subject = Subject;
        mime.Date = DateTimeOffset.UtcNow;
        mime.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(_mailbox.User.Email));
        if (Get(Pid.Importance) is 2) mime.Importance = MessageImportance.High;
        if (Get(Pid.Importance) is 0) mime.Importance = MessageImportance.Low;

        var builder = new BodyBuilder();
        if (Get(Pid.Html) is byte[] html) builder.HtmlBody = Encoding.UTF8.GetString(html).TrimEnd('\0');
        else if (Get(Pid.Html) is string htmlText) builder.HtmlBody = htmlText;
        builder.TextBody = Get(Pid.Body) as string ?? (builder.HtmlBody is null ? "" : null);
        var messages = new List<MimeEntity>();
        foreach (var a in Attachments)
        {
            // Changed occurrences are part of the meeting, not files sent with it.
            if (a.Get(Pid.AttachmentHidden) is true && a.Get(Pid.AttachmentFlags) is int kind && (kind & 2) != 0) continue;
            if (a.Get(Pid.AttachMethod) is MapiAttachment.EmbeddedMethod)
            {
                byte[]? inner = a.Source;
                if (a.Embedded is { } held && (inner is null || held.Changes.Ids.Any()) && depth < 8)
                    inner = held.ToMime(outgoing: false, depth: depth + 1);
                if (inner is null) continue;
                messages.Add(new MessagePart { Message = MimeMessage.Load(new MemoryStream(inner)) });
                continue;
            }
            var name = a.Get(Pid.AttachLongFilename) as string ?? a.Get(Pid.AttachFilename) as string
                ?? a.Get(Pid.DisplayName) as string ?? "attachment";
            var data = a.Get(Pid.AttachData) as byte[] ?? [];
            var type = a.Get(Pid.AttachMimeTag) is string tag && ContentType.TryParse(tag, out var parsed)
                ? parsed : ContentType.Parse(MimeTypes.GetMimeType(name));
            var cid = a.Get(Pid.AttachContentId) as string;
            var entity = (cid is null ? builder.Attachments : builder.LinkedResources).Add(name, data, type);
            if (cid is not null) entity.ContentId = cid;
        }
        mime.Body = builder.ToMessageBody();
        if (messages.Count > 0)
        {
            var mixed = new Multipart("mixed") { mime.Body };
            foreach (var message in messages) mixed.Add(message);
            mime.Body = mixed;
        }
        if (MapiItem.Meeting(_mailbox, this, Recipients) is { } invite)
        {
            var calendar = new TextPart("calendar") { Text = Calendaring.ICalendar.Write(invite) };
            calendar.ContentType.Parameters.Add("method", invite.Method);
            var both = new MultipartAlternative { new TextPart("plain") { Text = Get(Pid.Body) as string ?? "" }, calendar };
            mime.Body = Attachments.Count == 0 ? both : new Multipart("mixed") { both, mime.Body };
        }
        var output = new MemoryStream();
        mime.WriteCrlf(output);
        return output.ToArray();
    }

    private void Keep(bool isNew)
    {
        if (isNew && OutlookId is { } chosen) _mailbox.Store.SetOutlookId(Kind, DbId, chosen);
    }

    /// <summary>
    /// Outlook writes a note to itself about each synchronisation problem, which lands in Deleted Items here.
    /// </summary>
    public bool IsSyncReport => !Associated && Parent is null && !IsItem &&
        ((Get(Pid.Subject) as string) ?? (Get(Pid.NormalizedSubject) as string) ?? "")
            .StartsWith("Synchronization Log", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What one of those notes says, on one line. Outlook may send it as plain text, HTML or compressed rich text.
    /// </summary>
    public string ReportText
    {
        get
        {
            static string Line(string? text) =>
                System.Text.RegularExpressions.Regex.Replace(text ?? "", @"[\s\p{C}]+", " ").Trim();
            var found = Line(Get(Pid.Body) as string);
            if (found.Length == 0 && Get(Pid.Html) is { } html)
                found = Line(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(
                    html as string ?? Encoding.UTF8.GetString(html as byte[] ?? []), "<(style|head)[^>]*>.*?</\\1>|<[^>]*>", " ",
                    System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(1))));
            if (found.Length == 0 && Get(Pid.RtfCompressed) is byte[] rtf) found = Line(RichText.ToPlain(RichText.Decompress(rtf)));
            // Still nothing: say what it did hold, so the next log shows where to look.
            if (found.Length == 0) return $"(no text; properties {string.Join(' ', Ids.Order().Select(i => $"{i:X4}"))})";
            return found.Length > 2000 ? found[..2000] : found;
        }
    }

    /// <summary>Keeps what Outlook changed. A received message keeps its content; only its marks change.</summary>
    public uint Save()
    {
        // An attached message is kept when the one holding it is saved.
        if (Parent is not null)
        {
            Parent.ContentChanged();
            return MapiError.Success;
        }
        if (Associated) return SaveSetting();
        if (Folder.DbId == 0) return MapiError.Success;
        _mailbox.Refresh();
        if (!_mailbox.CanWrite(Folder)) return MapiError.NoAccess;
        var isNew = DbId == 0;
        var store = _mailbox.Store;
        var user = _mailbox.User.Id;
        // Deleted Items can be given an appointment, contact, task or note as well as mail.
        if (isNew && Folder.Type == FolderType.Deleted && Get(Pid.MessageClass) is string type)
            _kind = type switch
            {
                _ when type.StartsWith("IPM.Appointment", StringComparison.OrdinalIgnoreCase) => FolderKind.Calendar,
                _ when type.StartsWith("IPM.Contact", StringComparison.OrdinalIgnoreCase) => FolderKind.Contacts,
                _ when type.StartsWith("IPM.Task", StringComparison.OrdinalIgnoreCase) => FolderKind.Tasks,
                _ when type.StartsWith("IPM.StickyNote", StringComparison.OrdinalIgnoreCase) => FolderKind.Notes,
                _ => FolderKind.Mail
            };
        if (IsItem)
        {
            var existing = DbId == 0 ? null : store.GetItem(user, DbId);
            if (DbId != 0 && existing is null) return MapiError.NotFound;
            if (DbId != 0 && !_contentChanged) return MapiError.Success;
            var fields = MapiItem.Fields(_mailbox, _kind, this, Recipients,
                existing is null ? [] : Eas.PimData.Parse(existing.Data), Attachments);
            if (_kind == FolderKind.Calendar) Calendaring.MeetingCalendar.Supersede(store, user, Folder.DbId, fields, DbId);
            if (existing is null)
            {
                DbId = store.AddItem(user, Folder.DbId, Eas.PimData.Serialize(fields));
                Keep(isNew);
            }
            else store.UpdateItem(user, DbId, Eas.PimData.Serialize(fields));
            _contentChanged = false;
            return MapiError.Success;
        }
        if (DbId == 0)
        {
            DbId = store.AddMessage(user, Folder.DbId, ToMime(IsUnsent(Folder)),
                read: Get(Pid.MessageFlags) is not int flags || (flags & 0x1) != 0);
            if (Get(Pid.MessageDeliveryTime) is DateTime received && received.Year > 1970) store.SetReceived(user, DbId, received);
            Keep(isNew);
        }
        else if (_contentChanged && IsUnsent(Folder))
            store.ReplaceMessage(user, DbId, ToMime());
        if (Changes.Get(Pid.FlagStatus) is int flag) store.SetFlagged(user, DbId, flag == 2);
        else if (_contentChanged && _read.Has(Pid.FlagStatus) && !Changes.Has(Pid.FlagStatus) && Changes.Get(Pid.IconIndex) is not null)
            store.SetFlagged(user, DbId, false);
        if (Changes.Get(Pid.Read) is bool read) store.SetRead(user, DbId, read);
        _contentChanged = false;
        return MapiError.Success;
    }
}
