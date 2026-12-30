using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>Messages the server writes around someone else's: journal reports and notes to delegates.</summary>
public static class Notices
{
    /// <summary>
    /// A journal report: who the message was from and every address it was delivered to, including those hidden
    /// by Bcc, with the message itself attached.
    /// </summary>
    public static byte[] Journal(User journal, string sender, IReadOnlyList<string> recipients, byte[] raw)
    {
        var (subject, attached, id) = Attach(raw);
        return Write(journal, subject.Length > 0 ? subject : "(no subject)",
            $"Sender: {Line(sender)}\r\nSubject: {Line(subject)}\r\nMessage-Id: {Line(id)}\r\n" +
            string.Concat(recipients.Select(r => $"Recipient: {Line(r)}\r\n")), attached);
    }

    /// <summary>
    /// Tells a delegate of an invitation the owner was sent. It carries the invitation as an attachment, so that
    /// accepting cannot answer for the delegate by mistake.
    /// </summary>
    public static byte[] Invitation(User delegateUser, User owner, byte[] raw)
    {
        var (subject, attached, _) = Attach(raw);
        return Write(delegateUser, $"Invitation for {owner.DisplayName}: {subject}",
            $"{Line(owner.DisplayName)} <{owner.Email}> was sent a meeting invitation. It is in their calendar, " +
            "where you can change it if you may change their calendar. The invitation is attached.\r\n", attached);
    }

    /// <summary>Tells someone that an administrator changed how they sign in.</summary>
    public static byte[] SignInChanged(string to, User owner, string what)
    {
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{Delivery.DomainOf(owner.Email)}"));
        message.To.Add(new MailboxAddress(owner.DisplayName, to));
        message.Subject = "Your sign-in was changed by an administrator";
        message.Headers.Add("Auto-Submitted", "auto-generated");
        message.Body = new TextPart("plain")
        {
            Text = $"An administrator {what} of {owner.Email} on {DateTime.UtcNow:d MMMM yyyy 'at' HH:mm} UTC.\r\n\r\n" +
                   "If you did not ask for this, contact whoever looks after your mail and ask why.\r\n"
        };
        using var result = new MemoryStream();
        message.WriteCrlf(result);
        return result.ToArray();
    }

    /// <summary>Marks a message as sent by one person for another, with a Sender header.</summary>
    public static byte[] OnBehalf(byte[] raw, User writer)
    {
        using var message = Eas.EmailData.Parse(raw);
        message.Sender = new MailboxAddress(writer.DisplayName, writer.Email);
        using var result = new MemoryStream();
        message.WriteCrlf(result);
        return result.ToArray();
    }

    // Kept off new lines, so that a subject cannot add a line that reads like one of the report's own.
    private static string Line(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));

    private static (string Subject, MimeEntity Part, string MessageId) Attach(byte[] raw)
    {
        try
        {
            var original = Eas.EmailData.Parse(raw);
            var part = new MessagePart { Message = original, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) };
            part.ContentDisposition.FileName = "message.eml";
            return (original.Subject ?? "", part, original.MessageId ?? "");
        }
        catch (FormatException)
        {
            // Unreadable as a message, so kept byte for byte.
            return ("", new MimePart("application", "octet-stream")
            {
                Content = new MimeContent(new MemoryStream(raw)),
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = "message.eml"
            }, "");
        }
    }

    private static byte[] Write(User to, string subject, string text, MimeEntity attached)
    {
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{Delivery.DomainOf(to.Email)}"));
        message.To.Add(new MailboxAddress(to.DisplayName, to.Email));
        message.Subject = Line(subject);
        message.Body = new Multipart("mixed") { new TextPart("plain") { Text = text }, attached };
        using var result = new MemoryStream();
        message.WriteCrlf(result);
        return result.ToArray();
    }
}
