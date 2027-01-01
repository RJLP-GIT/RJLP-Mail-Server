using System.Text.Json;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>Who said they know the administration pages are reachable from outside, when, and at which address.</summary>
public sealed record ExposureAck(string Endpoint, string By, DateTime At);

public static partial class AdminApi
{
    private const string ExposureKey = "admin.exposed.ack";

    private static string Endpoint(ServerOptions options) => $"{options.Admin.Address}:{options.Admin.Port}";

    /// <summary>The acknowledgement that covers the present address and port, or null.</summary>
    internal static ExposureAck? ExposureAcknowledged(ServerOptions options, MailStore store) =>
        store.GetMeta(ExposureKey) is { } json && JsonSerializer.Deserialize<ExposureAck>(json) is { } ack &&
        ack.Endpoint == Endpoint(options) ? ack : null;

    private static void MapExposure(RouteGroupBuilder api)
    {
        api.MapPost("/admin/exposure/acknowledge", (HttpContext http, AdminSessions sessions, MailStore store, ServerOptions options) =>
        {
            if (!FirewallRequest.Exposed(options)) return Fail("The administration pages can only be reached from this computer.");
            var who = sessions.Find(http.Request.Cookies[Cookie]) ?? "a token";
            store.SetMeta(ExposureKey, JsonSerializer.Serialize(new ExposureAck(Endpoint(options), who, DateTime.UtcNow)));
            Audit(http, $"acknowledged that the administration pages are reachable from outside ({Endpoint(options)})");
            return Results.Json(Done);
        });

        api.MapGet("/geoip", (GeoIpService geoip) => Results.Json(geoip.Status));
        api.MapPost("/geoip/update", async (HttpContext http, GeoIpService geoip) =>
        {
            await geoip.UpdateAsync(http.RequestAborted);
            Audit(http, "updated the country database");
            return Results.Json(geoip.Status);
        });
    }
}
