using System.Collections.Concurrent;
using System.Net;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Eas;

/// <summary>SendMail, SmartReply and SmartForward.</summary>
public sealed class ComposeHandler(MailStore store, Delivery delivery, ServerOptions options, ILogger<ComposeHandler> log)
{
    private const int InvalidMime = 107, NoRecipient = 119, ItemNotFound = 150, TooLarge = 133, SubmissionFailed = 120;
    private readonly ConcurrentDictionary<(long, string), bool> _sent = new();

    /// <summary>Sends a message composed on a device. Returns null (an empty response) on success.</summary>
    public WbxmlNode? Handle(EasContext c)
    {
        byte[] mimeBytes;
        bool saveInSent, replaceMime = false;
        string? sourceId, clientId = null;

        if (c.Request is null) // 12.1: the body is the message and parameters are in the query
        {
            mimeBytes = c.Body;
            saveInSent = c.Query.GetValueOrDefault("SaveInSent") == "T";
            sourceId = c.Query.GetValueOrDefault("ItemId");
        }
        else
        {
            var request = c.Require("ComposeMail:" + c.Command);
            mimeBytes = request.Child("ComposeMail:Mime") is { } m ? m.Opaque ?? System.Text.Encoding.UTF8.GetBytes(m.Value) : [];
            saveInSent = request.Has("ComposeMail:SaveInSentItems");
            replaceMime = request.Has("ComposeMail:ReplaceMime");
            clientId = request.Str("ComposeMail:ClientId");
            var source = request.Child("ComposeMail:Source");
            sourceId = source?.Str("ComposeMail:LongId") ?? source?.Str("ComposeMail:ItemId");
        }

        if (clientId is not null && _sent.ContainsKey((c.User.Id, clientId))) return null; // retried request

        var error = Send(c, mimeBytes, sourceId, saveInSent, replaceMime);
        if (error != 0)
        {
            log.LogWarning("{Command} from {User} failed with status {Status}", c.Command, c.User.Email, error);
            if (c.IsLegacy)
            {
                c.Http.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return null;
            }
            return new WbxmlNode("ComposeMail:" + c.Command, new WbxmlNode("ComposeMail:Status", error));
        }
        if (clientId is not null)
        {
            if (_sent.Count > 10_000) _sent.Clear();
            _sent[(c.User.Id, clientId)] = true;
        }
        return null; // success is an empty response
    }

    private int Send(EasContext c, byte[] mimeBytes, string? sourceId, bool saveInSent, bool replaceMime)
    {
        if (mimeBytes.Length == 0) return InvalidMime;
        if (mimeBytes.Length > options.MaxMessageBytes) return TooLarge;
        MimeMessage message;
        try { message = MimeMessage.Load(new MemoryStream(mimeBytes)); }
        catch (FormatException) { return InvalidMime; }

        using (message)
        {
            MimeMessage? original = null;
            if (c.Command != "SendMail")
            {
                if (!ItemId.TryParse(sourceId, out var folderId, out var id) || store.FindFolder(c.User.Id, folderId) is not { } folder ||
                    store.GetMessage(folder.OwnerId, id)?.FolderId != folderId || store.GetRaw(folder.OwnerId, id) is not { } raw)
                    return ItemNotFound;
                original = EmailData.Parse(raw);
            }
            // Before the original is added below, so that the signature stays with what was written.
            ServerSignature.Apply(store, c.User, message, reply: c.Command != "SendMail");
            if (original is not null && !replaceMime) Quote(message, original, c.Command == "SmartForward");

            // A user may only send as themselves, or as a mailbox shared with them for sending.
            var from = message.From.Mailboxes.FirstOrDefault();
            if (message.From.Count != 1 || from is null || !store.CanSendAs(c.User.Id, from.Address))
            {
                message.From.Clear();
                message.From.Add(new MailboxAddress(c.User.DisplayName, c.User.Email));
            }
            // Written afresh, so that no second header of either kind travels with the checked one.
            var checkedFrom = message.From.Mailboxes.First();
            message.Headers.RemoveAll(HeaderId.From);
            message.Headers.RemoveAll(HeaderId.Sender);
            message.From.Add(checkedFrom);
            // Sending on someone's behalf shows who really wrote it; a phone cannot say otherwise.
            message.Sender = store.FindRecipient(message.From.Mailboxes.First().Address) is { } sendingFor &&
                             store.OnlyOnBehalf(c.User.Id, sendingFor.Id)
                ? new MailboxAddress(c.User.DisplayName, c.User.Email) : null;

            var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
                .Select(a => a.Address).Where(a => a.Contains('@') && !a.Any(char.IsControl)).ToList();
            if (recipients.Count == 0) return NoRecipient;
            if (message.Date == DateTimeOffset.MinValue) message.Date = DateTimeOffset.UtcNow;
            if (string.IsNullOrEmpty(message.MessageId))
                message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(c.User.Email));

            var withBcc = Serialize(message);
            message.Bcc.Clear();
            try { delivery.Route(c.User.Email, recipients, Serialize(message), c.User); }
            catch (MailRefusedException)
            {
                original?.Dispose();
                return SubmissionFailed;
            }
            if (saveInSent)
                store.AddMessage(c.User.Id, store.FolderOfType(c.User.Id, FolderType.Sent).Id, withBcc, read: true);
            original?.Dispose();
        }
        return 0;
    }

    private static byte[] Serialize(MimeMessage message)
    {
        using var ms = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, ms);
        return ms.ToArray();
    }

    /// <summary>Appends the original text to a reply or forward; a forward also carries the attachments.</summary>
    private static void Quote(MimeMessage message, MimeMessage original, bool forward)
    {
        var header = $"From: {original.From}\r\nSent: {original.Date:r}\r\nTo: {original.To}\r\nSubject: {original.Subject}\r\n";
        var originalText = original.TextBody ?? original.HtmlBody ?? "";
        foreach (var part in message.BodyParts.OfType<TextPart>().Where(p => !p.IsAttachment).ToList())
        {
            if (part.IsHtml)
            {
                var quoted = $"<hr><p>{WebUtility.HtmlEncode(header).Replace("\r\n", "<br>")}</p>" +
                             (original.HtmlBody ?? $"<pre>{WebUtility.HtmlEncode(originalText)}</pre>");
                var html = part.Text;
                var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                part.SetText("utf-8", end < 0 ? html + quoted : html.Insert(end, quoted));
            }
            else part.SetText("utf-8", $"{part.Text}\r\n\r\n----- Original Message -----\r\n{header}\r\n{originalText}");
        }

        var attachments = forward ? EmailData.Attachments(original) : [];
        if (attachments.Count == 0 || message.Body is null) return;
        var mixed = new Multipart("mixed") { message.Body };
        foreach (var attachment in attachments) mixed.Add(attachment);
        message.Body = mixed;
    }
}
