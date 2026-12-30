using System.Net;
using System.Text.RegularExpressions;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mail;

/// <summary>Fills the places in a signature template, such as {JobTitle}, with one mailbox's details.</summary>
public static partial class SignatureFields
{
    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Place();

    // Where one line of a signature ends and the next begins.
    [GeneratedRegex(@"(<br\s*/?>|</?(?:div|p|tr|li|h[1-3])(?:\s[^>]*)?>)", RegexOptions.IgnoreCase)]
    private static partial Regex LineEnd();

    [GeneratedRegex(@"(?<=^|>)[^<]+(?=<|$)")]
    private static partial Regex Words();

    /// <summary>The places that can be used, with this mailbox's values.</summary>
    public static Dictionary<string, string> Values(User user, Profile p, Organization o)
    {
        static string Join(string separator, params string[] parts) => string.Join(separator, parts.Where(v => v.Length > 0));
        var full = Join(" ", p.FirstName, p.LastName);
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["FirstName"] = p.FirstName, ["LastName"] = p.LastName, ["FullName"] = full.Length > 0 ? full : user.DisplayName,
            ["DisplayName"] = user.DisplayName, ["Email"] = user.Email, ["JobTitle"] = p.JobTitle, ["Department"] = p.Department,
            ["Phone"] = p.Phone, ["Mobile"] = p.Mobile, ["Fax"] = p.Fax, ["Office"] = p.Office, ["Street"] = p.Street,
            ["City"] = p.City, ["State"] = p.State, ["PostalCode"] = p.PostalCode, ["Country"] = p.Country,
            ["Address"] = Join(", ", p.Street, p.City, Join(" ", p.State, p.PostalCode), p.Country),
            ["Company"] = o.Company, ["CompanyWebsite"] = o.Website, ["CompanyPhone"] = o.Phone, ["CompanyAddress"] = o.Address
        };
    }

    /// <summary>
    /// The template with its places filled. A line whose places are all empty for this mailbox is left out, so that
    /// "Mobile: {Mobile}" does not appear without a number. Unknown names in braces stay as written.
    /// </summary>
    public static string Render(string html, IReadOnlyDictionary<string, string> values)
    {
        var parts = LineEnd().Split(html);
        for (var i = 0; i < parts.Length; i += 2)
        {
            var known = Place().Matches(parts[i]).Where(m => values.ContainsKey(m.Groups[1].Value)).ToList();
            if (known.Count == 0) continue;
            if (known.All(m => values[m.Groups[1].Value].Length == 0))
            {
                // The tags stay so that the layout is still well formed; only the words and the line break go.
                parts[i] = Words().Replace(parts[i], "");
                if (i + 1 < parts.Length && parts[i + 1].StartsWith("<br", StringComparison.OrdinalIgnoreCase)) parts[i + 1] = "";
                continue;
            }
            parts[i] = Place().Replace(parts[i], m => values.TryGetValue(m.Groups[1].Value, out var value)
                ? WebUtility.HtmlEncode(value).Replace("\r", "").Replace("\n", "<br>") : m.Value);
        }
        return string.Concat(parts);
    }
}
