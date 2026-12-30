using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>Writes a message with the line endings mail uses. MimeKit's own default follows the system.</summary>
internal static class CrlfMessage
{
    private static readonly FormatOptions Format = Make();

    private static FormatOptions Make()
    {
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        return options;
    }

    public static void WriteCrlf(this MimeMessage message, Stream stream) => message.WriteTo(Format, stream);
}
