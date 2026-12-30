using System.IO.Compression;
using System.Text.Json;
using RJLP.MailServer.Storage;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>
/// TLS reports (RFC 8460): tells domains that ask, once a day, how often mail to them could be encrypted.
/// </summary>
public sealed class TlsReporting(MailStore store, ServerOptions options, DnsLookup dns, Delivery delivery, ILogger<TlsReporting> log)
{
    /// <summary>The header that marks a report, whose own delivery is not counted.</summary>
    public const string Marker = "TLS-Report-Domain";

    /// <summary>Counts one attempt to deliver.</summary>
    public void Record(string domain, string host, IReadOnlyList<byte[]>? tlsa, string result)
    {
        if (!options.Outbound.TlsReports) return;
        var records = tlsa is null ? "" : string.Join('\n', tlsa.Where(r => r.Length > 3)
            .Select(r => $"{r[0]} {r[1]} {r[2]} {Convert.ToHexString(r.AsSpan(3))}"));
        store.CountTls(DateTime.UtcNow.Date, domain.ToLowerInvariant(), host.ToLowerInvariant(), records, result);
    }

    /// <summary>Sends the reports for days that are over.</summary>
    public async Task SendDueAsync(DateTime now, CancellationToken ct)
    {
        foreach (var group in store.TlsCounts(now.Date).GroupBy(c => (c.Day, c.Domain)).ToList())
        {
            var (day, domain) = group.Key;
            var addresses = new List<string>();
            try
            {
                var record = (await dns.TxtAsync("_smtp._tls." + domain, ct)).FirstOrDefault(t => t.StartsWith("v=TLSRPTv1", StringComparison.Ordinal));
                var rua = record?.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("rua=", StringComparison.Ordinal));
                addresses = (rua?[4..].Split(',') ?? []).Select(a => a.Trim())
                    .Where(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)).Select(a => a[7..].Split('!')[0])
                    .Where(a => MailboxAddress.TryParse(a, out var m) && m.Address == a && a.Contains('@')).Take(2).ToList();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { continue; } // asked again later
            // A report is not worth keeping for more than a few days.
            if (options.Outbound.TlsReports && addresses.Count > 0 && day >= now.Date.AddDays(-3))
                foreach (var address in addresses) Send(domain, day, address, group.ToList());
            store.DeleteTlsCounts(day, domain);
        }
    }

    private void Send(string domain, DateTime day, string to, List<TlsCount> counts)
    {
        var us = options.Domains.FirstOrDefault() ?? options.Hostname;
        var id = $"{day:yyyy-MM-dd}.{domain}@{options.Hostname}";
        var report = new Dictionary<string, object>
        {
            ["organization-name"] = options.Hostname,
            ["date-range"] = new Dictionary<string, object>
            {
                ["start-datetime"] = $"{day:yyyy-MM-dd}T00:00:00Z", ["end-datetime"] = $"{day:yyyy-MM-dd}T23:59:59Z"
            },
            ["contact-info"] = "postmaster@" + us,
            ["report-id"] = id,
            ["policies"] = counts.GroupBy(c => (c.Host, c.Records)).Select(g => new Dictionary<string, object>
            {
                ["policy"] = new Dictionary<string, object>
                {
                    ["policy-type"] = g.Key.Records.Length > 0 ? "tlsa" : "no-policy-found",
                    ["policy-string"] = g.Key.Records.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                    ["policy-domain"] = domain,
                    ["mx-host"] = new[] { g.Key.Host }
                },
                ["summary"] = new Dictionary<string, object>
                {
                    ["total-successful-session-count"] = g.Where(c => c.Result.Length == 0).Sum(c => c.Count),
                    ["total-failure-session-count"] = g.Where(c => c.Result.Length > 0).Sum(c => c.Count)
                },
                ["failure-details"] = g.Where(c => c.Result.Length > 0).Select(c => new Dictionary<string, object>
                {
                    ["result-type"] = c.Result, ["receiving-mx-hostname"] = c.Host, ["failed-session-count"] = c.Count
                }).ToArray()
            }).ToArray()
        };
        var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionMode.Compress, leaveOpen: true))
            JsonSerializer.Serialize(gzip, report);
        packed.Position = 0;
        using var message = new MimeMessage { Subject = $"Report Domain: {domain} Submitter: {options.Hostname} Report-ID: <{id}>" };
        message.From.Add(new MailboxAddress("RJLP-Mail Server", "postmaster@" + us));
        message.To.Add(MailboxAddress.Parse(to));
        message.Headers.Add(Marker, domain);
        message.Headers.Add("TLS-Report-Submitter", options.Hostname);
        var multipart = new Multipart("report")
        {
            new TextPart("plain") { Text = $"The TLS report of {options.Hostname} about {domain} for {day:yyyy-MM-dd}.\r\n" },
            new MimePart("application", "tlsrpt+gzip")
            {
                Content = new MimeContent(packed), ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                FileName = $"{options.Hostname}!{domain}!{new DateTimeOffset(day, TimeSpan.Zero).ToUnixTimeSeconds()}.json.gz"
            }
        };
        multipart.ContentType.Parameters["report-type"] = "tlsrpt";
        message.Body = multipart;
        using var raw = new MemoryStream();
        message.WriteCrlf(raw);
        delivery.Route("postmaster@" + us, [to], raw.ToArray(), fromServer: true);
        log.LogInformation("A TLS report about {Domain} was sent to {Address}", domain, to);
    }
}
