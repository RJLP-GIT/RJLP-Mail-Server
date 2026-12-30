using System.Globalization;

namespace RJLP.MailServer.Storage;

/// <summary>Attempts to deliver with and without encryption on one day. An empty result is a success.</summary>
public sealed record TlsCount(DateTime Day, string Domain, string Host, string Records, string Result, int Count);

/// <summary>What is counted for TLS reports.</summary>
public sealed partial class MailStore
{
    private void CreateTlsSchema() => _db.Script("""
        CREATE TABLE IF NOT EXISTS tls_counts(day TEXT NOT NULL, domain TEXT NOT NULL, host TEXT NOT NULL,
          records TEXT NOT NULL, result TEXT NOT NULL, count INTEGER NOT NULL, PRIMARY KEY(day, domain, host, records, result));
        """);

    private static string DayText(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public void CountTls(DateTime day, string domain, string host, string records, string result) => _db.Execute(
        "INSERT INTO tls_counts VALUES(?,?,?,?,?,1) ON CONFLICT(day, domain, host, records, result) DO UPDATE SET count=count+1",
        DayText(day), domain, host, records, result);

    /// <summary>What was counted before a day.</summary>
    public List<TlsCount> TlsCounts(DateTime before) => _db.Query(
        "SELECT day, domain, host, records, result, count FROM tls_counts WHERE day<? ORDER BY day, domain",
        r => new TlsCount(DateTime.ParseExact(r.Text(0), "yyyy-MM-dd", CultureInfo.InvariantCulture), r.Text(1), r.Text(2),
            r.Text(3), r.Text(4), r.Int(5)), DayText(before));

    public void DeleteTlsCounts(DateTime day, string domain) =>
        _db.Execute("DELETE FROM tls_counts WHERE day=? AND domain=?", DayText(day), domain);
}
