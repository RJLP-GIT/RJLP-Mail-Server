using System.Text;
using RJLP.MailServer.Mail;

namespace RJLP.MailServer.Sieve;

/// <summary>
/// Writes a mailbox's rules as a Sieve script (RFC 5228) and reads one back. Rules are what is stored, so only
/// the part of Sieve that a rule can express is accepted; anything else is refused and named.
/// </summary>
public static class SieveScript
{
    /// <summary>The extensions a script may require.</summary>
    public const string Extensions = "fileinto copy body imap4flags";

    // ---- writing ----

    public static string Write(IEnumerable<MailRule> rules, Func<long, string?> pathOf)
    {
        var script = new StringBuilder("require [\"fileinto\", \"copy\", \"body\", \"imap4flags\"];\r\n");
        static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        static string Test(RuleTest t) => t.Field switch
        {
            "from" => $"header :contains \"from\" {Quote(t.Contains ?? "")}",
            "to" => $"header :contains [\"to\", \"cc\"] {Quote(t.Contains ?? "")}",
            "subject" => $"header :contains \"subject\" {Quote(t.Contains ?? "")}",
            "body" => $"body :text :contains {Quote(t.Contains ?? "")}",
            _ => string.IsNullOrEmpty(t.Contains) ? "true" : $"header :contains [\"from\", \"to\", \"cc\", \"subject\"] {Quote(t.Contains)}"
        };
        foreach (var rule in rules)
        {
            var tests = rule.Tests.Select(Test).ToList();
            var test = tests.Count == 1 ? tests[0] : $"{(rule.AnyOf ? "anyof" : "allof")} ({string.Join(", ", tests)})";
            if (rule.Disabled) test = $"allof (false, {test})";
            script.Append("\r\n# rule: ").Append(new string((rule.Name ?? "").Where(c => !char.IsControl(c)).ToArray()))
                .Append("\r\nif ").Append(test).Append(" {\r\n");
            void Line(string text) => script.Append("    ").Append(text).Append(";\r\n");
            if (rule.MarkRead) Line("addflag \"\\\\Seen\"");
            if (rule.Flag) Line("addflag \"\\\\Flagged\"");
            if (rule.MoveTo is { } move && !rule.Delete && pathOf(move) is { } to) Line($"fileinto {Quote(to)}");
            if (rule.CopyTo is { } copy && pathOf(copy) is { } also) Line($"fileinto :copy {Quote(also)}");
            var forward = !string.IsNullOrEmpty(rule.ForwardTo);
            if (forward) Line($"redirect {(rule.Delete ? "" : ":copy ")}{Quote(rule.ForwardTo!)}");
            if (rule.Delete && !forward) Line("discard");
            if (rule.Stop) Line("stop");
            script.Append("}\r\n");
        }
        return script.ToString();
    }

    // ---- reading ----

    private sealed record Token(char Kind, string Text, int Line); // w word, t tag, s string, p punctuation, c rule name

    private static List<Token> Tokens(string script)
    {
        var found = new List<Token>();
        var line = 1;
        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            if (c == '\n') line++;
            if (char.IsWhiteSpace(c)) continue;
            if (c == '#')
            {
                var end = script.IndexOf('\n', i);
                if (end < 0) end = script.Length;
                var comment = script[(i + 1)..end].Trim();
                if (comment.StartsWith("rule:", StringComparison.OrdinalIgnoreCase)) found.Add(new('c', comment[5..].Trim(), line));
                i = end - 1;
            }
            else if (c == '/' && i + 1 < script.Length && script[i + 1] == '*')
            {
                var end = script.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw new FormatException($"Line {line}: a comment is not closed.");
                line += script[i..end].Count(x => x == '\n');
                i = end + 1;
            }
            else if (c == '"')
            {
                var text = new StringBuilder();
                for (i++; i < script.Length && script[i] != '"'; i++)
                {
                    if (script[i] == '\\' && i + 1 < script.Length) i++;
                    else if (script[i] == '\n') line++;
                    text.Append(script[i]);
                }
                if (i >= script.Length) throw new FormatException($"Line {line}: a string is not closed.");
                found.Add(new('s', text.ToString(), line));
            }
            else if ("{}()[];,".Contains(c)) found.Add(new('p', c.ToString(), line));
            else if (c == ':' || char.IsAsciiLetter(c))
            {
                var start = i;
                while (i + 1 < script.Length && (char.IsAsciiLetterOrDigit(script[i + 1]) || script[i + 1] == '_')) i++;
                var word = script[start..(i + 1)].ToLowerInvariant();
                found.Add(new(c == ':' ? 't' : 'w', word, line));
            }
            else throw new FormatException($"Line {line}: \"{c}\" is not supported here.");
        }
        return found;
    }

    private sealed class Reader(List<Token> tokens)
    {
        private int _at;
        public bool Done => _at >= tokens.Count;
        public Token Peek => Done ? new Token('p', "", tokens.Count > 0 ? tokens[^1].Line : 1) : tokens[_at];
        public Token Next() { var t = Peek; _at++; return t; }
        public bool Is(char kind, string text) => !Done && Peek.Kind == kind && Peek.Text == text;
        public bool Take(char kind, string text) { if (!Is(kind, text)) return false; _at++; return true; }
        public FormatException Bad(string what) => new($"Line {Peek.Line}: {what}");
        public void Expect(string punctuation) { if (!Take('p', punctuation)) throw Bad($"\"{punctuation}\" was expected."); }

        public List<string> Strings()
        {
            if (Peek.Kind == 's') return [Next().Text];
            Expect("[");
            var list = new List<string>();
            do
            {
                if (Peek.Kind != 's') throw Bad("a string was expected.");
                list.Add(Next().Text);
            } while (Take('p', ","));
            Expect("]");
            return list;
        }

        public string One()
        {
            var list = Strings();
            return list.Count == 1 ? list[0] : throw Bad("one value was expected.");
        }
    }

    private sealed class Condition
    {
        public List<RuleTest> Tests = [];
        public bool AnyOf, Disabled;
    }

    // One test, which with several values to look for becomes several that any one of satisfies.
    private static List<RuleTest> Simple(Reader r)
    {
        var name = r.Next();
        if (name is { Kind: 'w', Text: "true" }) return [new RuleTest("any", "")];
        if (name.Kind != 'w' || name.Text is not ("header" or "address" or "body"))
            throw new FormatException($"Line {name.Line}: the test \"{name.Text}\" is not supported. Use header, address, body, allof or anyof.");
        var contains = false;
        while (r.Peek.Kind == 't')
        {
            var tag = r.Next().Text;
            if (tag == ":contains") contains = true;
            else if (tag == ":comparator") r.One();
            else if (tag is not (":text" or ":all")) throw r.Bad($"\"{tag}\" is not supported; rules look for text with :contains.");
        }
        if (!contains) throw r.Bad("rules look for text with :contains.");
        var field = "body";
        if (name.Text != "body")
        {
            var headers = r.Strings().Select(h => h.ToLowerInvariant()).Distinct().Order().ToList();
            field = string.Join(',', headers) switch
            {
                "from" => "from", "to" or "cc" or "cc,to" => "to", "subject" => "subject", "cc,from,subject,to" => "any",
                _ => throw r.Bad("only from, to, cc and subject can be looked at.")
            };
        }
        return r.Strings().Select(value => new RuleTest(field, value)).ToList();
    }

    private static Condition ReadCondition(Reader r)
    {
        var result = new Condition();
        if (r.Is('w', "allof") || r.Is('w', "anyof"))
        {
            var any = r.Next().Text == "anyof";
            r.Expect("(");
            do
            {
                if (!any && r.Take('w', "false")) result.Disabled = true;
                else if (!any && (r.Is('w', "allof") || r.Is('w', "anyof")))
                {
                    var inner = ReadCondition(r);
                    if (result.Tests.Count > 0) throw r.Bad("allof and anyof cannot be mixed in one rule.");
                    result.Tests = inner.Tests;
                    result.AnyOf = inner.AnyOf;
                }
                else
                {
                    var tests = Simple(r);
                    if (tests.Count > 1 && !any) throw r.Bad("several values in one test need anyof on their own.");
                    if (result.AnyOf && !any) throw r.Bad("allof and anyof cannot be mixed in one rule.");
                    result.Tests.AddRange(tests);
                }
            } while (r.Take('p', ","));
            r.Expect(")");
            result.AnyOf |= any;
        }
        else
        {
            result.Tests = Simple(r);
            result.AnyOf = result.Tests.Count > 1;
        }
        return result.Tests.Count > 0 ? result : throw r.Bad("a rule needs something to look for.");
    }

    public static List<MailRule> Read(string script, Func<string, long?> folderOf)
    {
        var r = new Reader(Tokens(script));
        var rules = new List<MailRule>();
        while (r.Take('w', "require"))
        {
            var unknown = r.Strings().FirstOrDefault(e => !Extensions.Split(' ').Contains(e));
            if (unknown is not null) throw r.Bad($"the extension \"{unknown}\" is not supported.");
            r.Expect(";");
        }
        while (!r.Done)
        {
            var name = r.Peek.Kind == 'c' ? r.Next().Text : "";
            while (r.Peek.Kind == 'c') name = r.Next().Text;
            if (r.Done) break;
            if (!r.Take('w', "if")) throw r.Bad("only \"if\" rules are supported, without elsif or else.");
            var condition = ReadCondition(r);
            r.Expect("{");
            long? move = null, copy = null;
            string? forward = null;
            bool read = false, flag = false, delete = false, stop = false, forwardKeeps = false, kept = false;
            while (!r.Take('p', "}"))
            {
                if (r.Peek.Kind == 'c') { r.Next(); continue; }
                var action = r.Next();
                var copies = r.Take('t', ":copy");
                long Folder()
                {
                    var path = r.One();
                    return folderOf(path) ?? throw r.Bad($"there is no folder \"{path}\".");
                }
                switch (action.Text)
                {
                    case "fileinto" when !copies && move is null: move = Folder(); break;
                    case "fileinto" when copy is null: copy = Folder(); break;
                    case "redirect" when forward is null:
                        forward = r.One();
                        forwardKeeps = copies;
                        break;
                    case "discard": delete = true; break;
                    case "keep": kept = true; break;
                    case "stop": stop = true; break;
                    case "addflag" or "setflag":
                        foreach (var value in r.Strings().SelectMany(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                            if (value.Equals("\\Seen", StringComparison.OrdinalIgnoreCase)) read = true;
                            else if (value.Equals("\\Flagged", StringComparison.OrdinalIgnoreCase)) flag = true;
                            else throw r.Bad($"the flag \"{value}\" is not supported.");
                        break;
                    default: throw new FormatException($"Line {action.Line}: \"{action.Text}\" is not supported here.");
                }
                r.Expect(";");
            }
            // Sending on without :copy leaves nothing behind, unless something else keeps the message.
            if (forward is not null && !forwardKeeps && move is null && !kept) delete = true;
            var first = condition.Tests[0];
            rules.Add(new MailRule(name.Length > 0 ? name : $"Rule {rules.Count + 1}", first.Field, first.Contains, move, read, flag,
                delete, forward, stop, rules.Count + 1, condition.Disabled,
                condition.Tests.Count > 1 ? condition.Tests.Skip(1).ToList() : null, condition.AnyOf, copy));
        }
        return rules;
    }
}
