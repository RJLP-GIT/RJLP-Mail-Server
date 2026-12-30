using RJLP.MailServer.Upgrade;
using Microsoft.AspNetCore.Http.Features;

namespace RJLP.MailServer.Admin;

/// <summary>The package to install and the administrator's password.</summary>
public sealed record UpgradeRequest(string? Sha256, string? Password);

/// <summary>Updates and upgrading. Full administrators only.</summary>
public static partial class AdminApi
{
    private static void MapUpgrade(RouteGroupBuilder api)
    {
        api.MapGet("/upgrade", async (bool? check, UpdateService updates, ServerOptions options, CancellationToken ct) =>
        {
            if (check == true) await updates.CheckAsync(force: true, ct);
            var latest = updates.Latest;
            var job = updates.Job();
            return Results.Json(new
            {
                current = UpdateService.Current.ToString(), platform = UpdateService.Platform, available = updates.Available,
                repository = options.Updates.Repository, hasToken = options.Updates.Token.Length > 0, error = updates.CheckError,
                latest = latest is null ? null : new
                {
                    latest.Version, latest.Notes, latest.Page, newer = UpdateService.Newer(latest), downloadable = latest.AssetUrl is not null
                },
                staged = job?.State is "waiting" or "running" ? null : await updates.StagedAsync(ct),
                job
            });
        });

        // The package is the request body itself, too large to hold in memory.
        api.MapPost("/upgrade/upload", async (HttpContext http, UpdateService updates, CancellationToken ct) =>
        {
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 600L * 1024 * 1024;
            var staged = await updates.StageAsync(http.Request.Body, ct);
            Audit(http, $"uploaded the package of version {staged.Version}");
            return Results.Json(staged);
        });

        api.MapPost("/upgrade/download", async (HttpContext http, UpdateService updates, CancellationToken ct) =>
        {
            var staged = await updates.DownloadAsync(ct);
            Audit(http, $"downloaded version {staged.Version}");
            return Results.Json(staged);
        });

        api.MapPost("/upgrade/apply", async (UpgradeRequest request, HttpContext http, AdminSessions sessions, Authenticator auth,
            UpdateService updates, CancellationToken ct) =>
        {
            if (Confirm(http, sessions, auth, request.Password) is { } refused) return refused;
            await updates.ApplyAsync(request.Sha256 ?? "", ct);
            Audit(http, "started an upgrade");
            return Results.Json(Done);
        });
    }
}
