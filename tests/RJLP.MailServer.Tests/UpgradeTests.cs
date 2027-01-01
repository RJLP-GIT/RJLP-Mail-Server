using System.IO.Compression;
using RJLP.MailServer.Upgrade;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Taking in release packages, asking the helper to install them, and the health address.</summary>
public sealed class UpgradeTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private UpdateService _updates = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync();
        _updates = _server.App.Services.GetRequiredService<UpdateService>();
        _updates.StateFolder = Path.Combine(_server.Options.DataDirectory, "upgrade-state");
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private static MemoryStream Package(string version, string? extra = null)
    {
        // Built for Windows; the Linux form is a .tar.gz and is covered by the same checks of names.
        var root = $"rjlp-mail-server-{version}-win-x64";
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in new[] { $"{root}/app/rjlp-mail-server.exe", $"{root}/deploy/install-windows.ps1", extra })
                if (name is not null) zip.CreateEntry(name);
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public async Task AsksTheHelperToInstallOnlyASoundNewerPackage()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Assert.ThrowsAsync<ArgumentException>(() => _updates.StageAsync(new MemoryStream([1, 2, 3]), default));
        await Assert.ThrowsAsync<ArgumentException>(() => _updates.StageAsync(Package("9.0.0", "../outside.txt"), default));

        var old = await _updates.StageAsync(Package("0.1.0"), default);
        await Assert.ThrowsAsync<ArgumentException>(() => _updates.ApplyAsync(old.Sha256, default)); // no helper
        Directory.CreateDirectory(_updates.StateFolder);
        File.WriteAllText(Path.Combine(_updates.StateFolder, "helper.txt"), "helper=1");
        await Assert.ThrowsAsync<ArgumentException>(() => _updates.ApplyAsync(old.Sha256, default)); // older

        var staged = await _updates.StageAsync(Package("9.0.0"), default);
        await Assert.ThrowsAsync<ArgumentException>(() => _updates.ApplyAsync(old.Sha256, default)); // not what was looked at
        await _updates.ApplyAsync(staged.Sha256, default);

        Assert.Equal(("waiting", "9.0.0"), (_updates.Job()!.State, _updates.Job()!.Version));
        var request = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "upgrade", "request"));
        Assert.Matches($"^[0-9a-f]{{32}} {staged.Sha256} 9\\.0\\.0\n$", request);
    }

    [Fact]
    public async Task AnswersTheHealthAddressWithoutSignIn()
    {
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        Assert.Equal("ok", await client.GetStringAsync(new Uri(_server.Https, "/healthz")));
    }
}
