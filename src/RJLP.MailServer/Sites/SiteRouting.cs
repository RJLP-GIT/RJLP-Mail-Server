using System.Text;
using Microsoft.AspNetCore.Connections.Features;
using RJLP.MailServer.Admin;

namespace RJLP.MailServer.Sites;

/// <summary>Gives each web request the services of the site it is for, so that the pages need not know about sites.</summary>
internal static class SiteRouting
{
    /// <summary>The super administrator's chosen site, on the administration port.</summary>
    public const string ChosenCookie = "__Host-rjlp-mail-site";

    public static async Task InvokeAsync(HttpContext http, RequestDelegate next, SiteHost sites)
    {
        var site = Choose(http, sites);
        if (site is null || site == sites.Main)
        {
            await next(http);
            return;
        }
        await using var scope = site.Services.CreateAsyncScope();
        var first = http.RequestServices;
        http.RequestServices = scope.ServiceProvider;
        try { await next(http); }
        finally { http.RequestServices = first; }
    }

    private static Site? Choose(HttpContext http, SiteHost sites)
    {
        if (sites.Others.Count == 0) return null;
        var admin = http.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(AdminApi.ConnectionMarker) == true;
        if (admin)
        {
            // The list of sites is always the first site's business.
            if (http.Request.Path.StartsWithSegments("/api/sites")) return null;
            if (sites.Find(http.Request.Cookies[ChosenCookie]) is { } chosen &&
                chosen.Get<AdminSessions>().Find(http.Request.Cookies[AdminApi.Cookie])?.StartsWith(AdminSessions.Super, StringComparison.Ordinal) == true)
                return chosen;
        }
        return sites.ForHost(http.Request.Host.Host) ?? (admin ? null : ByUser(http, sites));
    }

    // A phone set up with the server's first name still reaches its own site, by the address it signs in with.
    private static Site? ByUser(HttpContext http, SiteHost sites)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || header.Length > 2048) return null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var colon = text.IndexOf(':');
            if (colon < 0) return null;
            var user = text[..colon];
            // Domain\user@example.com, as some phones write it.
            return sites.ForAddress(user[(user.LastIndexOf('\\') + 1)..]);
        }
        catch (FormatException) { return null; }
    }
}
