using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MaxMind.Db;

namespace RJLP.MailServer;

/// <summary>What is known of the country database.</summary>
public sealed record GeoIpStatus(bool Present, DateTime? Built, bool Configured, string? Error);

/// <summary>
/// Keeps MaxMind's free GeoLite2 Country database up to date, with the account and licence key the administrator
/// entered. It is downloaded by each server itself and is not part of the packages, as MaxMind's licence asks.
/// </summary>
public sealed class GeoIpService(ServerOptions options, ILogger<GeoIpService> log) : BackgroundService
{
    private const string Download = "https://download.maxmind.com/geoip/databases/GeoLite2-Country/download?suffix=tar.gz";
    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _error;

    /// <summary>How MaxMind is reached.</summary>
    internal HttpClient Http { get; set; } = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Where the downloaded database is kept.</summary>
    public static string DatabaseFile(string dataDirectory) => Path.Combine(dataDirectory, "geoip", "GeoLite2-Country.mmdb");

    // What is saved, which may be newer than what the server started with.
    private SecurityOptions Saved => File.Exists(options.ConfigFile) ? Admin.ConfigFile.ReadRaw(options).Security : options.Security;

    /// <summary>The database as it is now.</summary>
    public GeoIpStatus Status
    {
        get
        {
            var file = DatabaseFile(options.DataDirectory);
            DateTime? built = null;
            var error = _error;
            if (File.Exists(file))
                try { using var reader = new Reader(file, FileAccessMode.Memory); built = reader.Metadata.BuildDate; }
                catch (Exception ex) when (ex is IOException or InvalidDatabaseException) { error ??= ex.Message; }
            var saved = Saved;
            return new GeoIpStatus(built is not null, built, saved.MaxMindAccountId.Length > 0 && saved.MaxMindLicenseKey.Length > 0, error);
        }
    }

    /// <summary>Fetches the database if MaxMind has a newer one. A failure is recorded in the status, not thrown.</summary>
    public async Task UpdateAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        var file = DatabaseFile(options.DataDirectory);
        var archive = file + ".download";
        try
        {
            var saved = Saved;
            if (saved.MaxMindAccountId.Length == 0 || saved.MaxMindLicenseKey.Length == 0) return;
            var sign = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{saved.MaxMindAccountId}:{saved.MaxMindLicenseKey}")));
            // Asking when it was made does not count against the daily download limit.
            using var ask = new HttpRequestMessage(HttpMethod.Head, Download) { Headers = { Authorization = sign } };
            using var answer = await Http.SendAsync(ask, ct);
            Refused(answer);
            var changed = answer.Content.Headers.LastModified?.UtcDateTime;
            if (File.Exists(file) && changed is not null && File.GetLastWriteTimeUtc(file) >= changed)
            {
                _error = null;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var get = new HttpRequestMessage(HttpMethod.Get, Download) { Headers = { Authorization = sign } };
            using var response = await Http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
            Refused(response);
            await using (var to = File.Create(archive))
                await (await response.Content.ReadAsStreamAsync(ct)).CopyToAsync(to, ct);
            await ExtractAsync(archive, file + ".new", ct);
            using (new Reader(file + ".new", FileAccessMode.Memory)) { } // refuse a damaged one
            File.Move(file + ".new", file, overwrite: true);
            if (changed is { } when) File.SetLastWriteTimeUtc(file, when);
            _error = null;
            log.LogInformation("The country database was updated");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidDatabaseException
            or UnauthorizedAccessException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _error = ex.Message;
            log.LogWarning("The country database could not be updated: {Error}", ex.Message);
        }
        finally
        {
            // Deleting in a folder that was never made is an error of its own.
            foreach (var left in new[] { archive, file + ".new" }.Where(File.Exists)) File.Delete(left);
            _one.Release();
        }
    }

    private static void Refused(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new HttpRequestException("MaxMind did not accept the account ID and licence key.");
        response.EnsureSuccessStatusCode();
    }

    // Only the database is taken out of the archive, to a place chosen here.
    private static async Task ExtractAsync(string archive, string to, CancellationToken ct)
    {
        await using var file = File.OpenRead(archive);
        await using var unpacked = new GZipStream(file, CompressionMode.Decompress);
        await using var tar = new TarReader(unpacked);
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            if (entry.DataStream is { } data && entry.Name.EndsWith(".mmdb", StringComparison.OrdinalIgnoreCase))
            {
                await using var output = File.Create(to);
                await data.CopyToAsync(output, ct);
                return;
            }
        throw new InvalidDataException("The download holds no database.");
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (true)
            {
                await UpdateAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromDays(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }
}
