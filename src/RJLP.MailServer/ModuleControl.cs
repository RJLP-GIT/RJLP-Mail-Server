using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RJLP.MailServer;

/// <summary>What the helper last reported about a module. Installed is "yes", "no" or "external".</summary>
public sealed record ModuleState(string Installed, bool Running, bool? Cloudflare);

/// <summary>The last thing the helper was asked to do. State is waiting, running, ok or failed.</summary>
public sealed record ModuleJob(string Id, string Module, string Action, string State, string Log);

/// <summary>
/// Managing the scanner modules takes administrator rights, which this server does not have. It leaves a request
/// naming a module and one of a fixed set of actions; a small helper, set up by the install script and running
/// with those rights, carries it out and reports back in a folder this server can only read.
/// </summary>
public sealed partial class ModuleControl(ServerOptions options)
{
    /// <summary>What the helper can be asked to do.</summary>
    public static readonly string[] Actions =
        ["status", "start", "stop", "restart", "install", "update", "remove", "signatures", "logs", "cloudflare-on", "cloudflare-off"];

    private static readonly TimeSpan NoAnswer = TimeSpan.FromMinutes(2), TooLong = TimeSpan.FromMinutes(50);
    private readonly Lock _gate = new();

    /// <summary>Where the helper reports. Only administrators can write there.</summary>
    public string StateFolder { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RJLP-Mail-Server-Modules", "Helper", "state")
        : "/var/lib/rjlp-mail-modules";

    private string RequestFile => Path.Combine(options.DataDirectory, "module-requests", "request");
    private string StateFile => Path.Combine(StateFolder, "state.txt");

    /// <summary>Whether the helper has been set up on this computer.</summary>
    public bool Available => File.Exists(StateFile);

    [GeneratedRegex(@"^(?<id>[0-9a-f]{32}) (?<module>clamav|spamscanner) (?<action>[a-z-]+)( (?<state>running|ok|failed))?\s*$")]
    private static partial Regex Line();

    /// <summary>What the helper last saw of a module, or null without a helper.</summary>
    public ModuleState? State(string module)
    {
        if (ReadShared(StateFile) is not { } text) return null;
        var values = text.Split('\n').Select(l => l.Trim().Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
        return new ModuleState(values.GetValueOrDefault($"{module}.installed", "no"), values.GetValueOrDefault($"{module}.running") == "yes",
            values.GetValueOrDefault($"{module}.cloudflare") is { } asks ? asks == "yes" : null);
    }

    /// <summary>The job waiting or last run, leaving aside mere requests for the state.</summary>
    public ModuleJob? Job()
    {
        if (ReadShared(RequestFile) is { } request && Line().Match(request) is { Success: true } waiting && waiting.Groups["action"].Value != "status")
        {
            var old = DateTime.UtcNow - File.GetLastWriteTimeUtc(RequestFile) > NoAnswer;
            return new ModuleJob(waiting.Groups["id"].Value, waiting.Groups["module"].Value, waiting.Groups["action"].Value,
                old ? "failed" : "waiting", old ? "The module helper did not take the request. Is it running?" : "");
        }
        var file = Path.Combine(StateFolder, "job.txt");
        if (ReadShared(file) is not { } text || Line().Match(text) is not { Success: true } job) return null;
        var state = job.Groups["state"].Value;
        if (state == "running" && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TooLong) state = "failed";
        var log = ReadShared(Path.Combine(StateFolder, "job.log")) ?? "";
        return new ModuleJob(job.Groups["id"].Value, job.Groups["module"].Value, job.Groups["action"].Value, state,
            log.Length > 20_000 ? log[^20_000..] : log);
    }

    /// <summary>Leaves a request for the helper and returns its identifier, or null if one is still being worked on.</summary>
    public string? Request(string module, string action)
    {
        if (module is not ("clamav" or "spamscanner") || !Actions.Contains(action)) throw new ArgumentException("Unknown module or action.");
        lock (_gate)
        {
            if (Job() is { State: "waiting" or "running" }) return null;
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            Directory.CreateDirectory(Path.GetDirectoryName(RequestFile)!);
            var temporary = RequestFile + ".new";
            File.WriteAllText(temporary, $"{id} {module} {action}\n");
            File.Move(temporary, RequestFile, overwrite: true);
            return id;
        }
    }

    /// <summary>Asks for a fresh look at the services if the last one is old, and waits a moment for it.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!Available || DateTime.UtcNow - File.GetLastWriteTimeUtc(StateFile) < TimeSpan.FromSeconds(5) || File.Exists(RequestFile)) return;
        if (Request("clamav", "status") is null) return;
        for (var i = 0; i < 30 && File.Exists(RequestFile); i++) await Task.Delay(100, ct);
        // The request is taken before the state is written.
        await Task.Delay(300, ct);
    }

    // ---- Spam Scanner's secret ----

    /// <summary>The secret the module script gave Spam Scanner, if it is the one on this computer.</summary>
    public string? SpamToken()
    {
        if (!Uri.TryCreate(options.Filtering.SpamScannerUrl, UriKind.Absolute, out var url) || !url.IsLoopback || url.Port != 7832) return null;
        var token = ReadShared(Path.Combine(StateFolder, "spamscanner.token"))?.Trim();
        return token is { Length: >= 16 and <= 128 } && token.All(char.IsAsciiHexDigit) ? token : null;
    }

    /// <summary>A POST to Spam Scanner, carrying the secret if it asks for one.</summary>
    public HttpRequestMessage SpamRequest(string pathAndQuery, byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, options.Filtering.SpamScannerUrl.TrimEnd('/') + pathAndQuery)
        {
            Content = new ByteArrayContent(body)
        };
        if (SpamToken() is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static readonly HttpClient Teacher = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Teaches Spam Scanner what a webmail user said about a message, without making them wait. Does nothing
    /// if the scanner is not ours to teach or reports are ignored.
    /// </summary>
    public void Report(byte[] raw, bool spam, ILogger log)
    {
        if (options.Filtering.IgnoreJunkReports || SpamToken() is null) return;
        // Not the marks this server added when the message arrived.
        var request = SpamRequest(spam ? "/learn/spam" : "/learn/ham", Mail.InboundFilter.StripClaims(raw, options.Hostname));
        _ = Task.Run(async () =>
        {
            try
            {
                using (request)
                using (var response = await Teacher.SendAsync(request)) response.EnsureSuccessStatusCode();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                log.LogWarning("Spam Scanner could not be taught from a report: {Error}", ex.Message);
            }
        });
    }

    // A file another program may be writing.
    private static string? ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
