using System.Globalization;
using System.Text.Json;
using RJLP.MailServer.Mail;

namespace RJLP.MailServer.Admin;

/// <summary>A message to try on the spam filter, or to teach it with; base64, as in an .eml file.</summary>
public sealed record SampleEdit(string? Data, string? Kind);

/// <summary>Looking after the scanner modules: their services, and what they can be asked over the network.</summary>
/// <summary>The component to update and the administrator's password.</summary>
public sealed record ComponentUpdate(string? Name, string? Password);

/// <summary>Findings to set aside, or with Undo to bring back. No ids means all of the component's.</summary>
public sealed record AcknowledgeEdit(string? Name, string[]? Ids, bool Undo = false);

public static partial class AdminApi
{
    private static readonly HttpClient ModuleHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static void MapModules(RouteGroupBuilder api)
    {
        api.MapGet("/modules", async (ModuleControl control, Antivirus antivirus, ServerOptions options, CancellationToken ct) =>
        {
            await control.RefreshAsync(ct);
            var clamVersion = Task.Run(antivirus.Version, ct);
            var spamVersion = SpamVersionAsync(options, ct);
            return Results.Json(new
            {
                helper = control.Available,
                job = control.Job(),
                clamav = new
                {
                    enabled = options.Antivirus.Enabled, address = $"{options.Antivirus.Host}:{options.Antivirus.Port}",
                    version = await clamVersion, state = control.State("clamav")
                },
                spamscanner = new
                {
                    enabled = options.Filtering.SpamScannerUrl.Length > 0, address = options.Filtering.SpamScannerUrl,
                    version = await spamVersion, state = control.State("spamscanner"), canLearn = control.SpamToken() is not null
                }
            });
        });

        // The newest releases, asked of GitHub only when the administrator wants to know.
        api.MapGet("/modules/latest", async (VulnerabilityService vulnerabilities, CancellationToken ct) => Results.Json(new
        {
            clamav = await vulnerabilities.LatestAsync("clamav", ct),
            spamscanner = await vulnerabilities.LatestAsync("spamscanner", ct)
        }));

        api.MapGet("/vulnerabilities", (VulnerabilityService vulnerabilities, ModuleControl control) =>
            Results.Json(new
            {
                settings = vulnerabilities.Settings, report = vulnerabilities.Report, helper = control.Available,
                acknowledged = vulnerabilities.Acknowledged,
                cve = new { status = vulnerabilities.Cve.Status, busy = vulnerabilities.Reading || vulnerabilities.Cve.Busy, incomplete = vulnerabilities.Cve.Incomplete }
            }));

        api.MapPut("/vulnerabilities", (VulnerabilitySettings settings, HttpContext http, VulnerabilityService vulnerabilities) =>
        {
            if (settings.Patch is not ("security" or "all" or "off")) return Fail("Unknown choice.");
            vulnerabilities.Save(settings);
            Audit(http, $"set vulnerability checking to {(settings.Check ? "daily" : "manual")}, module updates to {settings.Patch}, the CVE list {(settings.CveOrg ? "on" : "off")}");
            return Results.Json(Done);
        });

        api.MapPost("/vulnerabilities/check", async (VulnerabilityService vulnerabilities, CancellationToken ct) =>
            Results.Json(await vulnerabilities.CheckAsync(ct)));

        api.MapPost("/vulnerabilities/acknowledge", (AcknowledgeEdit request, HttpContext http, AdminSessions sessions,
            VulnerabilityService vulnerabilities) =>
        {
            var who = sessions.Find(http.Request.Cookies[Cookie]) ?? "a token";
            var changed = vulnerabilities.Acknowledge(request.Name ?? "", request.Ids, who, request.Undo);
            if (changed == 0) return Fail("There was nothing to change. Check again.");
            Audit(http, $"{(request.Undo ? "withdrew the acknowledgement of" : "acknowledged")} " +
                        $"{(request.Ids is { Length: 1 } one ? one[0] : $"{changed} findings")} in {request.Name}");
            return Results.Json(Done);
        });

        // Which of the affected parts of the server itself have a newer package that can be put in place.
        api.MapGet("/vulnerabilities/updates", async (VulnerabilityService vulnerabilities, Upgrade.ComponentUpdater updater,
            Upgrade.UpdateService updates, CancellationToken ct) =>
        {
            var offers = new List<Upgrade.ComponentOffer>();
            foreach (var c in vulnerabilities.Affected().Where(c => c.Kind is "library" or "database" or "runtime"))
                offers.Add(await updater.OfferAsync(new Component(c.Name, c.Version, c.Kind), ct));
            return Results.Json(new { available = updates.Available, job = updates.Job(), offers });
        });

        api.MapPost("/vulnerabilities/update", async (ComponentUpdate request, HttpContext http, AdminSessions sessions, Authenticator auth,
            VulnerabilityService vulnerabilities, Upgrade.ComponentUpdater updater, CancellationToken ct) =>
        {
            if (Confirm(http, sessions, auth, request.Password) is { } refused) return refused;
            if (vulnerabilities.Affected().FirstOrDefault(c => c.Name == request.Name) is not { } c)
                return Fail("No known vulnerability is listed for that component. Check again.");
            var version = await updater.ApplyAsync(new Component(c.Name, c.Version, c.Kind), ct);
            Audit(http, $"started an update of {c.Name} to package version {version}");
            return Results.Json(Done);
        });

        // What clamd says about itself and its queue.
        api.MapGet("/modules/clamav/stats", async (Antivirus antivirus, CancellationToken ct) =>
            await Task.Run(() => antivirus.Command("STATS"), ct) is { } stats ? Results.Json(new { stats })
                : Fail("The scanner did not answer."));

        api.MapPost("/modules/clamav/reload", async (HttpContext http, Antivirus antivirus, CancellationToken ct) =>
        {
            var reply = await Task.Run(() => antivirus.Command("RELOAD"), ct);
            Audit(http, "asked the virus scanner to read its signatures again");
            return reply == "RELOADING" ? Results.Json(Done) : Fail(reply is null ? "The scanner did not answer." : $"The scanner answered: {reply}");
        });

        api.MapPost("/modules/spamscanner/scan", async (SampleEdit sample, HttpContext http, ModuleControl control,
            ServerOptions options, CancellationToken ct) =>
        {
            if (options.Filtering.SpamScannerUrl.Length == 0) return Fail("Switch spam filtering on first.");
            if (Bytes(sample.Data) is not { } raw) return Fail("Choose or paste a message.");
            Audit(http, "tried a message on the spam filter");
            try
            {
                using var request = control.SpamRequest("/scan?verbose=1", raw);
                using var response = await ModuleHttp.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) return Fail($"Spam Scanner answered with {(int)response.StatusCode}.");
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = json.RootElement;
                var judged = InboundFilter.Judge(root, options.Filtering);
                return Results.Json(new
                {
                    score = judged.Score, threshold = judged.Threshold, junk = judged.Junk, language = judged.WrongLanguage,
                    tests = root.GetProperty("tests").EnumerateArray().Select(t => new
                    {
                        name = t.GetProperty("name").GetString(), score = t.GetProperty("score").GetDouble(),
                        description = t.TryGetProperty("description", out var d) ? d.GetString() : ""
                    }).Concat(judged.WrongLanguage is null ? [] : [new
                    {
                        name = (string?)InboundFilter.LanguageTest, score = 3.0, description = (string?)$"Written in {judged.WrongLanguage}"
                    }]).ToList()
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException
                                           or InvalidOperationException or FormatException or UriFormatException)
            {
                ct.ThrowIfCancellationRequested();
                return Fail($"Spam Scanner could not be used: {ex.Message}");
            }
        });

        api.MapPost("/modules/spamscanner/learn", async (SampleEdit sample, HttpContext http, ModuleControl control,
            CancellationToken ct) =>
        {
            if (sample.Kind is not ("spam" or "ham")) return Fail("Say whether it is spam.");
            if (control.SpamToken() is null) return Fail("Learning needs the Spam Scanner module installed or updated by this version.");
            if (Bytes(sample.Data) is not { } raw) return Fail("Choose or paste a message.");
            try
            {
                using var request = control.SpamRequest($"/learn/{sample.Kind}", raw);
                using var response = await ModuleHttp.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) return Fail($"Spam Scanner answered with {(int)response.StatusCode}.");
                Audit(http, $"taught the spam filter a {(sample.Kind == "spam" ? "spam" : "good")} message");
                return Results.Json(Done);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
            {
                ct.ThrowIfCancellationRequested();
                return Fail($"Spam Scanner could not be used: {ex.Message}");
            }
        });

        // Switching use of a module on or off needs no helper and takes effect at once; the rest is the helper's.
        api.MapPost("/modules/{module}/{action}", (string module, string action, HttpContext http, ModuleControl control,
            ServerOptions options, ILogger<ModuleControl> log) =>
        {
            if (module is not ("clamav" or "spamscanner")) return Fail("No such module.", 404);
            if (action is "enable" or "disable")
            {
                if (!File.Exists(options.ConfigFile)) return Fail("There is no settings file to change.");
                Use(options, module, action == "enable");
                Audit(http, $"{action}d the {module} module");
                return Results.Json(Done);
            }
            if (action == "status" || !ModuleControl.Actions.Contains(action)) return Fail("Unknown action.", 404);
            if (!control.Available) return Fail("The module helper is not set up on this computer. Run the install script again.");
            if (control.Request(module, action) is not { } id) return Fail("Another module job is still running.", 409);
            Audit(http, $"asked to {action} the {module} module");
            // Mail stops going to a scanner before it goes, and starts once a new one is there.
            if (action == "remove" && File.Exists(options.ConfigFile)) Use(options, module, false);
            if (action == "install") _ = UseWhenDoneAsync(control, options, module, id, log);
            return Results.Json(Done);
        });
    }

    // Changes the running settings and the file together.
    private static void Use(ServerOptions options, string module, bool enabled)
    {
        Modules.Set(options.ConfigFile, module, enabled);
        if (module == "spamscanner") options.Filtering.SpamScannerUrl = enabled ? "http://127.0.0.1:7832" : "";
        else
        {
            if (enabled) (options.Antivirus.Host, options.Antivirus.Port) = ("127.0.0.1", 3310);
            options.Antivirus.Enabled = enabled;
        }
    }

    private static async Task UseWhenDoneAsync(ModuleControl control, ServerOptions options, string module, string id, ILogger log)
    {
        try
        {
            for (var waited = 0; waited < 50 * 60; waited += 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                if (control.Job() is not { } job || job.Id != id || job.State == "failed") return;
                if (job.State != "ok") continue;
                if (File.Exists(options.ConfigFile)) Use(options, module, true);
                log.LogInformation("The {Module} module was installed and is now in use", module);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogWarning("The {Module} module was installed but could not be switched on: {Error}", module, ex.Message);
        }
    }

    // A list from the settings form without blanks; null when there is nothing in it.
    private static List<string>? Tidy(List<string>? entries) =>
        entries?.Select(e => e.Trim()).Where(e => e.Length is > 0 and <= 320).ToList() is { Count: > 0 } kept ? kept : null;

    private static byte[]? Bytes(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }

    private static async Task<string?> SpamVersionAsync(ServerOptions options, CancellationToken ct)
    {
        var url = options.Filtering.SpamScannerUrl.Length > 0 ? options.Filtering.SpamScannerUrl : "http://127.0.0.1:7832";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            using var json = JsonDocument.Parse(await ModuleHttp.GetStringAsync(url.TrimEnd('/') + "/health", limit.Token));
            return json.RootElement.TryGetProperty("version", out var version) ? version.GetString() : "unknown";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
