using System.Globalization;
using System.Net;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>An address to unlock.</summary>
public sealed record UnlockRequest(string? Address);
/// <summary>A block or allow rule to add.</summary>
public sealed record BlockEdit(string? Kind, string? Value, bool Allow, string? Note);
/// <summary>A mailbox's own daily recipient limit: 0 follows the server, -1 none.</summary>
public sealed record SendLimitEdit(int Limit);

/// <summary>Administration of alerts, send limits, lockouts, block and allow lists and the message trace.</summary>
public static partial class AdminApi
{
    // Recording what Outlook and the server exchange for one mailbox. Administrators only.
    private static void MapOutlookTrace(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/outlooktrace", (long id, Mapi.MapiTrace trace, ServerOptions options) =>
            Results.Json(new { mapi = options.Mapi.Enabled, state = trace.State(id) }));
        api.MapPost("/users/{id:long}/outlooktrace/{action}", (long id, string action, HttpContext http, MailStore store, Mapi.MapiTrace trace) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (action == "start") trace.Start(id);
            else if (action == "stop") trace.Stop(id);
            else if (action == "delete") trace.Delete(id);
            else return Fail("Unknown action.", 404);
            Audit(http, $"Outlook trace of {user.Email}: {action}");
            return Results.Json(Done);
        });
        api.MapGet("/users/{id:long}/outlooktrace/download", (long id, HttpContext http, MailStore store, Mapi.MapiTrace trace) =>
        {
            if (trace.Read(id) is not { } data) return Fail("Nothing has been recorded.", 404);
            Audit(http, $"downloaded the Outlook trace of {store.GetUser(id)?.Email}");
            return Results.File(data, "text/plain", $"outlook-trace-{DateTime.UtcNow:yyyyMMdd-HHmm}.txt");
        });
    }

    private static void MapGuard(RouteGroupBuilder api)
    {
        api.MapGet("/security", (Authenticator auth, MailStore store) => Results.Json(new
        {
            failures = auth.Failures().Select(f => new { address = f.Address.ToString(), f.Failures, last = f.Last, f.Locked }),
            blocks = store.Blocks(0)
        }));
        api.MapPost("/security/unlock", (UnlockRequest request, HttpContext http, Authenticator auth) =>
        {
            if (!IPAddress.TryParse(request.Address, out var address)) return Fail("Not an IP address.");
            auth.Unlock(address);
            Audit(http, $"unlocked {address}");
            return Results.Json(Done);
        });
        api.MapPost("/security/blocks", (BlockEdit rule, HttpContext http, MailStore store) =>
        {
            // Shutting out the address one is using would be hard to undo from that address.
            if (rule is { Kind: "ip", Allow: false } && IPAddress.IsLoopback(Remote(http)) == false &&
                System.Net.IPNetwork.TryParse(rule.Value ?? "", out var range) && range.Contains(Remote(http)))
                return Fail("That range includes the address you are using now.");
            store.SaveBlock(0, rule.Kind ?? "", rule.Value ?? "", rule.Allow, rule.Note?.Trim() ?? "");
            Audit(http, $"{(rule.Allow ? "allowed" : "blocked")} {rule.Value}");
            return Results.Json(Done);
        });
        api.MapDelete("/security/blocks/{ruleId:long}", (long ruleId, HttpContext http, MailStore store) =>
        {
            store.DeleteBlock(0, ruleId);
            Audit(http, "removed a block or allow rule");
            return Results.Json(Done);
        });

        api.MapGet("/trace", (string? from, string? to, string? attachment, string? has, string? outcome, string? since,
            string? until, string? messageId, string? detail, string? subject, string? ip, string? direction, HttpContext http,
            MailStore store) =>
        {
            string?[] given = [from, to, attachment, has, outcome, since, until, messageId, detail, subject, ip, direction];
            if (given.All(string.IsNullOrWhiteSpace)) return Fail("Say what to look for: fill in at least one filter.");
            if (given.Any(v => v?.Length > 320)) return Fail("A filter is too long.");
            bool Time(string? text, out DateTime? time)
            {
                time = null;
                if (string.IsNullOrWhiteSpace(text)) return true;
                if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
                time = parsed.UtcDateTime;
                return true;
            }
            if (!Time(since, out var first) || !Time(until, out var last)) return Fail("A date is not valid.");
            var query = new TraceQuery(from, to, attachment, has switch { "yes" => true, "no" => false, _ => null },
                outcome, first, last, messageId, detail, subject, ip, direction);
            const int most = 500;
            var found = store.SearchTrace(query, most + 1);
            Audit(http, "searched the message trace");
            return Results.Json(new
            {
                truncated = found.Count > most,
                rows = found.Take(most).Select(t => new
                {
                    time = new DateTime(t.Ticks, DateTimeKind.Utc), t.Sender, t.Recipient, t.MessageId, t.Outcome, t.Detail, t.Files, t.Size, t.Subject, t.Ip, t.Direction
                })
            });
        });

        // The time as this computer has it, and how that compares with the time server.
        object Clock(ClockCheck clock, MailStore store)
        {
            var (now, zone) = (DateTime.UtcNow, TimeZoneInfo.Local);
            return new
            {
                utc = now, zone = zone.Id, zoneName = zone.DisplayName, offsetMinutes = (int)zone.GetUtcOffset(now).TotalMinutes,
                last = clock.Last, problem = clock.Problem, windows = OperatingSystem.IsWindows(), defaultZone = store.DefaultTimeZone()
            };
        }
        api.MapGet("/clock", (ClockCheck clock, MailStore store) => Results.Json(Clock(clock, store)));
        api.MapPost("/clock/check", async (HttpContext http, ClockCheck clock, MailStore store) =>
        {
            await clock.CheckAsync(http.RequestAborted);
            return Results.Json(Clock(clock, store));
        });

        api.MapGet("/alerts", (AlertService alerts) => Results.Json(new { settings = alerts.Settings, current = alerts.Current() }));
        api.MapPut("/alerts", (AlertSettings settings, HttpContext http, AlertService alerts) =>
        {
            var to = settings.To?.Trim() ?? "";
            if (settings.Enabled && !MimeKit.MailboxAddress.TryParse(to, out _)) return Fail("Enter the address to send alerts to.");
            if (settings.CertificateDays is < 0 or > 365 || settings.DiskFreeMb is < 0 or > 10_000_000 || settings.QueueMinutes is < 0 or > 100_000)
                return Fail("A value is out of range.");
            alerts.Save(settings with { To = to });
            Audit(http, "saved alert settings");
            return Results.Json(Done);
        });
        api.MapPost("/alerts/test", (HttpContext http, AlertService alerts) =>
        {
            if (alerts.Settings.To.Length == 0) return Fail("Save an address first.");
            alerts.Send(alerts.Settings.To, "Test alert", "Alerts from your mail server will arrive like this one.");
            Audit(http, "sent a test alert");
            return Results.Json(Done);
        });

        api.MapGet("/antivirus", (Antivirus antivirus, ServerOptions options) => Results.Json(new
        {
            enabled = antivirus.Enabled, address = $"{options.Antivirus.Host}:{options.Antivirus.Port}",
            version = antivirus.Enabled ? antivirus.Version() : null
        }));
        // Sends the standard harmless test file to the scanner, which should report it.
        api.MapPost("/antivirus/test", (HttpContext http, Antivirus antivirus) =>
        {
            if (!antivirus.Enabled) return Fail("Switch virus scanning on, save and restart first.");
            var result = antivirus.Scan(Antivirus.TestFile());
            Audit(http, "tested the virus scanner");
            return result.Outcome == ScanOutcome.Found ? Results.Json(new { found = result.Detail })
                : Fail(result.Outcome == ScanOutcome.Clean ? "The scanner did not recognise the test file. Are its signatures loaded?"
                    : $"The scanner could not be used: {result.Detail}");
        });

        api.MapGet("/users/{id:long}/sendlimit", (long id, MailStore store, ServerOptions options) => Results.Json(new
        {
            limit = store.SendLimit(id), perHour = options.Security.SendLimitPerHour, perDay = options.Security.SendLimitPerDay,
            sentToday = store.SentSince(id, DateTime.UtcNow.AddDays(-1))
        }));
        api.MapPut("/users/{id:long}/sendlimit", (long id, SendLimitEdit edit, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (edit.Limit is < -1 or > 1_000_000) return Fail("Enter a number of recipients, 0 for the server's limit or -1 for none.");
            store.SetSendLimit(id, edit.Limit);
            Audit(http, $"changed the sending limit of {user.Email}");
            return Results.Json(Done);
        });
    }
}
