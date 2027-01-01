using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace RJLP.MailServer.Upgrade;

/// <summary>
/// Whether one component can be brought up to date on its own. Version is the newer package there is, or null with
/// Note saying why there is none.
/// </summary>
public sealed record ComponentOffer(string Name, string? Version, string Note);

/// <summary>
/// Brings one library, the SQLite library or the .NET runtime up to date without waiting for a server release.
/// The maker's package is downloaded from nuget.org and checked against its published hash, and its files take the
/// place of the ones installed, in a copy of the installed program. That copy is packed like a release and handed to
/// the upgrade helper, so the same install script puts the old files back if the server does not answer.
/// </summary>
public sealed class ComponentUpdater(ServerOptions options, UpdateService updates, ILogger<ComponentUpdater> log)
{
    private const string SqlitePackage = "SQLite3MC.PCLRaw.lib", Record = "patched-components.txt";
    private static readonly string[] Frameworks = ["net9.0", "net8.0", "net7.0", "net6.0", "netstandard2.1", "netstandard2.0"];
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>How nuget.org is reached.</summary>
    internal HttpClient Http { get; set; } = Client();
    /// <summary>The installed program.</summary>
    internal string ProgramFolder { get; set; } = AppContext.BaseDirectory;
    /// <summary>Reads the version out of a SQLite library file.</summary>
    internal Func<string, string> SqliteVersionOf { get; set; } = NativeVersion;

    private static HttpClient Client()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("rjlp-mail-server");
        return client;
    }

    private static string Rid => UpdateService.Platform;

    // The NuGet packages that hold a component's files, and the version of them in use.
    private static (string[] Packages, Version? Current) Source(Component component, IReadOnlyList<Component> libraries)
    {
        if (component.Kind == "runtime")
            return ([$"Microsoft.NETCore.App.Runtime.{Rid}", $"Microsoft.AspNetCore.App.Runtime.{Rid}"], Parse(component.Version));
        var package = component.Kind == "database" ? SqlitePackage : component.Name;
        var installed = libraries.FirstOrDefault(l => l.Name.Equals(package, StringComparison.OrdinalIgnoreCase));
        return ([package], Parse(installed?.Version));
    }

    private static Version? Parse(string? text) => Version.TryParse(text, out var v) ? v : null;

    /// <summary>What can be done about one component.</summary>
    public async Task<ComponentOffer> OfferAsync(Component component, CancellationToken ct)
    {
        var (packages, current) = Source(component, VulnerabilityService.Libraries());
        if (current is null) return new ComponentOffer(component.Name, null, "This component is not a package that can be replaced on its own.");
        try
        {
            var newest = await NewestAsync(packages, current, sameMinor: component.Kind == "runtime", ct);
            if (newest is not null) return new ComponentOffer(component.Name, newest, $"{packages[0]} {newest} is available.");
            return new ComponentOffer(component.Name, null, component.Kind == "database"
                ? $"No newer build of the encrypted SQLite library ({SqlitePackage} {current}) has been released yet."
                : $"No newer version than {current} has been released yet.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            ct.ThrowIfCancellationRequested();
            return new ComponentOffer(component.Name, null, $"nuget.org could not be asked: {ex.Message}");
        }
    }

    // The newest stable version that every one of the packages has, without leaving the major version.
    private async Task<string?> NewestAsync(string[] packages, Version current, bool sameMinor, CancellationToken ct)
    {
        IEnumerable<string>? common = null;
        foreach (var package in packages)
        {
            using var json = JsonDocument.Parse(await Http.GetStringAsync(
                $"https://api.nuget.org/v3-flatcontainer/{Uri.EscapeDataString(package.ToLowerInvariant())}/index.json", ct));
            var versions = json.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).ToList();
            common = common is null ? versions : common.Intersect(versions);
        }
        return common!.Where(v => Version.TryParse(v, out var n) && n > current && n.Major == current.Major && (!sameMinor || n.Minor == current.Minor))
            .MaxBy(v => Version.Parse(v));
    }

    /// <summary>Downloads the newer package and asks the upgrade helper to put it in place.</summary>
    public async Task<string> ApplyAsync(Component component, CancellationToken ct)
    {
        if (!updates.Available)
            throw new ArgumentException("Updating from here is not set up on this computer. Run the install script once, or install a newer release.");
        if (!await _one.WaitAsync(0, ct)) throw new ArgumentException("Another component is being prepared.");
        var folder = Path.Combine(options.DataDirectory, "upgrade");
        var built = Path.Combine(folder, "component.part");
        try
        {
            var offer = await OfferAsync(component, ct);
            if (offer.Version is not { } version) throw new ArgumentException(offer.Note);
            var libraries = VulnerabilityService.Libraries();
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var packages = Source(component, libraries).Packages;
            foreach (var package in packages)
            {
                var bytes = await DownloadAsync(package, version, ct);
                using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                if (component.Kind != "runtime" && MissingDependency(zip, libraries) is { } missing)
                    throw new ArgumentException($"{package} {version} also needs {missing}. Install a newer server release instead.");
                foreach (var entry in Files(zip))
                {
                    // Only what is already installed is replaced; nothing new is added.
                    if (!File.Exists(Path.Combine(ProgramFolder, entry.Name))) continue;
                    using var content = entry.Open();
                    using var copy = new MemoryStream();
                    await content.CopyToAsync(copy, ct);
                    files[entry.Name] = copy.ToArray();
                }
            }
            if (files.Count == 0) throw new ArgumentException($"{packages[0]} {version} holds none of the installed files.");
            Directory.CreateDirectory(folder);
            if (component.Kind == "database") CheckSqlite(component.Version, files, folder);

            var name = component.Kind == "database" ? SqlitePackage : component.Name;
            await BuildAsync(built, files, component.Kind == "runtime" ? null : (name, version), ct);
            await using (var package = File.OpenRead(built))
            {
                var staged = await updates.StageAsync(package, ct);
                await updates.ApplyAsync(staged.Sha256, ct);
            }
            log.LogWarning("Updating the component {Component} to package version {Version}", component.Name, version);
            return version;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            throw new ArgumentException($"The update could not be prepared: {ex.Message}");
        }
        finally
        {
            if (File.Exists(built)) File.Delete(built);
            _one.Release();
        }
    }

    private async Task<byte[]> DownloadAsync(string package, string version, CancellationToken ct)
    {
        var (id, number) = (Uri.EscapeDataString(package.ToLowerInvariant()), Uri.EscapeDataString(version.ToLowerInvariant()));
        using var registration = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://api.nuget.org/v3/registration5-gz-semver2/{id}/{number}.json", ct));
        var catalog = new Uri(registration.RootElement.GetProperty("catalogEntry").GetString()!);
        if (catalog.Scheme != "https" || catalog.Host != "api.nuget.org") throw new ArgumentException("nuget.org named another place for its hash.");
        using var entry = JsonDocument.Parse(await Http.GetStringAsync(catalog, ct));
        if (entry.RootElement.GetProperty("packageHashAlgorithm").GetString() != "SHA512")
            throw new ArgumentException("nuget.org published no SHA-512 hash for that package.");
        var bytes = await Http.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{id}/{number}/{id}.{number}.nupkg", ct);
        if (Convert.ToBase64String(SHA512.HashData(bytes)) != entry.RootElement.GetProperty("packageHash").GetString())
            throw new ArgumentException($"The download of {package} does not match its published hash.");
        return bytes;
    }

    // The files a package gives a program on this kind of computer.
    internal static IEnumerable<ZipArchiveEntry> Files(ZipArchive zip)
    {
        var entries = zip.Entries.Where(e => e.Name.Length > 0).ToList();
        List<ZipArchiveEntry> Under(string start) => entries.Where(e => e.FullName.StartsWith(start, StringComparison.OrdinalIgnoreCase)).ToList();
        var family = OperatingSystem.IsWindows() ? new[] { "win" } : ["linux", "unix"];
        var managed = family.Prepend(Rid).Select(r => $"runtimes/{r}/lib/").Append("lib/")
            .SelectMany(root => Frameworks.Select(f => Under(root + f + "/"))).FirstOrDefault(found => found.Count > 0) ?? [];
        return Under($"runtimes/{Rid}/native/").Concat(managed);
    }

    // A package this one needs that is not here, or is here in too old a version. Null if all is well.
    internal static string? MissingDependency(ZipArchive zip, IReadOnlyList<Component> libraries)
    {
        if (zip.Entries.FirstOrDefault(e => !e.FullName.Contains('/') && e.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)) is not { } spec)
            return null;
        using var stream = spec.Open();
        var all = XDocument.Load(stream).Descendants().FirstOrDefault(e => e.Name.LocalName == "dependencies");
        if (all is null) return null;
        var groups = all.Elements().Where(e => e.Name.LocalName == "group").ToDictionary(
            g => ((string?)g.Attribute("targetFramework") ?? "").Replace(".NETStandard", "netstandard").ToLowerInvariant(), g => g);
        var chosen = groups.Count == 0 ? all : Frameworks.Where(groups.ContainsKey).Select(f => groups[f]).FirstOrDefault() ?? groups.GetValueOrDefault("");
        foreach (var dependency in chosen?.Elements().Where(e => e.Name.LocalName == "dependency") ?? [])
        {
            var id = (string)dependency.Attribute("id")!;
            var least = ((string?)dependency.Attribute("version") ?? "").Trim('[', '(', ']', ')').Split(',')[0].Trim();
            var installed = libraries.FirstOrDefault(l => l.Name.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (installed is null)
            {
                // These come with the runtime.
                if (new[] { "System.", "Microsoft.Extensions.", "Microsoft.NETCore.", "Microsoft.AspNetCore." }.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                return $"{id} {least}";
            }
            if (Version.TryParse(least, out var need) && Version.TryParse(installed.Version, out var have) && have < need) return $"{id} {least}";
        }
        return null;
    }

    // A newer package need not hold a newer SQLite; the library itself is asked.
    private void CheckSqlite(string current, Dictionary<string, byte[]> files, string folder)
    {
        var native = files.Keys.FirstOrDefault(n => n.Contains("sqlite3mc", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("The package holds no SQLite library.");
        var trial = Path.Combine(folder, "trial-" + native);
        File.WriteAllBytes(trial, files[native]);
        try
        {
            var found = SqliteVersionOf(trial);
            if (Parse(found) is not { } newer || Parse(current) is not { } old || newer <= old)
                throw new ArgumentException($"The newest package still holds SQLite {found}, no newer than the {current} in use.");
        }
        finally { File.Delete(trial); }
    }

    private static string NativeVersion(string file)
    {
        var library = NativeLibrary.Load(file);
        try
        {
            var ask = Marshal.GetDelegateForFunctionPointer<LibVersion>(NativeLibrary.GetExport(library, "sqlite3_libversion"));
            return Marshal.PtrToStringUTF8(ask()) ?? "";
        }
        finally { NativeLibrary.Free(library); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint LibVersion();

    /// <summary>
    /// The version of a library replaced on its own, if the file that was put there is still there. A later release
    /// or reinstall brings its own file, and then what it was built with counts again.
    /// </summary>
    internal static Dictionary<string, string> Patched(string programFolder)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var record = Path.Combine(programFolder, Record);
            if (!File.Exists(record)) return found;
            foreach (var line in File.ReadAllLines(record))
                if (line.Split('|') is [var name, var version, var file, var hash] && File.Exists(Path.Combine(programFolder, file)) &&
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(programFolder, file)))) == hash)
                    found[name] = version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }

    // A release package made of the installed program, with the new files in it.
    internal async Task BuildAsync(string target, Dictionary<string, byte[]> files, (string Name, string Version)? library, CancellationToken ct)
    {
        var root = $"rjlp-mail-server-{UpdateService.Current}-{Rid}";
        var contents = new List<(string Name, Func<Stream> Open, bool Runs)>();
        void Add(string name, byte[] bytes, bool runs = false) => contents.Add(($"{root}/{name}", () => new MemoryStream(bytes), runs));

        var program = Path.GetFullPath(ProgramFolder);
        var data = Path.GetFullPath(options.DataDirectory) + Path.DirectorySeparatorChar;
        var config = options.ConfigFile.Length > 0 ? Path.GetFullPath(options.ConfigFile) : "";
        var walk = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(program, "*", walk))
        {
            var relative = Path.GetRelativePath(program, file).Replace('\\', '/');
            if (file.StartsWith(data, StringComparison.OrdinalIgnoreCase) || file.Equals(config, StringComparison.OrdinalIgnoreCase) ||
                relative == Record || files.ContainsKey(relative)) continue;
            var runs = !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0;
            contents.Add(($"{root}/app/{relative}", () => File.OpenRead(file), runs));
        }
        foreach (var (name, bytes) in files) Add($"app/{name}", bytes);

        // What was replaced before stays recorded, unless this replaces the same library again.
        var record = Path.Combine(program, Record);
        var lines = File.Exists(record) ? File.ReadAllLines(record).Where(l => l.Split('|') is [var n, _, var f, _] &&
            !files.ContainsKey(f) && !n.Equals(library?.Name, StringComparison.OrdinalIgnoreCase)).ToList() : [];
        if (library is { } patched)
            lines.AddRange(files.Select(f => $"{patched.Name}|{patched.Version}|{f.Key}|{Convert.ToHexString(SHA256.HashData(f.Value))}"));
        Add($"app/{Record}", Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));

        // The install script and what it uses, as this release shipped them.
        var assembly = typeof(ComponentUpdater).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var name = resource.Replace('\\', '/');
            if (!name.StartsWith("deploy/", StringComparison.Ordinal) && name != "rjlp-mail-server.example.json") continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync(ct);
            var unix = name.EndsWith(".sh", StringComparison.Ordinal) || name.EndsWith(".service", StringComparison.Ordinal);
            if (unix) text = text.Replace("\r\n", "\n");
            // Windows PowerShell reads a script without a byte order mark in the old code page.
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: name.EndsWith(".ps1", StringComparison.Ordinal));
            Add(name, [.. encoding.GetPreamble(), .. encoding.GetBytes(text)], name.EndsWith(".sh", StringComparison.Ordinal));
        }

        if (OperatingSystem.IsWindows())
        {
            using var zip = ZipFile.Open(target, ZipArchiveMode.Create);
            foreach (var (name, open, _) in contents)
            {
                await using var from = open();
                await using var into = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                await from.CopyToAsync(into, ct);
            }
            return;
        }
        await using var archive = File.Create(target);
        await using var gzip = new GZipStream(archive, CompressionLevel.Fastest);
        await using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, open, runs) in contents)
        {
            await using var from = open();
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            if (runs) mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = from, Mode = mode }, ct);
        }
    }
}
