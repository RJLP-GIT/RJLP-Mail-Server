using System.Text;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>What a sender asked to be told about one recipient (RFC 3461 NOTIFY). Nothing asked means failures and delays.</summary>
[Flags]
public enum Notify
{
    /// <summary>Nothing was said.</summary>
    Default = 0,
    /// <summary>Send no reports at all.</summary>
    Never = 1,
    /// <summary>Say when it arrives.</summary>
    Success = 2,
    /// <summary>Say when it cannot be delivered.</summary>
    Failure = 4,
    /// <summary>Say when it is taking long.</summary>
    Delay = 8
}

/// <summary>What the person sending asked for, carried along while their message is routed.</summary>
public static class DeliveryRequest
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, Notify>?> Current = new();

    /// <summary>Per recipient address, ignoring case; null when nothing was asked.</summary>
    public static IReadOnlyDictionary<string, Notify>? Wanted
    {
        get => Current.Value;
        set => Current.Value = value;
    }

    /// <summary>What was asked about one recipient.</summary>
    public static Notify For(string recipient) => Wanted?.GetValueOrDefault(recipient) ?? Notify.Default;

    /// <summary>Whether failures are to be reported.</summary>
    public static bool Failures(Notify asked) => asked == Notify.Default || asked.HasFlag(Notify.Failure);

    /// <summary>Whether delays are to be reported.</summary>
    public static bool Delays(Notify asked) => asked == Notify.Default || asked.HasFlag(Notify.Delay);
}

/// <summary>The outcomes a delivery report can tell of.</summary>
public enum ReportAction
{
    /// <summary>It will not be delivered.</summary>
    Failed,
    /// <summary>Still trying.</summary>
    Delayed,
    /// <summary>It is in the mailbox.</summary>
    Delivered,
    /// <summary>Handed to a server that sends no confirmations.</summary>
    Relayed
}

/// <summary>Writes standard delivery status notifications (RFC 3461, 3462 and 3464), which mail programs recognise.</summary>
public static class DeliveryReport
{
    private const int ReturnWhole = 2 * 1024 * 1024;

    /// <summary>The report, ready to store or send.</summary>
    /// <param name="hostname">This server's name.</param>
    /// <param name="domain">The domain the report comes from.</param>
    /// <param name="to">Who sent the message the report is about.</param>
    /// <param name="recipient">The recipient concerned.</param>
    /// <param name="action">What happened.</param>
    /// <param name="status">The enhanced status code, such as 5.1.1.</param>
    /// <param name="reason">The explanation in words.</param>
    /// <param name="original">The message the report is about.</param>
    public static byte[] Build(string hostname, string domain, MailboxAddress to, string recipient, ReportAction action,
        string status, string reason, byte[] original)
    {
        var (subject, lead) = action switch
        {
            ReportAction.Failed => ("Undeliverable message", $"Your message to {recipient} could not be delivered."),
            ReportAction.Delayed => ("Delivery delayed",
                $"Your message to {recipient} has not been delivered yet. The server is still trying; you need not send it again."),
            ReportAction.Delivered => ("Message delivered", $"Your message to {recipient} was delivered to their mailbox."),
            _ => ("Message passed on",
                $"Your message to {recipient} was accepted by their mail server, which does not confirm delivery.")
        };
        reason = Line(reason);

        using var report = new MimeMessage();
        report.From.Add(new MailboxAddress("Mail Delivery System", $"postmaster@{domain}"));
        report.To.Add(to);
        report.Subject = subject;
        report.Headers.Add(HeaderId.AutoSubmitted, "auto-replied");

        var fields = new StringBuilder()
            .Append("Reporting-MTA: dns; ").Append(hostname).Append("\r\n\r\n")
            .Append("Final-Recipient: rfc822; ").Append(Line(recipient)).Append("\r\n")
            .Append("Action: ").Append(action.ToString().ToLowerInvariant()).Append("\r\n")
            .Append("Status: ").Append(status).Append("\r\n");
        if (reason.Length > 0) fields.Append("Diagnostic-Code: smtp; ").Append(reason).Append("\r\n");

        var body = new MultipartReport("delivery-status")
        {
            new TextPart("plain") { Text = lead + (reason.Length > 0 ? $"\r\n\r\n{reason}" : "") + "\r\n" },
            new MimePart("message", "delivery-status")
            {
                Content = new MimeContent(new MemoryStream(Encoding.UTF8.GetBytes(fields.ToString())))
            }
        };
        // Failures give the message back when it is small; otherwise, and for good news, its headers are enough.
        var whole = action == ReportAction.Failed && original.Length <= ReturnWhole;
        var end = original.AsSpan().IndexOf("\r\n\r\n"u8);
        body.Add(new MimePart("message", "rfc822")
        {
            Content = new MimeContent(new MemoryStream(whole || end < 0 ? original : original[..(end + 4)])),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = "original.eml" }
        });
        report.Body = body;
        using var stream = new MemoryStream();
        report.WriteCrlf(stream);
        return stream.ToArray();
    }

    // One line, so that nothing from another server can add fields of its own.
    private static string Line(string? text)
    {
        var line = string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        return new string(line.Where(c => !char.IsControl(c)).Take(500).ToArray()).Trim();
    }
}
