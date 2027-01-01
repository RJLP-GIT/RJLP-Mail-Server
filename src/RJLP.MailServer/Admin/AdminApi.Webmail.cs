using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;
using QRCoder;

namespace RJLP.MailServer.Admin;

/// <summary>Webmail sign-in; Code is from the authenticator app, or a recovery code.</summary>
public sealed record WebmailLogin(string? Email, string? Password, string? Code, bool App = false, int? Stay = null);
/// <summary>The code that confirms a new authenticator.</summary>
public sealed record WebmailSetup(string? Token, string? Code, bool App = false, int? Stay = null);

/// <summary>An authenticator shown to a mailbox owner but not yet confirmed.</summary>
public sealed class PendingSetup
{
    /// <summary>The mailbox being enrolled.</summary>
    public required long UserId { get; init; }
    /// <summary>The new authenticator secret.</summary>
    public required string Secret { get; init; }
    /// <summary>The password hash at sign-in, so a password change cancels the setup.</summary>
    public required string PasswordHash { get; init; }
    /// <summary>After this the setup must be started again.</summary>
    public DateTime Expires { get; } = DateTime.UtcNow.AddMinutes(10);
    /// <summary>Wrong codes entered so far.</summary>
    public int Failures { get; set; }
}

/// <summary>Signed-in mailbox owners, kept apart from administrator sessions.</summary>
public sealed class WebmailSessions(MailStore? store = null, ServerOptions? options = null) : AdminSessions(store, options)
{
    /// <inheritdoc/>
    protected override int MaxStayMinutes(SecurityOptions security) => security.MaxStayWebmailMinutes;

    /// <inheritdoc/>
    protected override string Area => "mail";

    private readonly ConcurrentDictionary<long, (int Count, DateTime Since)> _codeFailures = new();

    /// <summary>Setups in progress, by their one-time token.</summary>
    public ConcurrentDictionary<string, PendingSetup> Setups { get; } = new();

    /// <summary>
    /// Wrong codes are counted per mailbox: a correct password clears the per-address count, so that alone
    /// would let someone who knows the password guess codes without limit.
    /// </summary>
    public bool CodeLocked(long userId, SecurityOptions limits) =>
        _codeFailures.TryGetValue(userId, out var f) && f.Count >= limits.MaxAuthFailures &&
        DateTime.UtcNow - f.Since < TimeSpan.FromMinutes(limits.LockoutMinutes);

    /// <summary>Counts a wrong code.</summary>
    public void CodeFailed(long userId, SecurityOptions limits) => _codeFailures.AddOrUpdate(userId, (1, DateTime.UtcNow),
        (_, f) => DateTime.UtcNow - f.Since < TimeSpan.FromMinutes(limits.LockoutMinutes) ? (f.Count + 1, DateTime.UtcNow) : (1, DateTime.UtcNow));

    /// <summary>Forgets wrong codes after a right one.</summary>
    public void CodeAccepted(long userId) => _codeFailures.TryRemove(userId, out _);
}

/// <summary>Webmail for mailbox owners on the public listener, always with two-factor sign-in.</summary>
public static partial class AdminApi
{
    private const string WebmailCookie = "__Host-rjlp-mail-mail";
    private const string WebmailItem = "rjlp-mail-webmail-user";
    private const string ViewerItem = "rjlp-mail-shared-viewer"; // set while someone works in a shared mailbox

    private static void MapWebmail(WebApplication app, ServerOptions options)
    {
        if (!options.Webmail.Enabled) return;
        var api = app.MapGroup("/mail/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var services = http.RequestServices;
            if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey(RequestHeader))
                return Results.StatusCode(403);
            if (!http.Request.IsHttps && !options.Http.AllowInsecureAuth)
                return Fail("Webmail needs HTTPS.", 403);
            var path = http.Request.Path.Value!;
            if (TooFast(http, path)) return Fail("Too many attempts. Wait a minute and try again.", 429);
            if (path is not ("/mail/api/session" or "/mail/api/login" or "/mail/api/setup" or "/mail/api/setup/skip" or "/mail/api/logout" or
                    "/mail/api/passkey/challenge" or "/mail/api/passkey/login" or "/mail/api/oidc/start" or "/mail/api/oidc/callback"))
            {
                var store = services.GetRequiredService<MailStore>();
                if (SignedIn(services.GetRequiredService<WebmailSessions>(), store, http) is not { } user)
                    return Results.StatusCode(401);
                // With a password that has to be changed, nothing else can be done until it is.
                if (path != "/mail/api/password" && !user.Directory && store.MustChangePassword(user.Id))
                    return Results.Json(new { error = "Choose a new password first.", mustChange = true }, statusCode: 403);
                // These handlers are shared with administration, so confine them to the owner's own mailbox.
                http.Items[WebmailItem] = user.Email;
                long? Route(string name) => http.Request.RouteValues.TryGetValue(name, out var value) &&
                    long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var number) ? number : null;
                if (Route("id") is { } id)
                {
                    if (id != user.Id)
                    {
                        if (!MayUseShared(store, http, user.Id, id, Route("folderId"), Route("messageId")))
                            return Fail("You do not have that access to this mailbox.", 403);
                        http.Items[ViewerItem] = user.Id;
                    }
                }
                else if (Route("folderId") is { } folderId && store.FolderOwner(folderId) != user.Id)
                {
                    // Someone else's calendar or contacts, through sharing.
                    if (store.FindFolder(user.Id, folderId) is not { } view || view.Kind == FolderKind.Mail ||
                        !HttpMethods.IsGet(http.Request.Method) && !view.CanWrite)
                        return Fail("No such folder.", 404);
                    http.Items[ViewerItem] = user.Id;
                }
            }
            return await Guarded(context, next);
        });

        api.MapGet("/oidc/start", (HttpContext http, OidcService oidc) => oidc.StartAsync(http, "/mail/api/oidc/callback", admin: false));
        api.MapGet("/oidc/callback", async (HttpContext http, OidcService oidc, WebmailSessions sessions, MailStore store) =>
        {
            var result = await oidc.FinishAsync(http, admin: false);
            if (result.Email is null) return OidcService.Failed(http, result.Error!, admin: false);
            // The provider vouches for who this is; whether they may use webmail is still decided here.
            if (store.FindUser(result.Email) is not { } user || !user.Allows(Protocol.Webmail))
                return OidcService.Failed(http, $"There is no mailbox here for {result.Email}, or it may not use webmail.", admin: false);
            WebmailSignIn(http, sessions, store, user.Id, lasting: StaySignedIn.Length(result.Stay));
            WebmailLog(http, user.Email, "signed in with single sign-on");
            return Results.Redirect("/mail");
        });

        MapWebmailPasskeys(api, options);

        api.MapGet("/mailboxes", (HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            var user = SignedIn(sessions, store, http)!;
            return Results.Json(store.AccessTo(user.Id).Select(a => (Share: a.Value, Owner: store.GetUser(a.Key)))
                .Where(x => x.Owner is not null)
                .Select(x => new
                {
                    x.Owner!.Id, x.Owner.Email, x.Owner.DisplayName, mail = (int)x.Share.Mail,
                    pim = new[] { (int)x.Share.Calendar, (int)x.Share.Contacts, (int)x.Share.Tasks, (int)x.Share.Notes }.Max(),
                    calendar = (int)x.Share.Calendar, contacts = (int)x.Share.Contacts, tasks = (int)x.Share.Tasks,
                    notes = (int)x.Share.Notes,
                    sendAs = x.Share.SendAs || x.Share.OnBehalf
                }));
        });

        // Everything the signed-in person may see: their own mailbox and what is shared with them.
        api.MapGet("/search", (string? q, HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            var user = SignedIn(sessions, store, http)!;
            var hits = SearchFolders(store, store.VisibleFolders(user.Id), q);
            foreach (var other in hits.Where(h => h.MailboxId != user.Id).Select(h => h.Mailbox).Distinct())
                WebmailLog(http, user.Email, "searched the shared mailbox of " + other);
            return Results.Json(hits);
        });

        api.MapGet("/session", (HttpContext http, WebmailSessions sessions, MailStore store) =>
            SignedIn(sessions, store, http) is { } user
                ? Results.Json(new
                {
                    app = KeepAppSignedIn(http, store),
                    appAllowed = options.Webmail.AllowAppSignIn,
                    organization = Brand(store),
                    aliases = store.Aliases().Where(a => a.Email.Equals(user.Email, StringComparison.OrdinalIgnoreCase)).Select(a => a.Alias),
                    mustChange = !user.Directory && store.MustChangePassword(user.Id),
                    user = new { user.Id, user.Email, user.DisplayName, user.Directory, user.QuotaMb, bytes = store.Usage(user.Id).Bytes }
                })
                : Results.Json(new { user = (object?)null, organization = Brand(store), reset = options.Security.PasswordReset,
                    maxStay = options.Security.MaxStayWebmailMinutes,
                    sso = options.Oidc.Enabled ? options.Oidc.ButtonText : null }));

        api.MapPost("/login", (WebmailLogin login, HttpContext http, WebmailSessions sessions, MailStore store, Authenticator auth) =>
        {
            var address = Remote(http);
            if (auth.Authenticate(login.Email?.Trim() ?? "", login.Password ?? "", address, Protocol.Webmail) is not { } user)
                return auth.IsLockedOut(address) ? Fail("Too many attempts. Try again later.", 429) : Fail("Wrong address or password.", 401);
            var state = store.Webmail(user.Id);
            if (state.Secret.Length == 0) return BeginSetup(http, sessions, store, options, user);

            if (string.IsNullOrWhiteSpace(login.Code))
                return Results.Json(new { error = "Enter the code from your authenticator app.", totpRequired = true }, statusCode: 401);
            if (sessions.CodeLocked(user.Id, options.Security)) return Fail("Too many wrong codes. Try again later.", 429);
            var code = login.Code.Trim();
            var accepted = Totp.Verify(state.Secret, code, state.LastStep, DateTimeOffset.UtcNow) is { } step
                ? store.UseWebmailStep(user.Id, step)
                : store.UseWebmailRecovery(user.Id, Totp.HashRecoveryCode(code));
            if (!accepted)
            {
                sessions.CodeFailed(user.Id, options.Security);
                auth.RecordFailure(address);
                return Fail("That code is not right or was already used.", 401);
            }
            sessions.CodeAccepted(user.Id);
            WebmailSignIn(http, sessions, store, user.Id, login.App && options.Webmail.AllowAppSignIn, StaySignedIn.Length(login.Stay));
            return Results.Json(new { ok = true });
        });

        api.MapPost("/setup", (WebmailSetup setup, HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            const string restart = "This setup has expired. Sign in again.";
            var token = setup.Token ?? "";
            if (!sessions.Setups.TryGetValue(token, out var pending)) return Fail(restart, 410);
            var user = store.GetUser(pending.UserId);
            if (pending.Expires < DateTime.UtcNow || user is null || !user.Allows(Protocol.Webmail) || user.PasswordHash != pending.PasswordHash ||
                store.Webmail(user.Id).Secret.Length > 0)
            {
                sessions.Setups.TryRemove(token, out _);
                return Fail(restart, 410);
            }
            if (Totp.Verify(pending.Secret, setup.Code ?? "", 0, DateTimeOffset.UtcNow) is not { } step)
            {
                if (++pending.Failures >= 5) sessions.Setups.TryRemove(token, out _);
                return Fail("That code is not right. Check the clock on your phone.");
            }
            if (!sessions.Setups.TryRemove(token, out _)) return Fail(restart, 410);
            var codes = Totp.NewRecoveryCodes();
            store.SetWebmailTotp(user.Id, pending.Secret, step, codes.Select(Totp.HashRecoveryCode));
            WebmailSignIn(http, sessions, store, user.Id, setup.App && options.Webmail.AllowAppSignIn, StaySignedIn.Length(setup.Stay));
            WebmailLog(http, user.Email, "set up two-factor sign-in");
            return Results.Json(new { recoveryCodes = codes });
        });

        // Signs in without setting two-factor up. The chance was spent when the setup was offered, so once they
        // are all gone the next sign-in is refused until an administrator resets it.
        api.MapPost("/setup/skip", (WebmailSetup setup, HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            if (!sessions.Setups.TryRemove(setup.Token ?? "", out var pending) || pending.Expires < DateTime.UtcNow ||
                store.GetUser(pending.UserId) is not { } user || !user.Allows(Protocol.Webmail) || user.PasswordHash != pending.PasswordHash ||
                store.Webmail(user.Id).Secret.Length > 0)
                return Fail("This setup has expired. Sign in again.", 410);
            // Never as the installed app, and never for more than a day: staying signed in for weeks is for those
            // with a second factor.
            WebmailSignIn(http, sessions, store, user.Id, lasting: StaySignedIn.Length(Math.Min(setup.Stay ?? 30, 1440)));
            WebmailLog(http, user.Email, "skipped two-factor setup");
            return Results.Json(Done);
        });

        api.MapPost("/password", (PasswordChange change, HttpContext http, WebmailSessions sessions, MailStore store, Authenticator auth) =>
        {
            var user = SignedIn(sessions, store, http)!;
            var address = Remote(http);
            if (user.Directory) return Fail("This password is managed by your organisation's directory.");
            if (auth.IsLockedOut(address)) return Fail("Too many attempts. Try again later.", 429);
            if (!Passwords.Verify(change.Current ?? "", user.PasswordHash))
            {
                auth.RecordFailure(address);
                return Fail("The current password is wrong.", 403);
            }
            if (store.PasswordRules().Problem(change.Password ?? "") is { } problem) return Fail(problem);
            if (change.Password == change.Current) return Fail("Choose a password different from the current one.");
            store.SetPassword(user.Id, Passwords.Hash(change.Password ?? ""));
            store.SetMustChangePassword(user.Id, false);
            // Changing the password ends every session; start a new one for this browser.
            var wasApp = AppSessionOf(http, store) is not null;
            var left = sessions.Remaining(http.Request.Cookies[WebmailCookie]);
            sessions.Remove(http.Request.Cookies[WebmailCookie]);
            store.DeleteAppSession(user.Id, null);
            store.DeletePush(user.Id);
            WebmailSignIn(http, sessions, store, user.Id, wasApp, left);
            WebmailLog(http, user.Email, "changed their password");
            return Results.Json(Done);
        });

        api.MapPost("/logout", (HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            if (AppSessionOf(http, store) is { } app) store.DeleteAppSession(app.UserId, app.Id);
            sessions.Remove(http.Request.Cookies[WebmailCookie]);
            http.Response.Cookies.Delete(WebmailCookie, new CookieOptions { Secure = true, Path = "/" });
            return Results.Json(Done);
        });

        MapMailbox(api);
        MapPim(api);
        MapCalendars(api);
        MapAccounts(api);
        MapPersonal(api);
        MapExtras(api);
        MapFiles(api);
        MapMyProfile(api);
    }

    private static readonly TimeSpan AppIdle = TimeSpan.FromDays(30);

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static AppSession? AppSessionOf(HttpContext http, MailStore store) =>
        http.Request.Cookies[WebmailCookie] is { Length: > 0 } token ? store.FindAppSession(TokenHash(token)) : null;

    private static CookieOptions WebmailCookieOptions(bool app, TimeSpan? lasting = null) => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = app ? AppIdle : lasting
    };

    // Whether this is the installed app's sign-in; if so its cookie is renewed for another thirty days.
    private static bool KeepAppSignedIn(HttpContext http, MailStore store)
    {
        if (AppSessionOf(http, store) is null) return false;
        http.Response.Cookies.Append(WebmailCookie, http.Request.Cookies[WebmailCookie]!, WebmailCookieOptions(app: true));
        return true;
    }

    /// <summary>Which of the mailbox routes sharing allows. Anything not listed here is for the owner only.</summary>
    private static bool MayUseShared(MailStore store, HttpContext http, long viewer, long owner, long? folderId, long? messageId)
    {
        if (!store.AccessTo(viewer).TryGetValue(owner, out var share)) return false;
        var get = HttpMethods.IsGet(http.Request.Method);
        var parts = http.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries); // mail api users {id} ...
        var area = parts.ElementAtOrDefault(4);
        if (area == "folders")
        {
            Access[] pim = [share.Calendar, share.Contacts, share.Tasks, share.Notes];
            if (get) return parts.Length == 5 && pim.Any(a => a != Access.None);
            // Calendars and contact folders may be made, renamed and deleted by those who may change them.
            // Which kind is to be made arrives in the request body, so the handler checks that.
            if (parts.Length == 5) return pim.Contains(Access.Write);
            return parts.Length == 6 && store.VisibleFolders(viewer).Any(f =>
                f.OwnerId == owner && f.Id == folderId && f.CanWrite && f.Kind != FolderKind.Mail);
        }
        if (area != "mail") return false;
        if (parts.ElementAtOrDefault(5) == "send") return share.SendAs || share.OnBehalf;
        // What the owner is still writing or waiting to send is theirs alone.
        if (share.Mail == Access.None || parts.ElementAtOrDefault(5) is "draft" or "scheduled" or "later" || parts.ElementAtOrDefault(7) is "respond" or "receipt" or "later")
            return false;

        var views = store.VisibleFolders(viewer).Where(f => f.OwnerId == owner && f.Kind == FolderKind.Mail).ToList();
        if (messageId is { } message)
        {
            var folder = views.FirstOrDefault(f => f.Id == store.MessageFolder(message));
            return folder is not null && (get || folder.CanWrite);
        }
        // Folders may be made, renamed, moved and deleted by those who may change the mail. Where a folder
        // is to go arrives in the request body, so the handler checks that.
        if (!get && parts.ElementAtOrDefault(5) == "folders" && parts.Length is 6 or 7)
            return share.Mail == Access.Write && (folderId is null || views.Any(f => f.Id == folderId && f.CanWrite));
        // Marking a whole folder read, or emptying it, needs the same right as doing so message by message.
        if (parts.Length == 8 && parts[7] is "read" or "empty") return views.Any(f => f.Id == folderId && f.CanWrite);
        return get && (folderId is null || views.Any(f => f.Id == folderId));
    }

    /// <summary>Offers a new authenticator, spending one of the owner's setup chances.</summary>
    private static IResult BeginSetup(HttpContext http, WebmailSessions sessions, MailStore store, ServerOptions options, User user)
    {
        if (!store.UseSetupChance(user.Id, options.Webmail.SetupChances))
        {
            WebmailLog(http, user.Email, "has no two-factor setup chances left");
            return Fail("Two-factor sign-in was not set up in the allowed number of tries. Ask your administrator to reset it.", 403);
        }
        foreach (var old in sessions.Setups.Where(s => s.Value.Expires < DateTime.UtcNow || s.Value.UserId == user.Id))
            sessions.Setups.TryRemove(old.Key, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var secret = Totp.NewSecret();
        sessions.Setups[token] = new PendingSetup { UserId = user.Id, Secret = secret, PasswordHash = user.PasswordHash };
        using var data = QRCodeGenerator.GenerateQrCode(Totp.Uri(secret, user.Email, options.Hostname), QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        return Results.Json(new
        {
            setup = new
            {
                token, secret, qr = "data:image/png;base64," + Convert.ToBase64String(png.GetGraphic(5)),
                remaining = Math.Max(0, options.Webmail.SetupChances - store.Webmail(user.Id).Tries)
            }
        });
    }

    // A session ends when the password changes, the mailbox is disabled or two-factor is reset.
    // Changes with the password and the authenticator, ending whatever was tied to the old ones.
    internal static string Stamp(MailStore store, User user) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(user.PasswordHash + "\0" + store.Webmail(user.Id).Secret)));

    private static User? SignedIn(WebmailSessions sessions, MailStore store, HttpContext http)
    {
        var token = http.Request.Cookies[WebmailCookie];
        // The page marks the checks it makes by itself for new mail.
        var background = http.Request.Headers.ContainsKey("X-Background");
        if (sessions.Find(token, extend: !background)?.Split('|') is not [var id, var stamp]) return SignedInApp(http, store);
        if (store.GetUser(long.Parse(id, CultureInfo.InvariantCulture)) is { } user && user.Allows(Protocol.Webmail) && Stamp(store, user) == stamp) return user;
        sessions.Remove(token);
        return null;
    }

    // The installed app's sign-in is kept in the database, so it lasts over restarts. It ends after thirty days
    // without the app running, on signing out, and with a new password or authenticator.
    private static User? SignedInApp(HttpContext http, MailStore store)
    {
        if (AppSessionOf(http, store) is not { } app) return null;
        var options = http.RequestServices.GetRequiredService<ServerOptions>();
        if (options.Webmail.AllowAppSignIn && DateTime.UtcNow - new DateTime(app.Used, DateTimeKind.Utc) < AppIdle &&
            store.GetUser(app.UserId) is { } user && user.Allows(Protocol.Webmail) && Stamp(store, user) == app.Stamp)
        {
            if (DateTime.UtcNow.Ticks - app.Used > TimeSpan.TicksPerMinute * 10) store.TouchAppSession(app.Id);
            return user;
        }
        store.DeleteAppSession(app.UserId, app.Id);
        return null;
    }

    private static void WebmailSignIn(HttpContext http, WebmailSessions sessions, MailStore store, long userId, bool app = false,
        TimeSpan? lasting = null)
    {
        var user = store.GetUser(userId)!;
        lasting = StaySignedIn.Capped(lasting, http.RequestServices.GetRequiredService<ServerOptions>().Security.MaxStayWebmailMinutes);
        string token;
        if (app)
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var agent = http.Request.Headers.UserAgent.ToString();
            var system = new[] { "Windows", "Macintosh", "Android", "iPhone", "Linux" }.FirstOrDefault(agent.Contains) ?? "Unknown device";
            store.AddAppSession(user.Id, TokenHash(token), Stamp(store, user), $"{system}, from {http.Connection.RemoteIpAddress}");
        }
        else token = sessions.Create(string.Create(CultureInfo.InvariantCulture, $"{user.Id}|{Stamp(store, user)}"), lasting);
        WebmailLog(http, user.Email, app ? "signed in to the installed app" : "signed in");
        http.RequestServices.GetRequiredService<SignInLog>().Record(user.Email, Remote(http), app ? "the webmail app" : "webmail", web: true);
        http.Response.Cookies.Append(WebmailCookie, token, WebmailCookieOptions(app, lasting));
    }

    private static void WebmailLog(HttpContext http, string email, string what, LogLevel level = LogLevel.Information) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Webmail")
            .Log(level, "{User} from {Address}: {Action}", email, (IPAddress?)http.Connection.RemoteIpAddress, what);
}
