using System.IO.Compression;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Mail;
using MimeKit;

namespace MailServerTests;

/// <summary>Reading the DMARC and TLS reports of other providers, and the MTA-STS policy.</summary>
public sealed class MailReportTests
{
    private static byte[] Message(string name, byte[] content)
    {
        var message = new MimeMessage { Subject = "Report" };
        message.Body = new Multipart("mixed")
        {
            new MimePart("application", "octet-stream") { FileName = name, Content = new MimeContent(new MemoryStream(content)), ContentTransferEncoding = ContentEncoding.Base64 }
        };
        var bytes = new MemoryStream();
        message.WriteTo(bytes);
        return bytes.ToArray();
    }

    private static byte[] Gzip(string text)
    {
        var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionMode.Compress)) zip.Write(Encoding.UTF8.GetBytes(text));
        return packed.ToArray();
    }

    private const string Dmarc = """
        <?xml version="1.0"?><feedback><report_metadata><org_name>Big Mail</org_name><date_range><begin>1767000000</begin><end>1767086400</end></date_range></report_metadata>
        <policy_published><domain>example.test</domain></policy_published>
        <record><row><source_ip>198.51.100.4</source_ip><count>7</count><policy_evaluated><disposition>none</disposition><dkim>pass</dkim><spf>fail</spf></policy_evaluated></row></record></feedback>
        """;

    [Fact]
    public void ReadsBothKindsOfReportAndNothingElse()
    {
        var (dmarc, tls) = (new List<DmarcRow>(), new List<TlsRow>());

        MailReports.Read(Message("big.xml.gz", Gzip(Dmarc)), dmarc, tls);
        MailReports.Read(Message("tls.json.gz", Gzip("""
            {"organization-name":"Other","date-range":{"start-datetime":"2026-12-01T00:00:00Z","end-datetime":"2026-12-01T23:59:59Z"},
             "policies":[{"policy":{"policy-type":"sts","policy-domain":"example.test"},"summary":{"total-successful-session-count":12,"total-failure-session-count":2},
             "failure-details":[{"result-type":"certificate-expired","failed-session-count":2}]}]}
            """)), dmarc, tls);
        // Entities of its own are how XML is used to attack a reader.
        MailReports.Read(Message("bad.xml", Encoding.UTF8.GetBytes("<!DOCTYPE feedback [<!ENTITY a \"aaaa\">]><feedback/>")), dmarc, tls);
        MailReports.Read(Message("notes.xml.gz", [1, 2, 3]), dmarc, tls);

        var row = Assert.Single(dmarc);
        Assert.Equal(("Big Mail", "example.test", "198.51.100.4", 7L, true, false), (row.Reporter, row.Domain, row.Source, row.Count, row.Dkim, row.Spf));
        var secure = Assert.Single(tls);
        Assert.Equal((12L, 2L, "certificate-expired"), (secure.Succeeded, secure.Failed, secure.Problems));
    }

    [Fact]
    public void PublishesAPolicyOnlyWhenAsked()
    {
        var options = new ServerOptions { Hostname = "mail.example.test" };
        Assert.Null(MtaSts.Policy(options));
        options.Smtp.MtaSts = "testing";
        var testing = MtaSts.Policy(options)!;
        Assert.Contains("mode: testing\r\nmx: mail.example.test\r\n", testing);
        options.Smtp.MtaSts = "enforce";
        Assert.NotEqual(MtaSts.Id(testing), MtaSts.Id(MtaSts.Policy(options)!));
    }
}
