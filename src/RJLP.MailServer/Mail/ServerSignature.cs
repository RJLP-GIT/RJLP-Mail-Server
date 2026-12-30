using System.Net;
using System.Text.RegularExpressions;
using RJLP.MailServer.Storage;
using MimeKit;
using MimeKit.Utils;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Adds the company signature to mail that phones, Outlook and other programs send, when an administrator has switched
/// that on. Webmail adds it while the message is being written, so its mail is not touched here.
/// </summary>
public static partial class ServerSignature
{
    [GeneratedRegex(@"<div[^>]*\b(id|name|class)\s*=\s*[""']?(appendonsend|divRplyFwdMsg|messageReplySection|gmail_quote)|<blockquote\b|" +
                    @"<div[^>]*border-top:\s*solid|-{3,}\s*(Original|Forwarded) [Mm]essage\s*-{3,}", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlQuote();

    [GeneratedRegex(@"^(-{3,}\s*(Original|Forwarded) [Mm]essage.*|_{10,}\s*|From: .+|On .+wrote:\s*|>.*)$", RegexOptions.Multiline)]
    private static partial Regex TextQuote();

    [GeneratedRegex(@"<br\s*/?>|</(div|p|tr|li|h[1-3])>", RegexOptions.IgnoreCase)]
    private static partial Regex Breaks();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex("src=\"data:image/(png|jpeg|gif);base64,([A-Za-z0-9+/=]+)\"")]
    private static partial Regex DataPicture();

    [GeneratedRegex(@"^\s*(re|fw|fwd|aw|sv)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex ReplySubject();

    /// <summary>The same for a message held as bytes; they come back unchanged when nothing is to be added.</summary>
    public static byte[] Apply(MailStore store, User writer, byte[] raw)
    {
        if (!store.SignsOnServer() || store.AssignedSignature(writer.Id) is null) return raw;
        using var message = MimeMessage.Load(new MemoryStream(raw));
        if (!Apply(store, writer, message)) return raw;
        using var output = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, output);
        return output.ToArray();
    }

    /// <summary>
    /// Adds the writer's company signature below what was written and above what is quoted. Returns whether it did.
    /// "reply" says so when the message alone does not show it.
    /// </summary>
    public static bool Apply(MailStore store, User writer, MimeMessage message, bool reply = false)
    {
        if (!store.SignsOnServer() || store.AssignedSignature(writer.Id) is not { } assigned) return false;
        reply |= !string.IsNullOrEmpty(message.InReplyTo) || message.References.Count > 0 || ReplySubject().IsMatch(message.Subject ?? "");
        if (reply && !assigned.OnReplies || message.Body is null || !MayChange(message)) return false;

        var html = SignatureFields.Render(assigned.Template.Html,
            SignatureFields.Values(writer, store.Profile(writer.Id), store.Organization()));
        var plain = PlainText(html);
        var parts = message.BodyParts.OfType<TextPart>().Where(p => !p.IsAttachment && (p.IsPlain || p.IsHtml)).ToList();
        if (parts.Count == 0 || parts.Any(p => AlreadySigned(p, plain, reply))) return false;

        foreach (var part in parts)
        {
            var text = part.Text;
            if (part.IsPlain)
            {
                var at = reply && TextQuote().Match(text) is { Success: true } quote ? quote.Index : text.Length;
                part.SetText("utf-8", text[..at].TrimEnd() + "\r\n\r\n" + plain + "\r\n" + (at < text.Length ? "\r\n" + text[at..] : ""));
                continue;
            }
            var pictures = new List<MimePart>();
            var block = "<div><br>" + Pictures(html, pictures) + "</div>";
            var index = reply && HtmlQuote().Match(text) is { Success: true } found ? Opening(text, found.Index) : -1;
            if (index < 0) index = text.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            part.SetText("utf-8", index < 0 ? text + block : text.Insert(index, block));
            if (pictures.Count > 0) Relate(message, part, pictures);
        }
        return true;
    }

    /// <summary>
    /// Adds the company disclaimer to a message going to another server, unless that would break it. Returns
    /// whether it did.
    /// </summary>
    public static bool AddDisclaimer(MimeMessage message, string disclaimer)
    {
        if (disclaimer.Trim().Length == 0 || message.Body is null || !MayChange(message)) return false;
        var plain = string.Join("\r\n", disclaimer.ReplaceLineEndings("\n").Trim().Split('\n'));
        var parts = message.BodyParts.OfType<TextPart>().Where(p => !p.IsAttachment && (p.IsPlain || p.IsHtml)).ToList();
        foreach (var part in parts)
        {
            var text = part.Text;
            if (part.IsPlain) part.SetText("utf-8", text.TrimEnd() + "\r\n\r\n-- \r\n" + plain + "\r\n");
            else
            {
                var block = "<hr><div>" + WebUtility.HtmlEncode(plain).Replace("\r\n", "<br>") + "</div>";
                var at = text.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                part.SetText("utf-8", at < 0 ? text + block : text.Insert(at, block));
            }
        }
        return parts.Count > 0;
    }

    // A signed or encrypted message would be broken by any change; invitations, receipts and automatic mail are not letters.
    private static bool MayChange(MimeMessage message) =>
        !message.Headers.Contains("Auto-Submitted") && !Entities(message.Body!).Any(e =>
            e.ContentType.IsMimeType("multipart", "signed") || e.ContentType.IsMimeType("multipart", "encrypted") ||
            e.ContentType.IsMimeType("multipart", "report") || e.ContentType.IsMimeType("text", "calendar") ||
            e.ContentType.IsMimeType("application", "pkcs7-mime") || e.ContentType.IsMimeType("application", "x-pkcs7-mime"));

    private static IEnumerable<MimeEntity> Entities(MimeEntity entity) =>
        entity is Multipart many ? many.SelectMany(Entities).Prepend(entity) : [entity];

    // Such as a draft begun in webmail and sent from a phone.
    private static bool AlreadySigned(TextPart part, string signature, bool reply)
    {
        static string Squash(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        var text = part.Text;
        var quote = !reply ? null : part.IsHtml ? HtmlQuote().Match(text) : TextQuote().Match(text);
        if (quote is { Success: true }) text = text[..quote.Index];
        var wanted = Squash(signature);
        return wanted.Length > 0 && Squash(part.IsHtml ? PlainText(text) : text).Contains(wanted, StringComparison.Ordinal);
    }

    private static string PlainText(string html) => string.Join("\r\n", WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(html, "\n"), ""))
        .Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));

    // A marker may sit inside an element; the signature goes before the whole of it.
    private static int Opening(string html, int at) => html[at] == '<' ? at : Math.Max(0, html.LastIndexOf('<', at));

    private static string Pictures(string html, List<MimePart> pictures) => DataPicture().Replace(html, match =>
    {
        var picture = new MimePart("image", match.Groups[1].Value)
        {
            Content = new MimeContent(new MemoryStream(Convert.FromBase64String(match.Groups[2].Value))),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentId = MimeUtils.GenerateMessageId(),
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline)
        };
        pictures.Add(picture);
        return $"src=\"cid:{picture.ContentId}\"";
    });

    // The formatted text and its pictures become one related part, where the text was.
    private static void Relate(MimeMessage message, TextPart part, List<MimePart> pictures)
    {
        var parent = Entities(message.Body!).OfType<Multipart>().FirstOrDefault(m => m.Contains(part));
        if (parent is MultipartRelated)
        {
            foreach (var picture in pictures) parent.Add(picture);
            return;
        }
        var related = new MultipartRelated { part };
        foreach (var picture in pictures) related.Add(picture);
        if (parent is null) message.Body = related;
        else parent[parent.IndexOf(part)] = related;
    }
}
