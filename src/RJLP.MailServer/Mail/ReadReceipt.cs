using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>The notice that a message has been opened, sent only when the reader agrees (RFC 8098).</summary>
public static class ReadReceipt
{
    /// <summary>Where the sender asked for a receipt to go, or null.</summary>
    public static MailboxAddress? Asked(MimeMessage message) =>
        message.Headers[HeaderId.DispositionNotificationTo] is { } value && InternetAddressList.TryParse(value, out var list)
            ? list.Mailboxes.FirstOrDefault() : null;

    /// <summary>The receipt itself, from the reader to whoever asked.</summary>
    public static MimeMessage Create(MimeMessage original, MailboxAddress reader, MailboxAddress to)
    {
        var message = new MimeMessage();
        message.From.Add(reader);
        message.To.Add(to);
        message.Subject = "Read: " + original.Subject;
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(reader.Address));
        if (!string.IsNullOrEmpty(original.MessageId)) message.InReplyTo = original.MessageId;
        var notice = new MessageDispositionNotification();
        notice.Fields.Add("Reporting-UA", "RJLP-Mail-Server");
        notice.Fields.Add("Final-Recipient", "rfc822; " + reader.Address);
        if (!string.IsNullOrEmpty(original.MessageId)) notice.Fields.Add("Original-Message-ID", $"<{original.MessageId}>");
        notice.Fields.Add("Disposition", "manual-action/MDN-sent-manually; displayed");
        var report = new MultipartReport("disposition-notification")
        {
            new TextPart("plain") { Text = $"Your message \"{original.Subject}\" was opened by {reader.Address}." },
            notice
        };
        message.Body = report;
        return message;
    }
}
