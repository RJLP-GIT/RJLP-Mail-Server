using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Tnef;

namespace RJLP.MailServer.Mail;

/// <summary>
/// Outlook's "winmail.dat" (TNEF, MS-OXTNEF): a wrapper only Outlook opens. It is unpacked into ordinary
/// attachments as mail is delivered, so that phones can read them.
/// </summary>
public static class Winmail
{
    /// <summary>The message with winmail.dat unpacked, or the same bytes if there was nothing to do.</summary>
    public static byte[] Unpack(byte[] raw)
    {
        // Most mail has none, and is not worth taking apart to find out.
        if (raw.AsSpan().IndexOf("ms-tnef"u8) < 0 && raw.AsSpan().IndexOf("winmail.dat"u8) < 0) return raw;
        try
        {
            using var message = Eas.EmailData.Parse(raw);
            // Changing a signed or encrypted message would break it.
            if (message.Body is MultipartSigned or MultipartEncrypted or ApplicationPkcs7Mime) return raw;
            var changed = false;
            foreach (var wrapper in message.BodyParts.OfType<TnefPart>().ToList())
                changed |= Replace(message, wrapper);
            if (!changed) return raw;
            using var result = new MemoryStream();
            message.WriteCrlf(result);
            return result.ToArray();
        }
        // It comes from outside and may be damaged; the message is then delivered as it arrived.
        catch (Exception) { return raw; }
    }

    private static bool Replace(MimeMessage message, TnefPart wrapper)
    {
        // Neither is disposed: the parts taken from them are still to be written out.
        var found = ((ITnefPart)wrapper).LoadTnefMessage().ConvertToMime().Message.BodyParts.ToList();
        var files = found.Where(p => p.IsAttachment || p is not TextPart).ToList();
        // With no files in it there may still be something only the wrapper holds, such as a meeting.
        if (files.Count == 0) return false;
        // The wrapper's own copy of the text is wanted only if the message has none.
        if (message.TextBody is null && message.HtmlBody is null)
            files.InsertRange(0, found.Except(files).ToList());

        if (ReferenceEquals(message.Body, wrapper))
        {
            var mixed = new Multipart("mixed");
            foreach (var part in files) mixed.Add(part);
            message.Body = mixed;
            return true;
        }
        if (ParentOf(message.Body, wrapper) is not { } parent) return false;
        var at = parent.IndexOf(wrapper);
        parent.RemoveAt(at);
        foreach (var part in files) parent.Insert(at++, part);
        return true;
    }

    private static Multipart? ParentOf(MimeEntity? node, MimeEntity wanted)
    {
        if (node is not Multipart multipart) return null;
        if (multipart.Contains(wanted)) return multipart;
        return multipart.Select(child => ParentOf(child, wanted)).FirstOrDefault(p => p is not null);
    }
}
