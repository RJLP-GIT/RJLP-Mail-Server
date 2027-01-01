using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RJLP.MailServer;

/// <summary>One line of a record's version list.</summary>
public sealed record CveVersion(string? Version, string? LessThan, string? LessThanOrEqual, string? Status, string? VersionType);

/// <summary>What a record says about one product: which versions it affects.</summary>
public sealed record CveAffected(string Product, string? DefaultStatus, List<CveVersion> Versions);

/// <summary>A published record that names something this server uses.</summary>
public sealed record CveRecord(string Id, string Summary, string Severity, List<CveAffected> Affected);

/// <summary>What has been read so far: the products looked for, the last whole day applied, and what matched.</summary>
public sealed record CveIndex(List<string> Names, DateOnly Through, DateTime Updated, Dictionary<string, CveRecord> Records);

/// <summary>
/// The official CVE list (cve.org), as published at github.com/CVEProject/cvelistV5. It has no search, so the whole
/// list is read once (a download of about 700 MB), keeping only the records that name a product in use; after that
/// only each day's changes are fetched. Nothing about this server is sent anywhere.
/// </summary>
public sealed partial class CveList(string folder, Func<HttpClient> http, ILogger log)
{
    private const string Repository = "https://github.com/CVEProject/cvelistV5/releases/download";
    private const string Latest = "https://api.github.com/repos/CVEProject/cvelistV5/releases/latest";
    private const long RoomNeeded = 3L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim _one = new(1, 1);
    private CveIndex? _index;
    private string? _error;
    private string? _working;

    private string IndexFile => Path.Combine(folder, "index.json");

    private CveIndex? Index => _index ??= Load();

    /// <summary>Whether the list is being fetched now.</summary>
    public bool Busy => _working is not null;

    /// <summary>How far the list has been read, in words, for the administration page.</summary>
    public string Status => _working ?? (_error is not null ? $"The CVE list could not be brought up to date: {_error}" +
        (Index is { } old ? $" Using what was read on {old.Updated:d MMMM yyyy}." : "")
        : Index is { } index ? $"CVE list read up to {index.Updated:d MMMM yyyy, HH:mm} UTC." : "The CVE list has not been read yet.");

    /// <summary>Whether the last attempt failed, or nothing has been read.</summary>
    public bool Incomplete => _error is not null || Index is null;

    private CveIndex? Load()
    {
        try { return File.Exists(IndexFile) ? JsonSerializer.Deserialize<CveIndex>(File.ReadAllBytes(IndexFile)) : null; }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    private void Save(CveIndex index)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(IndexFile + ".new", JsonSerializer.SerializeToUtf8Bytes(index));
        File.Move(IndexFile + ".new", IndexFile, overwrite: true);
        _index = index;
    }

    // ---- what to look for ----

    /// <summary>The product names, in lower case, under which records may speak of a component.</summary>
    internal static IEnumerable<string> NamesOf(Component component)
    {
        switch (component.Kind)
        {
            case "database": return ["sqlite", "sqlite3"];
            case "clamav": return ["clamav"];
            case "spamscanner": return ["spamscanner", "spam scanner"];
            case "runtime":
                var line = string.Join('.', component.Version.Split('.').Take(2));
                return [$".net {line}", $"asp.net core {line}"];
            default:
                var name = component.Name.ToLowerInvariant();
                return name == "bouncycastle.cryptography"
                    ? [name, "bc-c#.net", "bc-c# .net", "bc-csharp", "bouncy castle for .net"] : [name];
        }
    }

    // The modules are looked for whether or not they are installed, so that installing one does not mean reading
    // the whole list again.
    private static List<string> Watched(IEnumerable<Component> inUse) => inUse
        .Concat([new Component("ClamAV", "0", "clamav"), new Component("Spam Scanner", "0", "spamscanner")])
        .SelectMany(NamesOf).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>Whether the whole list has to be read: never read, new products to look for, or left too long.</summary>
    public bool NeedsAll(IReadOnlyCollection<Component> inUse) => Index is not { } index ||
        Watched(inUse).Except(index.Names).Any() || Today.DayNumber - index.Through.DayNumber > 45;

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    // ---- reading ----

    /// <summary>Brings the index up to date. A failure is recorded in <see cref="Status"/>, not thrown.</summary>
    public async Task SyncAsync(IReadOnlyCollection<Component> inUse, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (NeedsAll(inUse)) await ReadAllAsync(Watched(inUse), ct);
            await ReadChangesAsync(ct);
            _error = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _error = ex.Message;
            log.LogWarning("The CVE list could not be read: {Error}", ex.Message);
        }
        finally
        {
            _working = null;
            _one.Release();
        }
    }

    private async Task<(string Name, string Url)> LatestAssetAsync(string containing, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await http().GetStringAsync(Latest, ct));
        foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
            if (asset.GetProperty("name").GetString() is { } name && name.Contains(containing, StringComparison.Ordinal))
                return (name, asset.GetProperty("browser_download_url").GetString()!);
        throw new InvalidDataException($"The newest release of the CVE list has no {containing} file.");
    }

    private async Task<bool> DownloadAsync(string url, string to, CancellationToken ct)
    {
        using var response = await http().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        await using var from = await response.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(to);
        await from.CopyToAsync(file, ct);
        return true;
    }

    private async Task ReadAllAsync(List<string> names, CancellationToken ct)
    {
        _working = "Reading the whole CVE list (about 700 MB to download). This is done once and takes several minutes.";
        Directory.CreateDirectory(folder);
        var work = Path.Combine(folder, "work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        try
        {
            if (new DriveInfo(Path.GetFullPath(work)).AvailableFreeSpace < RoomNeeded)
                throw new IOException("Reading it needs 3 GB of free disk space for a short while.");
            var (name, url) = await LatestAssetAsync("all_CVEs", ct);
            if (!DateOnly.TryParseExact(name.Split('_')[0], "yyyy-MM-dd", out var day)) throw new InvalidDataException($"Unexpected file name {name}.");
            var outer = Path.Combine(work, "all.zip");
            if (!await DownloadAsync(url, outer, ct)) throw new InvalidDataException("The list is not there to download.");
            // The download is an archive holding the archive of records.
            var inner = Path.Combine(work, "cves.zip");
            await Task.Run(() =>
            {
                using var zip = ZipFile.OpenRead(outer);
                var held = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                if (held is null) File.Copy(outer, inner);
                else held.ExtractToFile(inner);
            }, ct);
            File.Delete(outer);
            var records = new Dictionary<string, CveRecord>();
            var wanted = names.ToHashSet(StringComparer.Ordinal);
            await Task.Run(() => Apply(inner, wanted, records, ct), ct);
            // The file of a day holds everything up to the midnight that began it.
            Save(new CveIndex(names, day.AddDays(-1), day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), records));
            log.LogInformation("Read the CVE list: {Count} records name something in use", records.Count);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private async Task ReadChangesAsync(CancellationToken ct)
    {
        if (Index is not { } index) return;
        var records = new Dictionary<string, CveRecord>(index.Records);
        var wanted = index.Names.ToHashSet(StringComparer.Ordinal);
        var through = index.Through;
        var file = Path.Combine(folder, "changes.zip");
        try
        {
            // Whole days first.
            for (var day = through.AddDays(1); day < Today; day = day.AddDays(1))
            {
                var date = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (!await DownloadAsync($"{Repository}/cve_{date}_at_end_of_day/{date}_delta_CVEs_at_end_of_day.zip", file, ct))
                {
                    // Yesterday's may not be out yet; an older one that is missing means starting again.
                    if (Today.DayNumber - day.DayNumber <= 2) break;
                    File.Delete(IndexFile);
                    _index = null;
                    throw new InvalidDataException($"The changes of {date} are no longer published; the whole list will be read again.");
                }
                Apply(file, wanted, records, ct);
                through = day;
            }
            // Then what has changed since midnight, which is published every hour.
            var (_, url) = await LatestAssetAsync("delta_CVEs", ct);
            if (await DownloadAsync(url, file, ct)) Apply(file, wanted, records, ct);
            Save(new CveIndex(index.Names, through, DateTime.UtcNow, records));
        }
        finally { File.Delete(file); }
    }

    // Takes the records of an archive into the index: those naming a wanted product are kept, any other copy of
    // the same record is forgotten (it may have been withdrawn or corrected).
    private static void Apply(string archive, HashSet<string> wanted, Dictionary<string, CveRecord> records, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Name.StartsWith("CVE-", StringComparison.Ordinal) || !entry.Name.EndsWith(".json", StringComparison.Ordinal)) continue;
            var id = entry.Name[..^5];
            records.Remove(id);
            using var stream = entry.Open();
            JsonDocument json;
            try { json = JsonDocument.Parse(stream); }
            catch (JsonException) { continue; } // one damaged record must not stop the rest
            using (json)
                if (Read(id, json.RootElement, wanted) is { } record) records[id] = record;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    // The record as far as it matters here, or null when it is withdrawn or names nothing wanted.
    private static CveRecord? Read(string id, JsonElement root, HashSet<string> wanted)
    {
        if (!root.TryGetProperty("cveMetadata", out var meta) || Text(meta, "state") != "PUBLISHED" ||
            !root.TryGetProperty("containers", out var containers) || !containers.TryGetProperty("cna", out var cna)) return null;
        // The issuer's own account, and what others (such as CISA) have added to it.
        var parts = Items(containers, "adp").Prepend(cna).ToList();
        var affected = new List<CveAffected>();
        foreach (var item in parts.SelectMany(p => Items(p, "affected")))
        {
            var collection = Text(item, "collectionURL");
            var name = new[] { Text(item, "packageName"), Text(item, "product") }
                .Select(n => n?.Trim().ToLowerInvariant()).FirstOrDefault(n => n is not null && wanted.Contains(n));
            // A package of the same name in another language's collection is a different thing.
            if (name is null || collection is not null && !collection.Contains("nuget", StringComparison.OrdinalIgnoreCase) &&
                name is not ("sqlite" or "sqlite3" or "clamav" or "spamscanner" or "spam scanner")) continue;
            // "sqlite3" is also a package for Node.js and others; only the SQLite project's own product counts.
            if (name == "sqlite3" && Text(item, "vendor")?.Contains("sqlite", StringComparison.OrdinalIgnoreCase) != true) continue;
            affected.Add(new CveAffected(name, Text(item, "defaultStatus"), Items(item, "versions").Select(v =>
                new CveVersion(Text(v, "version"), Text(v, "lessThan"), Text(v, "lessThanOrEqual"), Text(v, "status"), Text(v, "versionType"))).ToList()));
        }
        if (affected.Count == 0) return null;

        var summary = Text(cna, "title") ?? Items(cna, "descriptions").Select(d => Text(d, "value")).FirstOrDefault() ?? id;
        var severity = parts.SelectMany(p => Items(p, "metrics")).SelectMany(m => m.EnumerateObject())
            .Select(m => Text(m.Value, "baseSeverity")).FirstOrDefault(s => s is not null);
        return new CveRecord(id, summary.Length > 200 ? summary[..200] + "…" : summary, severity?.ToLowerInvariant() ?? "unrated", affected);
    }

    // ---- judging ----

    /// <summary>The records that put this version of a component among the affected.</summary>
    public List<Finding> FindingsFor(Component component)
    {
        if (Index is not { } index || Parse(component.Version) is not { } current) return [];
        var names = NamesOf(component).ToHashSet(StringComparer.Ordinal);
        var found = new List<Finding>();
        foreach (var record in index.Records.Values)
        {
            var hits = record.Affected.Where(a => names.Contains(a.Product)).Select(a => Judge(a, current)).ToList();
            if (!hits.Any(h => h.Affected)) continue;
            found.Add(new Finding(record.Id, record.Summary, record.Severity, $"https://www.cve.org/CVERecord?id={record.Id}",
                hits.Select(h => h.Fixed).Where(f => f is not null).Min() is { } end ? end.ToString(end.Revision == 0 ? 3 : 4) : null));
        }
        return found.OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether a product entry covers a version, and the version that ends the range if one is given.</summary>
    internal static (bool Affected, Version? Fixed) Judge(CveAffected entry, Version current)
    {
        var affected = false;
        Version? end = null;
        var named = false; // whether some line clearly speaks about other versions
        foreach (var line in entry.Versions)
        {
            if (line.VersionType == "git") continue;
            var (matches, until) = Matches(line, current);
            var status = line.Status ?? "unknown";
            if (matches && status == "unaffected") return (false, null);
            if (matches && status == "affected") (affected, end) = (true, until ?? end);
            named |= Parse(line.Version) is not null || Parse(line.LessThan) is not null;
        }
        // "Affected unless said otherwise" counts only when something was said otherwise: a record that names no
        // version at all would mark every release for ever.
        if (!affected && named && entry.DefaultStatus == "affected" && entry.Versions.Any(v => v.Status == "unaffected")) affected = true;
        return (affected, end);
    }

    private static (bool Matches, Version? Until) Matches(CveVersion line, Version current)
    {
        var from = line.Version?.Trim() ?? "";
        // Some issuers write the range into the version itself, such as ">= 2.0, < 2.5".
        if (from.Length > 0 && from[0] is '<' or '>' or '=')
        {
            Version? upper = null;
            foreach (var part in from.Split(','))
            {
                var term = Comparison().Match(part.Trim());
                if (!term.Success || Parse(term.Groups["version"].Value) is not { } limit) return (false, null);
                var order = current.CompareTo(limit);
                var holds = term.Groups["how"].Value switch { "<" => order < 0, "<=" => order <= 0, ">" => order > 0, ">=" => order >= 0, _ => order == 0 };
                if (!holds) return (false, null);
                if (term.Groups["how"].Value == "<") upper = limit;
            }
            return (true, upper);
        }

        var anyStart = from is "" or "0" or "*" or "n/a" or "unspecified";
        var start = anyStart ? null : Parse(from);
        if (line.LessThan is not null || line.LessThanOrEqual is not null)
        {
            if (!anyStart && (start is null || current < start)) return (false, null);
            var bound = (line.LessThan ?? line.LessThanOrEqual)!.Trim();
            if (bound == "*") return (true, null);
            // "1.4.*" as a bound takes in the whole of that line.
            if (bound.EndsWith(".*", StringComparison.Ordinal) && Parse(bound[..^2]) is { } whole)
                return (current < whole || StartsWith(current, bound[..^2]), null);
            if (Parse(bound) is not { } limit) return (false, null);
            return line.LessThan is not null ? (current < limit, limit) : (current <= limit, null);
        }
        if (from.EndsWith(".x", StringComparison.OrdinalIgnoreCase) || from.EndsWith(".*", StringComparison.Ordinal))
            return (StartsWith(current, from[..^2]), null);
        return (start is not null && current == start, null);
    }

    private static bool StartsWith(Version current, string line) =>
        (current.ToString() + ".").StartsWith(line.TrimStart('v', 'V') + ".", StringComparison.Ordinal);

    // Always four parts, so that 3.44 and 3.44.0 are the same version.
    internal static Version? Parse(string? text)
    {
        if (text is null || VersionText().Match(text.Trim()) is not { Success: true } match) return null;
        var parts = match.Groups["numbers"].Value.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToList();
        if (parts.Any(p => p < 0)) return null;
        while (parts.Count < 4) parts.Add(0);
        return new Version(parts[0], parts[1], parts[2], parts[3]);
    }

    [GeneratedRegex(@"^[vV]?(?<numbers>\d+(\.\d+){0,3})([-+][0-9A-Za-z.\-+]*)?$")]
    private static partial Regex VersionText();
    [GeneratedRegex(@"^(?<how><=|>=|<|>|=)\s*(?<version>\S+)$")]
    private static partial Regex Comparison();
}
