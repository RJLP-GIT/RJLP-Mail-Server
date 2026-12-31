using System.Text.Json;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>One thing a rule looks for. Field is from, to, subject, body or any.</summary>
public sealed record RuleTest(string Field, string Contains);

/// <summary>
/// One rule a mailbox owner set up. Field and Contains are its first condition and More holds further ones: all
/// must hold, or with AnyOf one is enough.
/// </summary>
public sealed record MailRule(string Name, string Field, string Contains, long? MoveTo = null, bool MarkRead = false, bool Flag = false,
    bool Delete = false, string? ForwardTo = null, bool Stop = false, long Id = 0, bool Disabled = false,
    List<RuleTest>? More = null, bool AnyOf = false, long? CopyTo = null)
{
    /// <summary>Every condition of the rule.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<RuleTest> Tests => (More ?? []).Prepend(new RuleTest(Field, Contains));
}

/// <summary>What the rules decided for one message.</summary>
public sealed record RuleOutcome(long? Folder, bool Read, bool Flagged, List<string> Forward, List<long> Copies);

/// <summary>Server-side rules applied to arriving mail.</summary>
public static class MailRules
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A mailbox's rules, in order.</summary>
    public static List<MailRule> Load(MailStore store, long userId) =>
        store.Rules(userId) is { Length: > 0 } json ? JsonSerializer.Deserialize<List<MailRule>>(json, Json)! : [];

    /// <summary>Checks and stores rules.</summary>
    public static void Save(MailStore store, long userId, List<MailRule> rules)
    {
        if (rules.Count > 50) throw new ArgumentException("At most 50 rules.");
        if (rules.Any(r => r is null)) throw new ArgumentException("A rule is empty.");
        foreach (var rule in rules)
        {
            if ((rule.Name?.Length ?? 0) > 100) throw new ArgumentException("A rule is too long.");
            if (rule.More?.Count > 9) throw new ArgumentException("A rule has at most 10 conditions.");
            foreach (var test in rule.Tests)
            {
                if (test is null || test.Field is not ("from" or "to" or "subject" or "body" or "any"))
                    throw new ArgumentException("Unknown rule condition.");
                if (string.IsNullOrWhiteSpace(test.Contains) && test.Field != "any") throw new ArgumentException("Say what a rule looks for.");
                if ((test.Contains?.Length ?? 0) > 200) throw new ArgumentException("A rule is too long.");
            }
            foreach (var folder in new[] { rule.MoveTo, rule.CopyTo }.OfType<long>())
                if (store.GetFolder(userId, folder) is not { } found || FolderType.KindOf(found.Type) != FolderKind.Mail)
                    throw new ArgumentException("A rule moves or copies to a folder that does not exist.");
            if (!string.IsNullOrEmpty(rule.ForwardTo) &&
                !(MailboxAddress.TryParse(rule.ForwardTo, out var address) && address.Address == rule.ForwardTo && address.Address.Contains('@')))
                throw new ArgumentException("A forwarding address is not valid.");
        }
        store.SetRules(userId, JsonSerializer.Serialize(rules, Json));
    }

    /// <summary>Applies the rules to a message.</summary>
    public static RuleOutcome Apply(MailStore store, long userId, MimeMessage mime)
    {
        long? folder = null;
        var (read, flagged) = (false, false);
        var forward = new List<string>();
        var copies = new List<long>();
        var to = mime.To + ", " + mime.Cc;
        string? body = null; // read only if a rule asks
        bool Holds(RuleTest test) => (test.Field switch
        {
            "from" => mime.From.ToString(), "to" => to, "subject" => mime.Subject ?? "",
            "body" => body ??= BodyText(mime), _ => $"{mime.From} {to} {mime.Subject}"
        }).Contains(test.Contains ?? "", StringComparison.OrdinalIgnoreCase);
        foreach (var rule in Load(store, userId))
        {
            if (rule.Disabled || !(rule.AnyOf ? rule.Tests.Any(Holds) : rule.Tests.All(Holds))) continue;
            if (rule.CopyTo is { } extra && !copies.Contains(extra) && store.GetFolder(userId, extra) is not null) copies.Add(extra);
            if (rule.Delete) folder = store.FolderOfType(userId, FolderType.Deleted).Id; // recoverable, never simply dropped
            else if (rule.MoveTo is { } target && store.GetFolder(userId, target) is not null) folder = target;
            read |= rule.MarkRead;
            flagged |= rule.Flag;
            if (!string.IsNullOrEmpty(rule.ForwardTo)) forward.Add(rule.ForwardTo);
            if (rule.Stop) break;
        }
        return new RuleOutcome(folder, read, flagged, forward, copies);
    }

    // The words of a message: its plain text, or what is left of the formatted text without its markup.
    private static string BodyText(MimeMessage mime) => mime.TextBody ?? System.Net.WebUtility.HtmlDecode(
        System.Text.RegularExpressions.Regex.Replace(mime.HtmlBody ?? "", "<(style|script)[^>]*>.*?</\\1>|<[^>]*>", " ",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1)));
}
