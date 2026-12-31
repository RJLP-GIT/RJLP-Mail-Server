using System.Net;
using System.Text.RegularExpressions;

namespace RJLP.MailRecovery;

/// <summary>Turns formatted mail into plain text, so that nothing in it is ever run by the browser.</summary>
internal static partial class HtmlText
{
    [GeneratedRegex("<(style|script|head|title)\\b.*?</\\1\\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex Hidden();
    [GeneratedRegex("<(br|/p|/div|/tr|/li|/h[1-6])\\b[^>]*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Breaks();
    [GeneratedRegex("<[^>]*>", RegexOptions.None, 2000)]
    private static partial Regex Tags();
    [GeneratedRegex("\\n\\s*\\n\\s*\\n+", RegexOptions.None, 2000)]
    private static partial Regex Gaps();

    public static string? From(string? html)
    {
        if (html is null) return null;
        try
        {
            var text = Tags().Replace(Breaks().Replace(Hidden().Replace(html, " "), "\n"), " ");
            return Gaps().Replace(WebUtility.HtmlDecode(text).Replace("\r", ""), "\n\n").Trim();
        }
        catch (RegexMatchTimeoutException) { return "(The formatted text is too complex to show. Download the message to read it.)"; }
    }
}
