using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RJLP.MailServer;

namespace MailServerTests;

/// <summary>Reading the official CVE list, with its releases answered from here.</summary>
public sealed class CveListTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cve-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Record(string id, string product, string versions, string state = "PUBLISHED") =>
        "{\"cveMetadata\":{\"cveId\":\"" + id + "\",\"state\":\"" + state + "\"},\"containers\":{\"cna\":{\"title\":\"" + id +
        " title\",\"affected\":[{\"product\":\"" + product + "\",\"versions\":" + versions + "}]," +
        "\"metrics\":[{\"cvssV3_1\":{\"baseSeverity\":\"HIGH\"}}]}}}";

    private static byte[] Zip(params (string Name, byte[] Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
                using (var stream = zip.CreateEntry(name).Open()) stream.Write(content);
        return ms.ToArray();
    }

    private static (string, byte[]) Json(string id, string record) => ($"cves/{id}.json", Encoding.UTF8.GetBytes(record));

    private sealed class Releases : HttpMessageHandler
    {
        public required byte[] All;
        public byte[] Changes = Zip();
        public int AllAsked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
            HttpContent? content = url switch
            {
                "https://api.github.com/repos/CVEProject/cvelistV5/releases/latest" => new StringContent(
                    "{\"assets\":[{\"name\":\"" + today + "_all_CVEs_at_midnight.zip.zip\",\"browser_download_url\":\"https://x/all\"}," +
                    "{\"name\":\"" + today + "_delta_CVEs_at_0100Z.zip\",\"browser_download_url\":\"https://x/delta\"}]}"),
                "https://x/all" => new ByteArrayContent(All),
                "https://x/delta" => new ByteArrayContent(Changes),
                _ when url.Contains("at_end_of_day") => new ByteArrayContent(Zip()),
                _ => null
            };
            if (url == "https://x/all") AllAsked++;
            return Task.FromResult(content is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage { Content = content });
        }
    }

    [Fact]
    public async Task ReadsTheWholeListOnceThenOnlyWhatChanged()
    {
        const string below = "[{\"version\":\"0\",\"lessThan\":\"1.4.5\",\"status\":\"affected\"}]";
        var releases = new Releases
        {
            All = Zip(("cves.zip", Zip(Json("CVE-2030-1", Record("CVE-2030-1", "ClamAV", below)),
                Json("CVE-2030-2", Record("CVE-2030-2", "Something Else", below)),
                Json("CVE-2030-3", Record("CVE-2030-3", "ClamAV", below, "REJECTED")),
                Json("CVE-2030-6", Record("CVE-2030-6", "sqlite3", below)), // another program of that name
                Json("CVE-2030-4", Record("CVE-2030-4", "MimeKit", "[{\"version\":\"< 5.0\",\"status\":\"affected\"}]")))))
        };
        var client = new HttpClient(releases);
        var list = new CveList(_folder, () => client, NullLogger.Instance);
        Component clam = new("ClamAV", "1.4.0", "clamav"), mime = new("MimeKit", "4.0.0", "library");
        List<Component> inUse = [clam, mime];

        await list.SyncAsync(inUse, default);
        Assert.False(list.Incomplete);
        var found = Assert.Single(list.FindingsFor(clam));
        Assert.Equal(("CVE-2030-1", "high"), (found.Id, found.Severity));
        Assert.Equal("1.4.5", found.Fixed);
        Assert.Equal("CVE-2030-4", Assert.Single(list.FindingsFor(mime)).Id);
        Assert.Empty(list.FindingsFor(new("SQLite", "1.0.0", "database")));
        Assert.Empty(list.FindingsFor(mime with { Version = "5.2.0" }));

        // One record is withdrawn and a new one appears; the whole list is not fetched again.
        releases.Changes = Zip(Json("CVE-2030-1", Record("CVE-2030-1", "ClamAV", below, "REJECTED")),
            Json("CVE-2030-5", Record("CVE-2030-5", "ClamAV", "[{\"version\":\"1.4.x\",\"status\":\"affected\"}]")));
        var again = new CveList(_folder, () => client, NullLogger.Instance);
        await again.SyncAsync(inUse, default);
        Assert.Equal("CVE-2030-5", Assert.Single(again.FindingsFor(clam)).Id);
        Assert.Equal(1, releases.AllAsked);

        // A library that was not looked for before means reading it all again.
        Assert.True(again.NeedsAll([.. inUse, new Component("SSH.NET", "1.0.0", "library")]));
    }

    [Fact]
    public async Task TheResultTakesInTheListOnceItHasBeenRead()
    {
        const string below = "[{\"version\":\"0\",\"lessThan\":\"999.0\",\"status\":\"affected\"}]";
        var releases = new Releases { All = Zip(("cves.zip", Zip(Json("CVE-2030-9", Record("CVE-2030-9", "SQLite", below))))) };
        var server = await TestServer.StartAsync();
        try
        {
            var service = server.App.Services.GetRequiredService<VulnerabilityService>();
            service.Http = new HttpClient(releases);
            await service.CheckAsync(default);
            for (var i = 0; i < 300 && service.Reading; i++) await Task.Delay(100);
            Assert.False(service.Reading);
            Assert.Contains(service.Affected(), c => c.Name == "SQLite" && c.Findings.Any(f => f.Id == "CVE-2030-9"));
        }
        finally { await server.DisposeAsync(); }
    }

    [Theory]
    [InlineData("3.0", null, null, "3.40.0", false)]
    [InlineData("0", "3.44.0", null, "3.43.1", true)]
    [InlineData("0", "3.44.0", null, "3.44", false)]
    [InlineData("1.0.0", null, "1.0.6", "1.0.6", true)]
    [InlineData("1.2.x", null, null, "1.2.9", true)]
    [InlineData("1.2.x", null, null, "1.20.0", false)]
    [InlineData(">= 2.0, < 2.5", null, null, "2.4.1", true)]
    [InlineData(">= 2.0, < 2.5", null, null, "2.5.0", false)]
    [InlineData("n/a", null, null, "2.5.0", false)]
    public void JudgesVersions(string version, string? lessThan, string? orEqual, string current, bool affected) => Assert.Equal(affected,
        CveList.Judge(new CveAffected("x", null, [new CveVersion(version, lessThan, orEqual, "affected", "custom")]), CveList.Parse(current)!).Affected);
}
