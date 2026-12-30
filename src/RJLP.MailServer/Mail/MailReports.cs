using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>What one receiving server saw from one address: DMARC aggregate reports.</summary>
public sealed record DmarcRow(string Reporter, string Domain, DateTime From, DateTime To, string Source, long Count,
    bool Dkim, bool Spf, string Disposition);

/// <summary>How one sender's secure connections went: SMTP TLS reports.</summary>
public sealed record TlsRow(string Reporter, string Domain, DateTime From, DateTime To, long Succeeded, long Failed, string Problems);

/// <summary>
/// Reads the reports other mail providers send back. They come from strangers, so their size is limited and
/// XML may not define entities of its own.
/// </summary>
public static class MailReports
{
    private const int Largest = 20 * 1024 * 1024, MostRows = 5000;

    /// <summary>Adds what any attachment of this message reports.</summary>
    public static void Read(byte[] message, List<DmarcRow> dmarc, List<TlsRow> tls)
    {
        try
        {
            using var mime = MimeMessage.Load(new MemoryStream(message));
            foreach (var part in mime.BodyParts.OfType<MimePart>().Take(20))
            {
                if (dmarc.Count + tls.Count >= MostRows) return;
                var name = (part.FileName ?? "").ToLowerInvariant();
                var type = part.ContentType.MimeType.ToLowerInvariant();
                var zipped = name.EndsWith(".zip") || type is "application/zip" or "application/x-zip-compressed";
                var gzipped = name.EndsWith(".gz") || type is "application/gzip" or "application/x-gzip" or "application/tlsrpt+gzip";
                var plain = name.EndsWith(".xml") || name.EndsWith(".json") || type == "application/tlsrpt+json";
                if (!zipped && !gzipped && !plain || part.Content is null) continue;
                try
                {
                    using var content = new MemoryStream();
                    part.Content.DecodeTo(content);
                    content.Position = 0;
                    if (zipped)
                    {
                        using var zip = new ZipArchive(content, ZipArchiveMode.Read);
                        foreach (var entry in zip.Entries.Take(5))
                        {
                            using var stream = entry.Open();
                            Parse(Bounded(stream), dmarc, tls);
                        }
                    }
                    else if (gzipped)
                    {
                        using var stream = new GZipStream(content, CompressionMode.Decompress);
                        Parse(Bounded(stream), dmarc, tls);
                    }
                    else Parse(Bounded(content), dmarc, tls);
                }
                catch (Exception ex) when (ex is InvalidDataException or XmlException or JsonException or InvalidOperationException
                                               or FormatException or OverflowException or ArgumentException) { /* not a report */ }
            }
        }
        catch (FormatException) { /* not a message */ }
    }

    private static byte[] Bounded(Stream from)
    {
        var result = new MemoryStream();
        var buffer = new byte[81920];
        for (int read; (read = from.Read(buffer)) > 0;)
        {
            if (result.Length + read > Largest) throw new InvalidDataException("Too large");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    private static void Parse(byte[] data, List<DmarcRow> dmarc, List<TlsRow> tls)
    {
        var start = Array.FindIndex(data, b => b is not (0x20 or 0x09 or 0x0D or 0x0A or 0xEF or 0xBB or 0xBF));
        if (start < 0) return;
        if (data[start] == '{') Tls(data.AsMemory(start), tls);
        else Dmarc(data, dmarc);
    }

    private static DateTime Time(string? seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(long.Parse(seconds ?? "0", CultureInfo.InvariantCulture)).UtcDateTime;

    private static void Dmarc(byte[] data, List<DmarcRow> rows)
    {
        using var reader = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(reader).Root;
        if (root?.Name.LocalName != "feedback") return;
        // Some reporters put the elements in a namespace; only the local names matter.
        static XElement? Child(XElement? from, string name) => from?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        static string Text(XElement? from, string name) => Child(from, name)?.Value.Trim() ?? "";
        var about = Child(root, "report_metadata");
        var range = Child(about, "date_range");
        var domain = Text(Child(root, "policy_published"), "domain");
        foreach (var record in root.Elements().Where(e => e.Name.LocalName == "record").Take(MostRows - rows.Count))
        {
            var row = Child(record, "row");
            var verdict = Child(row, "policy_evaluated");
            rows.Add(new DmarcRow(Text(about, "org_name"), domain, Time(Text(range, "begin")), Time(Text(range, "end")),
                Text(row, "source_ip"), long.Parse(Text(row, "count"), CultureInfo.InvariantCulture),
                Text(verdict, "dkim") == "pass", Text(verdict, "spf") == "pass", Text(verdict, "disposition")));
        }
    }

    private static void Tls(ReadOnlyMemory<byte> data, List<TlsRow> rows)
    {
        using var json = JsonDocument.Parse(data);
        var root = json.RootElement;
        if (!root.TryGetProperty("policies", out var policies) || policies.ValueKind != JsonValueKind.Array) return;
        var reporter = root.TryGetProperty("organization-name", out var organization) ? organization.GetString() ?? "" : "";
        var range = root.GetProperty("date-range");
        DateTime When(string name) => range.GetProperty(name).GetDateTime().ToUniversalTime();
        foreach (var entry in policies.EnumerateArray().Take(MostRows - rows.Count))
        {
            var summary = entry.GetProperty("summary");
            var problems = entry.TryGetProperty("failure-details", out var details) && details.ValueKind == JsonValueKind.Array
                ? string.Join(", ", details.EnumerateArray().Take(20)
                    .Select(d => d.TryGetProperty("result-type", out var type) ? type.GetString() : null).OfType<string>().Distinct())
                : "";
            rows.Add(new TlsRow(reporter, entry.GetProperty("policy").GetProperty("policy-domain").GetString() ?? "",
                When("start-datetime"), When("end-datetime"), summary.GetProperty("total-successful-session-count").GetInt64(),
                summary.GetProperty("total-failure-session-count").GetInt64(), problems));
        }
    }
}
