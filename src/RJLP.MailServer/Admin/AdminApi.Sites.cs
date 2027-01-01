using System.Text.RegularExpressions;
using RJLP.MailServer.Sites;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A new site and its first administrator. ManageOnly locks the super administrator out of its mail for good.</summary>
public sealed record NewSite(string? Name, string? Domain, string? Hostname, string? AdminName, string? AdminPassword, bool ManageOnly);
/// <summary>A site's new name.</summary>
public sealed record SiteName(string? Name);
/// <summary>Whose recovery key to show; empty for the first site.</summary>
public sealed record KeyRequest(string? Id, string? Current);
/// <summary>Which site the super administrator is working in; empty for the first.</summary>
public sealed record SiteChoice(string? Id);

/// <summary>
/// The sites of the server, for the super administrator: a full administrator of the first site. No role's
/// permissions list these calls, so nobody else reaches them.
/// </summary>
public static partial class AdminApi
{
    private static void MapSites(RouteGroupBuilder api)
    {
        static IResult? NotHere(ServerOptions options) => options.IsSite ? Fail("Only the super administrator manages sites.", 403) : null;

        api.MapGet("/sites", (HttpContext http, ServerOptions options, SiteHost sites) => NotHere(options) ?? Results.Json(new
        {
            current = sites.Find(http.Request.Cookies[SiteRouting.ChosenCookie])?.Id ?? "",
            first = new { name = sites.FirstName, domains = sites.Main.Options.Domains, hostname = sites.Main.Options.Hostname },
            sites = sites.Entries().Select(e =>
            {
                var site = sites.Find(e.Id);
                var store = site?.Get<MailStore>();
                return new
                {
                    e.Id, e.Name, e.Domain, e.Hostname, running = site is not null,
                    locked = store is not null && store.PrivacyLocked,
                    mailboxes = store?.Users().Count, admins = store?.Admins().Count
                };
            })
        }));

        api.MapPost("/sites", async (NewSite wanted, HttpContext http, ServerOptions options, SiteHost sites, ILoggerFactory logs) =>
        {
            if (NotHere(options) is { } refused) return refused;
            var name = wanted.Name?.Trim() ?? "";
            var domain = wanted.Domain?.Trim().ToLowerInvariant() ?? "";
            var hostname = wanted.Hostname?.Trim().ToLowerInvariant() ?? "";
            var admin = wanted.AdminName?.Trim().ToLowerInvariant() ?? "";
            if (sites.Problem(name, domain, hostname) is { } problem) return Fail(problem);
            if (admin.Length is 0 or > 64 || admin.Contains(':') || admin.Any(c => char.IsControl(c) || c is '/' or '|'))
                return Fail("Enter a name for the site's administrator.");
            var password = Passwords.Hash(wanted.AdminPassword ?? ""); // refuses a weak one before anything is made
            var site = await sites.CreateAsync(name, domain, hostname, made =>
            {
                var store = made.Get<MailStore>();
                store.SetAdmin(admin, password);
                if (wanted.ManageOnly) store.LockPrivacy();
            }, logs.CreateLogger("Sites"));
            Audit(http, $"created the site {domain}{(wanted.ManageOnly ? " (manage only)" : "")}");
            return Results.Json(new { id = site.Id, recoveryKey = SiteKeys.Recovery(site.Options.DatabaseKey!) });
        });

        api.MapPost("/sites/select", (SiteChoice choice, HttpContext http, ServerOptions options, SiteHost sites) =>
        {
            // Allowed from a chosen site too: it is how to get back.
            if (string.IsNullOrEmpty(choice.Id)) http.Response.Cookies.Delete(SiteRouting.ChosenCookie, new CookieOptions { Secure = true, Path = "/" });
            else if (NotHere(options) is { } refused) return refused;
            else if (sites.Find(choice.Id) is null) return Fail("No such site.", 404);
            else http.Response.Cookies.Append(SiteRouting.ChosenCookie, choice.Id,
                new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Json(Done);
        });

        api.MapPost("/sites/key", (KeyRequest request, HttpContext http, ServerOptions options, SiteHost sites,
            AdminSessions sessions, Authenticator auth) =>
        {
            if (NotHere(options) is { } refused) return refused;
            if (Confirm(http, sessions, auth, request.Current) is { } wrong) return wrong;
            var site = string.IsNullOrEmpty(request.Id) ? sites.Main : sites.Find(request.Id);
            if (site?.Options.DatabaseKey is not { } key) return Fail("No such site.", 404);
            if (!string.IsNullOrEmpty(request.Id) && site.Get<MailStore>().PrivacyLocked)
                return Fail("This site keeps its mail to itself. Its key can be read on the server itself.", 403);
            Audit(http, $"looked at the recovery key of {site.Options.Domains.FirstOrDefault()}");
            return Results.Json(new { recoveryKey = SiteKeys.Recovery(key) });
        });

        api.MapPost("/sites/{id}/name", async (string id, SiteName wanted, HttpContext http, ServerOptions options, SiteHost sites) =>
        {
            if (NotHere(options) is { } refused) return refused;
            var name = wanted.Name?.Trim() ?? "";
            await sites.RenameAsync(id, name);
            Audit(http, $"renamed the site {(id == SiteDatabase.FirstSite ? "that is first" : id)} to {name}");
            return Results.Json(Done);
        });

        // There is deliberately no call that undoes this.
        api.MapPost("/sites/{id}/lock", (string id, Confirmation confirmation, HttpContext http, ServerOptions options, SiteHost sites,
            AdminSessions sessions, Authenticator auth) =>
        {
            if (NotHere(options) is { } refused) return refused;
            if (Confirm(http, sessions, auth, confirmation.Current) is { } wrong) return wrong;
            if (sites.Find(id) is not { } site) return Fail("No such site.", 404);
            var store = site.Get<MailStore>();
            if (store.Admins().Count == 0) return Fail("Give the site an administrator of its own first.");
            store.LockPrivacy();
            Audit(http, $"gave up access to the mail of {site.Options.Domains[0]}");
            return Results.Json(Done);
        });

        api.MapPost("/sites/{id}/delete", async (string id, Confirmation confirmation, HttpContext http, ServerOptions options,
            SiteHost sites, AdminSessions sessions, Authenticator auth) =>
        {
            if (NotHere(options) is { } refused) return refused;
            if (Confirm(http, sessions, auth, confirmation.Current) is { } wrong) return wrong;
            var moved = await sites.RemoveAsync(id);
            Audit(http, $"removed the site {id}");
            return Results.Json(new { moved });
        });
    }

    // What the super administrator may still do in a site that keeps its mail private: certificates, DNS, backups
    // (running them, not fetching them) and seeing how it is. Nothing that leads to a mailbox, or decides who gets in.
    private static readonly Regex Keeper = new(
        @"^(?:GET /api/(?:session|dashboard|certificate|dns|dns/check|settings|clock|storage|backups|backups/progress|organization|connection-test|alerts)" +
        @"|POST /api/(?:logout|sites/select|backups|dkim|certificate/(?:acme|request|self-signed|upload)))$", RegexOptions.CultureInvariant);

    // Calls that are about the whole server, or about the account of whoever makes them, have no place in a further site.
    private static string? RefusedInSite(ServerOptions options, string? admin, PathString path)
    {
        if (!options.IsSite) return null;
        var super = admin?.StartsWith(AdminSessions.Super, StringComparison.Ordinal) == true;
        if (super && (path.StartsWithSegments("/api/admin") || path.StartsWithSegments("/api/passkeys") || path.StartsWithSegments("/api/tokens")))
            return "Your own sign-in is managed in the first site.";
        if (path.StartsWithSegments("/api/upgrade") || path.StartsWithSegments("/api/modules") ||
            path.StartsWithSegments("/api/vulnerabilities") || path.StartsWithSegments("/api/setup") ||
            !super && path.StartsWithSegments("/api/restart"))
            return "That concerns the whole server, which the super administrator looks after.";
        return null;
    }
}
