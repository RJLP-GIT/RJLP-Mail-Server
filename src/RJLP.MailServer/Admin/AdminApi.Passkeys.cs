using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>Adding, listing, removing and signing in with passkeys, for administrators and for webmail.</summary>
public static partial class AdminApi
{
    // A passkey answers one site; that is the name the page was opened under.
    private static (string Site, string Origin) SiteOf(HttpContext http) =>
        (http.Request.Host.Host.ToLowerInvariant(), $"{http.Request.Scheme}://{http.Request.Host.Value}".ToLowerInvariant());

    private static object Listed(Passkey p) => new { p.Id, p.Name, p.Site, p.Created, p.LastUsed };

    // The same three routes for both kinds of account; "who" gives the name the keys are kept under.
    private static void MapOwnPasskeys(RouteGroupBuilder api, Func<HttpContext, string> owner, Func<HttpContext, string, bool> passwordRight,
        Action<HttpContext, string> note)
    {
        api.MapGet("/passkeys", (HttpContext http, MailStore store) => Results.Json(store.Passkeys(owner(http)).Select(Listed)));
        api.MapPost("/passkeys/challenge", (HttpContext http, Passkeys passkeys) =>
            Results.Json(new { challenge = passkeys.Challenge(), user = owner(http) }));
        api.MapPost("/passkeys", (PasskeyRegistration made, HttpContext http, Passkeys passkeys, MailStore store) =>
        {
            // Asked again, so that a session left open cannot be turned into a way back in.
            if (!passwordRight(http, made.Password ?? "")) return Fail("Your password is wrong.", 403);
            var (site, origin) = SiteOf(http);
            try { passkeys.Register(owner(http), site, origin, made); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or System.Text.Json.JsonException
                                           or System.Security.Cryptography.CryptographicException) { return Fail(ex.Message); }
            note(http, "added a passkey");
            return Results.Json(Done);
        });
        api.MapDelete("/passkeys/{passkeyId:long}", (long passkeyId, HttpContext http, MailStore store) =>
        {
            if (!store.DeletePasskey(owner(http), passkeyId)) return Fail("No such passkey.", 404);
            note(http, "removed a passkey");
            return Results.Json(Done);
        });
    }

    private static void MapAdminPasskeys(RouteGroupBuilder api)
    {
        static string Name(HttpContext http) => http.RequestServices.GetRequiredService<AdminSessions>().Find(http.Request.Cookies[Cookie])!;
        MapOwnPasskeys(api, http => MailStore.PasskeyOwner(Name(http)),
            (http, password) => http.RequestServices.GetRequiredService<Authenticator>().AuthenticateAdmin(Name(http), password, Remote(http)),
            Audit);

        api.MapPost("/passkey/challenge", (Passkeys passkeys) => Results.Json(new { challenge = passkeys.Challenge() }));
        api.MapPost("/passkey/login", (PasskeyAssertion answer, HttpContext http, Passkeys passkeys, MailStore store,
            AdminSessions sessions, Authenticator auth) =>
        {
            var address = Remote(http);
            if (auth.IsLockedOut(address)) return Fail("Too many attempts. Try again later.", 429);
            var (site, origin) = SiteOf(http);
            if (passkeys.SignIn(site, origin, answer) is not { } owner || !owner.StartsWith("admin:", StringComparison.Ordinal) ||
                store.AdminHash(owner[6..]) is null)
            {
                auth.RecordFailure(address);
                return Fail("That passkey is not registered here.", 401);
            }
            SignIn(http, sessions, owner[6..], StayAsked(http));
            Audit(http, $"{owner[6..]} signed in with a passkey");
            return Results.Json(Done);
        });
    }

    private static void MapWebmailPasskeys(RouteGroupBuilder api, ServerOptions options)
    {
        static User Me(HttpContext http) => SignedIn(http.RequestServices.GetRequiredService<WebmailSessions>(),
            http.RequestServices.GetRequiredService<MailStore>(), http)!;
        MapOwnPasskeys(api, http => MailStore.PasskeyOwner(Me(http).Id), (http, password) =>
        {
            var user = Me(http);
            var auth = http.RequestServices.GetRequiredService<Authenticator>();
            // A directory can switch a person off; a passkey kept here would not know.
            return !user.Directory && !auth.IsLockedOut(Remote(http)) && auth.Authenticate(user.Email, password, Remote(http), Protocol.Webmail) is not null;
        }, (http, what) => WebmailLog(http, Me(http).Email, what));

        api.MapPost("/passkey/challenge", (Passkeys passkeys) => Results.Json(new { challenge = passkeys.Challenge() }));
        api.MapPost("/passkey/login", (PasskeyAssertion answer, HttpContext http, Passkeys passkeys, MailStore store,
            WebmailSessions sessions, Authenticator auth) =>
        {
            var address = Remote(http);
            if (auth.IsLockedOut(address)) return Fail("Too many attempts. Try again later.", 429);
            var (site, origin) = SiteOf(http);
            var owner = passkeys.SignIn(site, origin, answer);
            var user = owner is not null && owner.StartsWith("user:", StringComparison.Ordinal) &&
                       long.TryParse(owner.AsSpan(5), out var id) ? store.GetUser(id) : null;
            if (user is null || user.Directory || !user.Allows(Protocol.Webmail))
            {
                auth.RecordFailure(address);
                return Fail("That passkey is not registered here.", 401);
            }
            WebmailSignIn(http, sessions, store, user.Id, app: http.Request.Query["app"] == "1" && options.Webmail.AllowAppSignIn,
                lasting: StayAsked(http));
            return Results.Json(new { ok = true });
        });
    }
}
