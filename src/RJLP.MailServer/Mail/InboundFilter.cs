using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace RJLP.MailServer.Mail;

/// <summary>What to do with a message from another server.</summary>
public sealed record Screening(byte[] Raw, bool Junk, string? Refusal);

/// <summary>Screens mail arriving from other servers: sender checks and, if configured, a spam filter.</summary>
public sealed class InboundFilter(ServerOptions options, SenderChecks checks, ModuleControl modules, ILogger<InboundFilter> log)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Removes headers that only this server may set, so a sender cannot forge a clean bill of health.</summary>
    internal static byte[] StripClaims(byte[] raw, string hostname)
    {
        var text = Encoding.Latin1.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0) return raw;
        var result = new StringBuilder();
        var dropping = false;
        foreach (var line in text[..end].Split("\r\n"))
        {
            if (line.Length == 0 || line[0] is not (' ' or '\t'))
                dropping = line.StartsWith("X-Spam", StringComparison.OrdinalIgnoreCase) ||
                           line.StartsWith("Authentication-Results:", StringComparison.OrdinalIgnoreCase) &&
                           line[23..].TrimStart().StartsWith(hostname, StringComparison.OrdinalIgnoreCase);
            if (!dropping) result.Append(line).Append("\r\n");
        }
        return Encoding.Latin1.GetBytes(result.Append(text[(end + 2)..]).ToString());
    }

    /// <summary>The name given to the score added for an unexpected language.</summary>
    internal const string LanguageTest = "LANGUAGE_NOT_ALLOWED";

    /// <summary>Spam Scanner's answer with our own rules applied. WrongLanguage is the unexpected one, if any.</summary>
    internal static (bool Junk, double Score, double Threshold, string? WrongLanguage) Judge(JsonElement answer, FilteringOptions filtering)
    {
        var score = answer.GetProperty("score").GetDouble();
        var own = filtering.SpamThreshold;
        var threshold = own > 0 ? own : answer.TryGetProperty("threshold", out var t) ? t.GetDouble() : 5;
        string? wrong = null;
        if (filtering.SpamLanguages is { Count: > 0 } expected && answer.TryGetProperty("results", out var results)
            && results.TryGetProperty("language", out var detected) && detected.ValueKind == JsonValueKind.Object
            && detected.TryGetProperty("language", out var code) && code.GetString() is { Length: 2 or 3 } language
            && language != "und" && !expected.Contains(language, StringComparer.OrdinalIgnoreCase))
        {
            wrong = language;
            score += 3;
        }
        var junk = own > 0 ? score >= own : answer.GetProperty("isSpam").GetBoolean() || wrong is not null && score >= threshold;
        return (junk, score, threshold, wrong);
    }

    /// <summary>Whether a sender is on a list of addresses, domains, IP addresses and ranges.</summary>
    internal static bool Listed(List<string>? entries, string sender, IPAddress address)
    {
        if (entries is null) return false;
        var from = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var domain = sender[(sender.LastIndexOf('@') + 1)..];
        return entries.Any(entry =>
        {
            if (entry.Contains('/')) return IPNetwork.TryParse(entry, out var range) && range.Contains(from);
            if (IPAddress.TryParse(entry, out var one)) return one.Equals(from);
            if (entry.IndexOf('@') > 0) return entry.Equals(sender, StringComparison.OrdinalIgnoreCase);
            var wanted = entry.TrimStart('@');
            return domain.Equals(wanted, StringComparison.OrdinalIgnoreCase) || domain.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>Decides how to handle a message. Problems in the filters never lose mail.</summary>
    public async Task<Screening> ScreenAsync(IPAddress address, string helo, string sender, IReadOnlyList<string> recipients, byte[] raw,
        CancellationToken ct)
    {
        var filtering = options.Filtering;
        raw = StripClaims(raw, options.Hostname);
        var junk = false;
        var added = "";
        SenderVerdict? verdict = null;

        if (filtering.SenderChecks != SenderCheckMode.Off)
        {
            try { verdict = await checks.CheckAsync(address, helo, sender, raw, ct); }
            catch (Exception ex) when (ex is FormatException or IOException or ArgumentException or InvalidDataException)
            {
                log.LogWarning("Sender checks failed: {Error}", ex.Message);
            }
            if (verdict is not null)
            {
                added = verdict.Header(options.Hostname);
                if (verdict.Action == DmarcAction.Reject && filtering.SenderChecks == SenderCheckMode.Enforce)
                    return new Screening(raw, false, $"550 5.7.1 Rejected by the DMARC policy of {verdict.FromDomain}");
                junk = verdict.Action != DmarcAction.Deliver;
            }
        }

        var filtered = filtering.SpamScannerUrl.Length > 0 && !Listed(filtering.SpamAllow, sender, address);
        if (filtered && Listed(filtering.SpamBlock, sender, address))
        {
            junk = true;
            added += "X-Spam: Yes\r\nX-Spam-Score: blocked sender\r\n";
        }
        else if (filtered && await AskSpamScannerAsync(address, helo, sender, recipients, raw, ct) is { } verdictOfScanner)
        {
            // Spam goes to Junk and is never refused, so that a wrong guess loses nothing.
            junk = true;
            added += $"X-Spam: Yes\r\nX-Spam-Score: {verdictOfScanner.Score.ToString(CultureInfo.InvariantCulture)} ({verdictOfScanner.Tests})\r\n";
        }

        if (filtering.JunkCountries is { Count: > 0 } && !Listed(filtering.SpamAllow, sender, address) &&
            new SignInRules([], filtering.JunkCountries, options.CountryDatabase).ListedCountry(address) is { } country)
        {
            junk = true;
            added += $"X-Spam: Yes\r\nX-Spam-Score: sent from {country}\r\n";
        }

        return new Screening(added.Length == 0 ? raw : [.. Encoding.ASCII.GetBytes(added), .. raw], junk, null);
    }

    // The score and the names of the tests that fired, if the scanner calls the message spam.
    private async Task<(double Score, string Tests)?> AskSpamScannerAsync(IPAddress address, string helo, string sender,
        IReadOnlyList<string> recipients, byte[] raw, CancellationToken ct)
    {
        try
        {
            var query = $"ip={Uri.EscapeDataString(address.ToString())}&helo={Uri.EscapeDataString(helo)}&from={Uri.EscapeDataString(sender)}" +
                        string.Concat(recipients.Select(r => "&to=" + Uri.EscapeDataString(r)));
            if (options.Filtering.SpamLanguages is { Count: > 0 }) query += "&verbose=1"; // for the language
            using var request = modules.SpamRequest($"/scan?{query}", raw);
            using var response = await Http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var judged = Judge(root, options.Filtering);
            if (!judged.Junk) return null;
            var names = string.Join(", ", root.GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("name").GetString())
                .Concat(judged.WrongLanguage is null ? [] : [LanguageTest]));
            // Only plain characters go into a header.
            return (judged.Score, new string(names.Where(c => c is >= ' ' and < (char)127).ToArray()));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException
                                       or KeyNotFoundException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            log.LogWarning("The spam filter did not answer, so the message was accepted: {Error}", ex.Message);
            return null;
        }
    }
}
