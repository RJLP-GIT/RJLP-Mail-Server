using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RJLP.MailServer.Upgrade;

/// <summary>A published release, and the download for this computer if it has one.</summary>
public sealed record Release(string Version, string Notes, string Page, string? Asset, string? AssetUrl, string? SumsUrl);

/// <summary>A package waiting to be installed.</summary>
public sealed record StagedPackage(string Version, string Sha256);

/// <summary>The last upgrade asked for. State is waiting, running, ok or failed.</summary>
public sealed record UpgradeJob(string State, string Version, string Log);

/// <summary>
/// Looks for new releases, takes in a release package and asks the upgrade helper to install it. The helper,
/// set up by the install script, runs with administrator rights and uses the package's own install script, which
/// puts the old version back if the new one does not answer.
/// </summary>
public sealed partial class UpdateService(ServerOptions options, ILogger<UpdateService> log) : BackgroundService
{
    /// <summary>The version running.</summary>
    public static Version Current { get; } = typeof(UpdateService).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    /// <summary>The kind of package this computer takes.</summary>
    public static string Platform { get; } = OperatingSystem.IsWindows() ? "win-x64"
        : RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

    private static string Extension => OperatingSystem.IsWindows() ? ".zip" : ".tar.gz";

    private const long MostBytes = 600L * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private (DateTime At, Release? Release, string? Error) _checked;

    /// <summary>Where the helper reports. Only administrators can write there.</summary>
    public string StateFolder { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RJLP-Mail-Server-Upgrade", "state")
        : "/var/lib/rjlp-mail-upgrade/state";

    /// <summary>Whether the helper has been set up on this computer.</summary>
    public bool Available => File.Exists(Path.Combine(StateFolder, "helper.txt"));

    private string Folder => Path.Combine(options.DataDirectory, "upgrade");
    private string PackageFile => Path.Combine(Folder, "package" + Extension);
    private string RequestFile => Path.Combine(Folder, "request");

    /// <summary>The release last seen, without asking again.</summary>
    public Release? Latest => _checked.Release;
    /// <summary>Why the last look failed, or null.</summary>
    public string? CheckError => _checked.Error;

    // The part of a release's notes that says what changed, without the list of downloads under it.
    internal static string Changes(string notes)
    {
        var end = notes.IndexOf("## Downloads", StringComparison.Ordinal);
        if (end >= 0) notes = notes[..end];
        return notes.Replace("## What changed", "").Trim();
    }

    /// <summary>True for a release newer than what is running.</summary>
    public static bool Newer(Release? release) => release is not null && Version.TryParse(release.Version, out var v) && v > Current;

    /// <summary>Asks GitHub for the newest release, at most every twelve hours unless forced.</summary>
    public async Task<Release?> CheckAsync(bool force, CancellationToken ct)
    {
        if (!force && DateTime.UtcNow - _checked.At < TimeSpan.FromHours(12)) return _checked.Release;
        try
        {
            if (!RepositoryName().IsMatch(options.Updates.Repository)) throw new ArgumentException("Name the repository as owner/name.");
            using var request = Ask($"https://api.github.com/repos/{options.Updates.Repository}/releases/latest", "application/vnd.github+json");
            using var response = await Http.SendAsync(request, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new ArgumentException("No release was found. Check the repository name under Settings; a private one also needs an access token.");
            response.EnsureSuccessStatusCode();
            _checked = (DateTime.UtcNow, Parse(await response.Content.ReadAsStringAsync(ct)), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ArgumentException or KeyNotFoundException)
        {
            if (ct.IsCancellationRequested) throw;
            _checked = (DateTime.UtcNow, _checked.Release, $"Could not check for updates: {ex.Message}");
        }
        return _checked.Release;
    }

    /// <summary>Reads GitHub's description of a release.</summary>
    internal static Release Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var version = root.GetProperty("tag_name").GetString()!.TrimStart('v', 'V');
        var assets = root.GetProperty("assets").EnumerateArray()
            .Select(a => (Name: a.GetProperty("name").GetString()!, Url: a.GetProperty("url").GetString()!)).ToList();
        var mine = assets.FirstOrDefault(a => a.Name.EndsWith($"-{Platform}{Extension}", StringComparison.OrdinalIgnoreCase));
        var notes = Changes(root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "");
        return new Release(version, notes.Length > 8000 ? notes[..8000] : notes, root.GetProperty("html_url").GetString()!,
            mine.Name, mine.Url, assets.FirstOrDefault(a => a.Name == "SHA256SUMS").Url);
    }

    private HttpRequestMessage Ask(string url, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("rjlp-mail-server");
        request.Headers.Accept.ParseAdd(accept);
        // The token goes to GitHub's API only; the redirect to the file store drops it.
        if (options.Updates.Token.Length > 0 && url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Updates.Token);
        return request;
    }

    /// <summary>Downloads the newest release, checks it against its published checksum and keeps it for installing.</summary>
    public async Task<StagedPackage> DownloadAsync(CancellationToken ct)
    {
        var release = await CheckAsync(force: true, ct);
        if (release?.AssetUrl is null) throw new ArgumentException(CheckError ?? "That release has no package for this computer.");
        if (release.SumsUrl is null) throw new ArgumentException("That release has no checksums, so it cannot be verified.");
        try
        {
            using var sumsRequest = Ask(release.SumsUrl, "application/octet-stream");
            using var sumsResponse = await Http.SendAsync(sumsRequest, ct);
            sumsResponse.EnsureSuccessStatusCode();
            var expected = (await sumsResponse.Content.ReadAsStringAsync(ct)).Split('\n')
                .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == release.Asset)?[0];
            using var request = Ask(release.AssetUrl, "application/octet-stream");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var staged = await StageAsync(body, ct);
            if (!staged.Sha256.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(PackageFile);
                throw new ArgumentException("The download does not match its published checksum.");
            }
            return staged;
        }
        catch (HttpRequestException ex) { throw new ArgumentException($"The download failed: {ex.Message}"); }
    }

    /// <summary>Keeps a release package, after checking that it is one for this kind of computer.</summary>
    public async Task<StagedPackage> StageAsync(Stream source, CancellationToken ct)
    {
        if (Job() is { State: "waiting" or "running" }) throw new ArgumentException("An upgrade is already under way.");
        Directory.CreateDirectory(Folder);
        var temporary = PackageFile + ".part";
        try
        {
            await using (var file = File.Create(temporary))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    if (file.Length + read > MostBytes) throw new ArgumentException("That file is too large to be a release package.");
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            var version = Inspect(temporary);
            File.Move(temporary, PackageFile, overwrite: true);
            return new StagedPackage(version, await HashAsync(PackageFile, ct));
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<string> HashAsync(string file, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    /// <summary>The version of a package; throws if it is not a release for this computer.</summary>
    internal static string Inspect(string file)
    {
        var names = new List<string>();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var zip = ZipFile.OpenRead(file);
                names.AddRange(zip.Entries.Take(20_000).Select(e => e.FullName.Replace('\\', '/')));
            }
            else
            {
                using var stream = File.OpenRead(file);
                using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                using var tar = new TarReader(gzip);
                while (names.Count < 20_000 && tar.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                        throw new ArgumentException("A release package holds no links.");
                    names.Add(entry.Name);
                }
            }
        }
        catch (InvalidDataException) { throw new ArgumentException($"That is not a {Extension} release package."); }

        names = names.Select(n => n.StartsWith("./", StringComparison.Ordinal) ? n[2..] : n).Where(n => n.Length > 0).ToList();
        if (names.Any(n => n.StartsWith('/') || n.Contains(':') || n.Split('/').Contains("..")))
            throw new ArgumentException("The package names files outside itself.");
        var root = names.Count > 0 ? names[0].Split('/')[0] : "";
        var match = PackageName().Match(root);
        var (program, script) = OperatingSystem.IsWindows()
            ? ("app/rjlp-mail-server.exe", "deploy/install-windows.ps1") : ("app/rjlp-mail-server", "deploy/install-linux.sh");
        if (!match.Success || match.Groups["rid"].Value != Platform || names.Any(n => n.Split('/')[0] != root) ||
            !names.Contains($"{root}/{program}") || !names.Contains($"{root}/{script}"))
            throw new ArgumentException($"Choose the release package for this computer, rjlp-mail-server-<version>-{Platform}{Extension}.");
        return match.Groups["version"].Value;
    }

    /// <summary>The package taken in and not yet installed.</summary>
    public async Task<StagedPackage?> StagedAsync(CancellationToken ct)
    {
        if (!File.Exists(PackageFile)) return null;
        try { return new StagedPackage(Inspect(PackageFile), await HashAsync(PackageFile, ct)); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return null; }
    }

    /// <summary>Asks the helper to install the package that was taken in.</summary>
    public async Task ApplyAsync(string sha256, CancellationToken ct)
    {
        if (!Available) throw new ArgumentException("Upgrading from here is not set up on this computer. Run the install script of this version once.");
        if (Job() is { State: "waiting" or "running" }) throw new ArgumentException("An upgrade is already under way.");
        var staged = await StagedAsync(ct) ?? throw new ArgumentException("Upload or download a package first.");
        if (!staged.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The package has changed. Look again.");
        if (!Version.TryParse(staged.Version, out var version) || version < Current)
            throw new ArgumentException($"Version {staged.Version} is older than the one running. Going back is not supported from here.");
        var temporary = RequestFile + ".new";
        await File.WriteAllTextAsync(temporary, $"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))} {staged.Sha256} {staged.Version}\n", ct);
        File.Move(temporary, RequestFile, overwrite: true);
        log.LogWarning("Upgrade to version {Version} requested", staged.Version);
    }

    /// <summary>The upgrade waiting or last run.</summary>
    public UpgradeJob? Job()
    {
        if (Read(RequestFile)?.Split(' ') is [_, _, var wanted])
        {
            var old = DateTime.UtcNow - File.GetLastWriteTimeUtc(RequestFile) > TimeSpan.FromMinutes(3);
            return new UpgradeJob(old ? "failed" : "waiting", wanted.Trim(), old ? "The upgrade helper did not take the request. Is it running?" : "");
        }
        var file = Path.Combine(StateFolder, "upgrade.txt");
        if (Read(file)?.Trim().Split(' ') is not [var state, var version] || state is not ("running" or "ok" or "failed")) return null;
        if (state == "running" && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(45)) state = "failed";
        var text = Read(Path.Combine(StateFolder, "upgrade.log")) ?? "";
        return new UpgradeJob(state, version, text.Length > 20_000 ? text[^20_000..] : text);
    }

    private static string? Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Updates.Check) return;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
            do
            {
                if (Newer(await CheckAsync(force: true, stoppingToken))) log.LogInformation("Version {Version} is available", Latest!.Version);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositoryName();
    [GeneratedRegex(@"^rjlp-mail-server-(?<version>\d+\.\d+\.\d+)-(?<rid>win-x64|linux-x64|linux-arm64)$")]
    private static partial Regex PackageName();
}
