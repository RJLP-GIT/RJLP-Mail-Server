using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Upgrade;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Replacing one component: what is taken from its package, and what is handed to the upgrade helper.</summary>
public sealed class ComponentUpdateTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private UpdateService _updates = null!;
    private ComponentUpdater _updater = null!;
    private string _program = "";
    private byte[] _package = [];
    private string? _publishedHash;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        var services = _server.App.Services;
        _updates = services.GetRequiredService<UpdateService>();
        _updates.StateFolder = Path.Combine(_server.Options.DataDirectory, "upgrade-state");
        Directory.CreateDirectory(_updates.StateFolder);
        File.WriteAllText(Path.Combine(_updates.StateFolder, "helper.txt"), "helper=1");
        _program = Directory.CreateTempSubdirectory("rjlp-program-").FullName;
        foreach (var name in new[] { "rjlp-mail-server.exe", "rjlp-mail-server", "MimeKit.dll", "e_sqlite3mc.dll", "libe_sqlite3mc.so" })
            File.WriteAllText(Path.Combine(_program, name), "old");
        _updater = services.GetRequiredService<ComponentUpdater>();
        _updater.ProgramFolder = _program;
        _updater.Http = new HttpClient(new NuGet(this));
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_program, recursive: true);
    }

    private static byte[] Package(params (string Name, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        return stream.ToArray();
    }

    private sealed class NuGet(ComponentUpdateTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            HttpContent content =
                url.EndsWith("/index.json", StringComparison.Ordinal) ? new StringContent("""{"versions":["1.0.0","99.0.0-beta"]}""".Replace("1.0.0", test.Versions))
                : url.Contains("/registration5") ? new StringContent("""{"catalogEntry":"https://api.nuget.org/v3/catalog0/entry.json"}""")
                : url.EndsWith("/entry.json", StringComparison.Ordinal) ? new StringContent(
                    $$"""{"packageHashAlgorithm":"SHA512","packageHash":"{{test._publishedHash ?? Convert.ToBase64String(SHA512.HashData(test._package))}}"}""")
                : new ByteArrayContent(test._package);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    internal string Versions = "";

    private Component Library()
    {
        var installed = VulnerabilityService.Libraries().Single(c => c.Name == "MimeKit");
        var current = Version.Parse(installed.Version);
        Versions = $"{current.Major}.{current.Minor + 1}.0";
        return installed;
    }

    [Fact]
    public async Task HandsTheHelperTheInstalledProgramWithTheNewFile()
    {
        var component = Library();
        _package = Package(("lib/net8.0/MimeKit.dll", "new"), ("lib/net8.0/NotInstalled.dll", "x"), ("lib/netstandard2.0/MimeKit.dll", "older"));
        Assert.Equal(Versions, (await _updater.OfferAsync(component, default)).Version);
        Assert.Equal(Versions, await _updater.ApplyAsync(component, default));
        Assert.Equal("waiting", _updates.Job()!.State);

        var file = Directory.GetFiles(Path.Combine(_server.Options.DataDirectory, "upgrade"), "package.*").Single();
        var unpacked = Directory.CreateTempSubdirectory("rjlp-unpacked-").FullName;
        try
        {
            if (OperatingSystem.IsWindows()) ZipFile.ExtractToDirectory(file, unpacked);
            else
            {
                await using var gzip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
                await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(gzip, unpacked, overwriteFiles: false);
            }
            var root = Directory.GetDirectories(unpacked).Single();
            var app = Path.Combine(root, "app");
            Assert.Equal("new", File.ReadAllText(Path.Combine(app, "MimeKit.dll")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(app, "e_sqlite3mc.dll")));
            Assert.False(File.Exists(Path.Combine(app, "NotInstalled.dll")));
            Assert.True(File.Exists(Path.Combine(root, "deploy", OperatingSystem.IsWindows() ? "install-windows.ps1" : "install-linux.sh")));
            Assert.True(File.Exists(Path.Combine(root, "deploy", "modules", OperatingSystem.IsWindows() ? "module-helper-windows.ps1" : "module-helper-linux.sh")));
            Assert.Equal(Versions, ComponentUpdater.Patched(app)["MimeKit"]);
            // A reinstall brings its own file, and the record no longer counts.
            File.WriteAllText(Path.Combine(app, "MimeKit.dll"), "shipped");
            Assert.Empty(ComponentUpdater.Patched(app));
        }
        finally { Directory.Delete(unpacked, recursive: true); }
    }

    [Fact]
    public async Task RefusesAWrongHashAMissingDependencyAndAnSqliteThatIsNoNewer()
    {
        var component = Library();
        _package = Package(("lib/net8.0/MimeKit.dll", "new"));
        _publishedHash = Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes("another file")));
        Assert.Contains("hash", (await Assert.ThrowsAsync<ArgumentException>(() => _updater.ApplyAsync(component, default))).Message);

        _publishedHash = null;
        _package = Package(("lib/net8.0/MimeKit.dll", "new"), ("x.nuspec",
            """<package><metadata><dependencies><group targetFramework="net8.0"><dependency id="Some.New.Thing" version="2.0.0" /></group></dependencies></metadata></package>"""));
        Assert.Contains("Some.New.Thing", (await Assert.ThrowsAsync<ArgumentException>(() => _updater.ApplyAsync(component, default))).Message);

        var sqlite = new Component("SQLite", "3.54.1", "database");
        var lib = VulnerabilityService.Libraries().Single(c => c.Name == "SQLite3MC.PCLRaw.lib");
        var current = Version.Parse(lib.Version);
        Versions = lib.Version;
        Assert.Null((await _updater.OfferAsync(sqlite, default)).Version);
        Versions = $"{current.Major}.{current.Minor + 1}.0";
        var native = OperatingSystem.IsWindows() ? "e_sqlite3mc.dll" : "libe_sqlite3mc.so";
        _package = Package(($"runtimes/{UpdateService.Platform}/native/{native}", "new"));
        _updater.SqliteVersionOf = _ => "3.54.1";
        Assert.Contains("3.54.1", (await Assert.ThrowsAsync<ArgumentException>(() => _updater.ApplyAsync(sqlite, default))).Message);
        Assert.Null(_updates.Job());
        _updater.SqliteVersionOf = _ => "3.55.0";
        await _updater.ApplyAsync(sqlite, default);
        Assert.Equal("waiting", _updates.Job()!.State);
    }
}
