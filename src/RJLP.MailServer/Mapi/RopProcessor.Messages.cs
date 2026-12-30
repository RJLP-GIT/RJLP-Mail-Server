using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mapi;

public sealed partial class RopProcessor
{
    /// <summary>Reading, writing and sending messages and their attachments (MS-OXCMSG, MS-OXOMSG).</summary>
    private bool Messages(int rop, int index, MapiReader r, MapiWriter w, uint[] handles, int room)
    {
        var store = mailbox.Store;
        switch (rop)
        {
            case 0x03: // OpenMessage
            {
                int output = r.U8();
                r.U16(); // code page
                r.U64(); // folder
                r.U8();
                var id = r.U64();
                var message = mailbox.Resolve(id) is { } found ? MapiMessage.Open(mailbox, found.Kind, found.DbId) : null;
                if (message is null)
                {
                    Head(w, rop, output, MapiError.NotFound);
                    return true;
                }
                SetHandle(handles, output, message);
                Head(w, rop, output);
                Opened(w, message, room);
                return true;
            }

            case 0x0F: // ReadRecipients
            {
                var first = (int)r.U32();
                r.U16();
                var message = Object<MapiMessage>(handles, index);
                if (message is null || first < 0 || first >= message.Recipients.Count)
                {
                    Head(w, rop, index, MapiError.NotFound);
                    return true;
                }
                var rows = new MapiWriter();
                var count = 0;
                for (var i = first; i < message.Recipients.Count && count < 255; i++, count++)
                {
                    var row = RecipientRow(message.Recipients[i]);
                    if (rows.Length + row.Length > room - 64) break;
                    rows.U32((uint)i).U8(message.Recipients[i].Type).U16(0x0FFF).U16(0).U16(row.Length).Bytes(row);
                }
                Head(w, rop, index);
                w.U8(count).Bytes(rows.ToArray());
                return true;
            }

            case 0x06: // CreateMessage
            {
                int output = r.U8();
                r.U16();
                var folderId = r.U64();
                var associated = r.U8() != 0;
                var folder = mailbox.Folder(folderId) ?? Object<FolderHandle>(handles, index)?.Folder;
                if (folder is null || (associated ? mailbox.IsShared : folder.DbId == 0 || !mailbox.CanWrite(folder)))
                {
                    Head(w, rop, output, folder is null ? MapiError.NotFound : MapiError.NoAccess);
                    return true;
                }
                if (!associated && store.IsOverQuota(mailbox.User))
                {
                    Head(w, rop, output, MapiError.TooBig);
                    return true;
                }
                SetHandle(handles, output, MapiMessage.New(mailbox, folder, associated));
                Head(w, rop, output);
                w.U8(0); // the id is given when it is saved
                return true;
            }

            case 0x0C: // SaveChangesMessage: the handle already read is for the answer
            {
                int input = r.U8();
                r.U8();
                if (Object<MapiMessage>(handles, input) is not { } message)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var saved = message.Save();
                if (saved != MapiError.Success)
                {
                    Head(w, rop, index, saved);
                    return true;
                }
                // An uploaded message is then known to the cache that uploaded it.
                if (message is { Imported: SyncState state, DbId: not 0 })
                    Remember(state, message.Id, store.ChangeNumbers(message.Kind, message.DbId).Change);
                // Accepted and then removed, so that Outlook drops its copy too. What it said goes to the server log.
                if (message.DbId != 0 && message.IsSyncReport)
                {
                    log.LogWarning("Outlook of {Email} reported a synchronisation problem: {Report}", mailbox.User.Email,
                        message.ReportText);
                    store.DiscardMessage(mailbox.User.Id, message.DbId);
                }
                MailboxChanged();
                Head(w, rop, index);
                w.U8(input).U64(message.DbId == 0 ? MapiMailbox.MakeId(0x0700_0000_0000UL + _nextHandle) : message.Id);
                return true;
            }

            case 0x0D: // RemoveAllRecipients
            {
                r.U32();
                var message = Object<MapiMessage>(handles, index);
                message?.Recipients.Clear();
                message?.ContentChanged();
                Head(w, rop, index, message is null ? MapiError.NullObject : MapiError.Success);
                return true;
            }

            case 0x0E: // ModifyRecipients
            {
                var columns = Tags(r);
                var count = r.U16();
                var message = Object<MapiMessage>(handles, index);
                var changes = new SortedDictionary<uint, MapiRecipient?>();
                for (var i = 0; i < count; i++)
                {
                    var row = r.U32();
                    var type = r.U8() & 0x0F;
                    var size = r.U16();
                    changes[row] = size == 0 ? null : ReadRecipient(new MapiReader(r.Bytes(size)), type, columns);
                }
                if (message is null) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    var rows = message.Recipients.Select((x, i) => (Row: (uint)i, Value: x))
                        .ToDictionary(x => x.Row, x => x.Value);
                    foreach (var (row, value) in changes)
                        if (value is null) rows.Remove(row);
                        else rows[row] = value;
                    message.Recipients.Clear();
                    message.Recipients.AddRange(rows.OrderBy(x => x.Key).Select(x => x.Value).Take(1000));
                    message.ContentChanged();
                    Head(w, rop, index);
                }
                return true;
            }

            case 0x11: // SetMessageReadFlag: the handle already read is for the answer
            {
                int input = r.U8();
                var flags = r.U8();
                if (Object<MapiMessage>(handles, input) is not { } message)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    return true;
                }
                var changed = false;
                if ((flags & 0x30) == 0 && message.DbId != 0 && !message.IsItem && !message.Associated && mailbox.CanWrite(message.Folder))
                {
                    var read = (flags & 0x04) == 0;
                    changed = message.Get(Pid.Read) is not bool now || now != read;
                    store.SetRead(mailbox.User.Id, message.DbId, read);
                    message.Changes[Pid.Read] = read;
                    if (changed) MailboxChanged();
                }
                Head(w, rop, index);
                w.Bool(changed);
                return true;
            }

            case 0x22: // OpenAttachment
            {
                int output = r.U8();
                r.U8();
                var number = (int)r.U32();
                var message = Object<MapiMessage>(handles, index);
                if (message?.Attachments.FirstOrDefault(a => a.Number == number) is not { } attachment)
                {
                    Head(w, rop, output, MapiError.NotFound);
                    return true;
                }
                SetHandle(handles, output, new AttachmentHandle(message, attachment));
                Head(w, rop, output);
                return true;
            }

            case 0x23: // CreateAttachment
            {
                int output = r.U8();
                if (Object<MapiMessage>(handles, index) is not { } message || message.Attachments.Count >= 500)
                {
                    Head(w, rop, output, MapiError.NullObject);
                    return true;
                }
                // Attachments being written are held in memory, so their total is bounded.
                if (message.Attachments.Sum(a => (long)(a.Get(Pid.AttachSize) as int? ?? 0)) > mailbox.Options.MaxMessageBytes)
                {
                    Head(w, rop, output, MapiError.TooBig);
                    return true;
                }
                var attachment = new MapiAttachment(message.Attachments.Count == 0 ? 0 : message.Attachments.Max(a => a.Number) + 1);
                message.Attachments.Add(attachment);
                message.ContentChanged();
                SetHandle(handles, output, new AttachmentHandle(message, attachment));
                Head(w, rop, output);
                w.U32((uint)attachment.Number);
                return true;
            }

            case 0x24: // DeleteAttachment
            {
                var number = (int)r.U32();
                var message = Object<MapiMessage>(handles, index);
                if (message?.Attachments.RemoveAll(a => a.Number == number) is not > 0) Head(w, rop, index, MapiError.NotFound);
                else
                {
                    message.ContentChanged();
                    Head(w, rop, index);
                }
                return true;
            }

            case 0x25: // SaveChangesAttachment: kept when the message is saved
                r.U8();
                r.U8();
                Head(w, rop, index);
                return true;

            case 0x46: // OpenEmbeddedMessage
            {
                int output = r.U8();
                r.U16();
                var flags = r.U8();
                if (Object<AttachmentHandle>(handles, index) is not { } a ||
                    a.Message.Embed(a.Attachment, create: (flags & 0x02) != 0) is not { } held)
                {
                    Head(w, rop, output, MapiError.NotFound);
                    return true;
                }
                SetHandle(handles, output, held);
                Head(w, rop, output);
                w.U8(0).U64(MapiMailbox.MakeId(0x0700_0000_0000UL + _nextHandle));
                Opened(w, held, room);
                return true;
            }

            case 0x2B: // OpenStream
            {
                int output = r.U8();
                var tag = r.U32();
                var mode = r.U8();
                var target = Object<object>(handles, index);
                var id = (int)(tag >> 16);
                var type = (int)(tag & 0xFFFF);
                var create = mode == 2;
                var value = create ? null : Properties(handles, index)?.Get(id);
                if (target is null || !create && value is null && mode == 0)
                {
                    Head(w, rop, output, target is null ? MapiError.NullObject : MapiError.NotFound);
                    return true;
                }
                var content = value switch
                {
                    byte[] b => b,
                    string s => (type == PropType.String8 ? Encoding.UTF8 : Encoding.Unicode).GetBytes(s),
                    _ => []
                };
                SetHandle(handles, output, new StreamHandle(target, id, type, content, mode != 0));
                Head(w, rop, output);
                w.U32((uint)content.Length);
                return true;
            }

            case 0x2C: // ReadStream
            {
                long count = r.U16();
                if (count == 0xBABE) count = r.U32();
                if (Object<StreamHandle>(handles, index) is not { } stream)
                {
                    Head(w, rop, index, MapiError.NullObject);
                    w.U16(0);
                    return true;
                }
                var buffer = new byte[Math.Clamp(Math.Min(count, room - 16), 0, 0x7000)];
                var read = stream.Data.Read(buffer);
                Head(w, rop, index);
                w.U16(read).Bytes(buffer.AsSpan(0, read));
                return true;
            }

            case 0x2D or 0x90 or 0xA3: // WriteStream and its variants
            {
                var data = r.Bytes(r.U16());
                var stream = Object<StreamHandle>(handles, index);
                if (stream is not { Writable: true } || stream.Data.Position + data.Length > mailbox.Options.MaxMessageBytes)
                {
                    Head(w, rop, index, stream is null ? MapiError.NullObject : MapiError.TooBig);
                    w.U16(0);
                    return true;
                }
                stream.Data.Write(data);
                stream.Written = true;
                if (rop == 0x90) Commit(stream);
                Head(w, rop, index);
                w.U16(data.Length);
                return true;
            }

            case 0x2E: // SeekStream
            {
                var origin = r.U8();
                var offset = unchecked((long)r.U64());
                var stream = Object<StreamHandle>(handles, index);
                var to = stream is null ? -1 : offset + origin switch { 0 => 0, 2 => stream.Data.Length, _ => stream.Data.Position };
                if (to < 0 || to > mailbox.Options.MaxMessageBytes)
                {
                    Head(w, rop, index, MapiError.InvalidParameter);
                    return true;
                }
                stream!.Data.Position = to;
                Head(w, rop, index);
                w.U64((ulong)to);
                return true;
            }

            case 0x2F: // SetStreamSize
            {
                var size = r.U64();
                var stream = Object<StreamHandle>(handles, index);
                if (stream is not { Writable: true } || size > (ulong)mailbox.Options.MaxMessageBytes)
                    Head(w, rop, index, stream is null ? MapiError.NullObject : MapiError.TooBig);
                else
                {
                    stream.Data.SetLength((long)size);
                    stream.Written = true;
                    Head(w, rop, index);
                }
                return true;
            }

            case 0x5E: // GetStreamSize
            {
                if (Object<StreamHandle>(handles, index) is not { } stream) Head(w, rop, index, MapiError.NullObject);
                else
                {
                    Head(w, rop, index);
                    w.U32((uint)stream.Data.Length);
                }
                return true;
            }

            case 0x5D: // CommitStream
            {
                var stream = Object<StreamHandle>(handles, index);
                if (stream is not null) Commit(stream);
                Head(w, rop, index, stream is null ? MapiError.NullObject : MapiError.Success);
                return true;
            }

            case 0x32: // SubmitMessage
                r.U8();
                Head(w, rop, index, Submit(Object<MapiMessage>(handles, index)));
                return true;

            case 0x4A: // TransportSend
            {
                var error = Submit(Object<MapiMessage>(handles, index));
                Head(w, rop, index, error);
                if (error == MapiError.Success) w.U8(1); // no properties to hand back
                return true;
            }

            default:
                return false;
        }
    }

    // What opening a message answers with: its subject and who it is addressed to.
    private static void Opened(MapiWriter w, MapiMessage message, int room)
    {
        w.U8(0); // no named properties to announce
        TypedString(w, message.Get(Pid.SubjectPrefix) as string);
        TypedString(w, message.Get(Pid.NormalizedSubject) as string);
        w.U16(message.Recipients.Count).U16(0); // no extra columns
        var rows = new MapiWriter();
        var count = 0;
        foreach (var recipient in message.Recipients.Take(255))
        {
            var row = RecipientRow(recipient);
            if (rows.Length + row.Length > Math.Min(room - 1024, 16 * 1024)) break;
            rows.U8(recipient.Type).U16(0x0FFF).U16(0).U16(row.Length).Bytes(row);
            count++;
        }
        w.U8(count).Bytes(rows.ToArray());
    }

    private static void TypedString(MapiWriter w, string? value)
    {
        if (string.IsNullOrEmpty(value)) w.U8(1);
        else w.U8(4).Unicode(value);
    }

    // An SMTP recipient with its address and name in Unicode (MS-OXCDATA 2.8.3).
    private static byte[] RecipientRow(MapiRecipient recipient) => new MapiWriter()
        .U16(0x0003 | 0x0008 | 0x0010 | 0x0040 | 0x0200)
        .Unicode(recipient.Email).Unicode(recipient.Name)
        .U16(0).U8(0).ToArray();

    private static MapiRecipient ReadRecipient(MapiReader r, int type, uint[] columns)
    {
        var flags = r.U16();
        var kind = flags & 0x7;
        var unicode = (flags & 0x0200) != 0;
        string Text() => unicode ? r.Unicode() : r.Ascii();
        string email = "", name = "", dn = "";
        if (kind == 1)
        {
            r.U8();
            r.U8();
            dn = r.Ascii();
        }
        if (kind is 6 or 7)
        {
            r.Bytes(r.U16());
            r.Bytes(r.U16());
        }
        if (kind == 0 && (flags & 0x8000) != 0) r.Ascii();
        if ((flags & 0x0008) != 0) email = Text();
        if ((flags & 0x0010) != 0) name = Text();
        if ((flags & 0x0400) != 0) Text();
        if ((flags & 0x0020) != 0) Text();
        var columnCount = r.U16();
        var values = new Dictionary<int, object>();
        if (columnCount > 0)
        {
            var flagged = r.U8() != 0;
            foreach (var tag in columns.Take(columnCount))
            {
                var valueType = (int)(tag & 0xFFFF);
                if (valueType == PropType.Unspecified) valueType = r.U16();
                var flag = flagged ? r.U8() : (byte)0;
                if (flag == 1) continue;
                var value = PropValue.Read(r, flag == 0x0A ? PropType.Error : valueType);
                if (flag == 0) values[(int)(tag >> 16)] = value;
            }
        }
        string? Of(int id) => values.GetValueOrDefault(id) as string;
        if (email.Length == 0 || !email.Contains('@'))
            email = Of(Pid.SmtpAddress) ?? MapiMailbox.EmailOfDn(dn) ??
                    MapiMailbox.EmailOfDn(Of(Pid.EmailAddress) ?? email) ?? Of(Pid.EmailAddress) ?? email;
        if (name.Length == 0) name = Of(Pid.DisplayName) ?? Of(Pid.TransmittableDisplayName) ?? email;
        return new(type is 2 or 3 ? type : 1, name, email);
    }

    private void Commit(StreamHandle stream)
    {
        var bytes = stream.Data.ToArray();
        object value = stream.Type switch
        {
            PropType.Unicode => Encoding.Unicode.GetString(bytes).TrimEnd('\0'),
            PropType.String8 => Encoding.UTF8.GetString(bytes).TrimEnd('\0'),
            _ => bytes
        };
        Set(stream.Target, stream.Id, value);
        stream.Written = false;
    }

    private uint Submit(MapiMessage? message)
    {
        if (message is null) return MapiError.NullObject;
        var user = mailbox.Actor;
        var store = mailbox.Store;
        if (message.DbId != 0 && !mailbox.CanWrite(message.Folder)) return MapiError.NoAccess;
        // Who it is to be from: oneself, or a mailbox shared with permission to send as it.
        var named = message.Get(Pid.SentRepresentingSmtp) as string ?? message.Get(Pid.SentRepresentingEmail) as string;
        var from = named is null ? null : store.FindRecipient(MapiMailbox.EmailOfDn(named) ?? named);
        from ??= mailbox.User;
        if (!store.MaySendFor(user.Id, from.Id))
        {
            log.LogWarning("MAPI message from {Email} not sent: they may not send as {Other}", user.Email, from.Email);
            return MapiError.NoAccess;
        }
        var recipients = message.Recipients.Select(x => x.Email).Where(e => MailboxAddress.TryParse(e, out _)).ToList();
        if (recipients.Count == 0 || recipients.Count != message.Recipients.Count)
        {
            log.LogWarning("MAPI message from {Email} not sent: {Count} of its recipients have no usable address",
                user.Email, message.Recipients.Count - recipients.Count);
            return MapiError.InvalidParameter;
        }
        var raw = message.ToMime(from: from);
        if (store.OnlyOnBehalf(user.Id, from.Id)) raw = Mail.Notices.OnBehalf(raw, user);
        if (raw.Length > mailbox.Options.MaxMessageBytes) return MapiError.TooBig;
        byte[] outgoing;
        using (var mime = MimeMessage.Load(new MemoryStream(raw)))
        {
            var format = FormatOptions.Default.Clone();
            format.HiddenHeaders.Add(HeaderId.Bcc);
            var stripped = new MemoryStream();
            mime.WriteTo(format, stripped);
            outgoing = stripped.ToArray();
        }
        try { delivery.Route(from.Email, recipients, delivery.Sign(user, outgoing), user); }
        catch (MailRefusedException e)
        {
            log.LogWarning("MAPI message from {Email} refused: {Reason}", user.Email, e.Message);
            return MapiError.NoAccess;
        }
        // The draft in the Outbox gives way to the copy in Sent Items.
        var box = mailbox.User.Id;
        if (message.DbId != 0) store.DiscardMessage(box, message.DbId);
        if (message.Get(Pid.DeleteAfterSubmit) is not true)
            store.AddMessage(box, store.FolderOfType(box, FolderType.Sent).Id, raw, read: true);
        MailboxChanged();
        log.LogInformation("MAPI message from {Email} sent to {Count} recipients", user.Email, recipients.Count);
        return MapiError.Success;
    }
}
