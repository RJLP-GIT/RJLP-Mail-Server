using RJLP.MailServer.Mail;
using MimeKit;

namespace MailServerTests;

/// <summary>Read receipts: who asked, and the notice sent back.</summary>
public sealed class ReadReceiptTests
{
    [Fact]
    public void BuildsTheNoticeForWhoeverAsked()
    {
        using var original = new MimeMessage();
        original.Subject = "Plans";
        original.MessageId = "abc@remote.test";
        Assert.Null(ReadReceipt.Asked(original));
        original.Headers.Add(HeaderId.DispositionNotificationTo, "Carol <carol@remote.test>");
        var to = ReadReceipt.Asked(original)!;
        Assert.Equal("carol@remote.test", to.Address);

        using var receipt = ReadReceipt.Create(original, new MailboxAddress("Alice", "alice@example.test"), to);
        using var stream = new MemoryStream();
        receipt.WriteTo(stream);
        var written = System.Text.Encoding.ASCII.GetString(stream.ToArray());
        Assert.Contains("report-type=disposition-notification", written);
        Assert.Contains("Original-Message-ID: <abc@remote.test>", written);
        Assert.Contains("Subject: Read: Plans", written);
        Assert.Null(ReadReceipt.Asked(receipt));
    }
}
