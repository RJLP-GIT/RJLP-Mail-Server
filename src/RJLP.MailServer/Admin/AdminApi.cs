using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.AspNetCore.Connections.Features;
using MimeKit;

namespace RJLP.MailServer.Admin;

/// <summary>Sign-in and first-time setup form. Token is the setup code.</summary>
public sealed record Credentials(string? Name, string? Password, string? Token, string? Code, int? Stay = null);
/// <summary>Change of the signed-in administrator's password.</summary>
public sealed record PasswordChange(string? Current, string? Password);
/// <summary>The least severe level the log should record.</summary>
public sealed record LogLevelChange(string? Level, int? KeepDays = null);
/// <summary>Where the log is also to be sent.</summary>
public sealed record LogForwardChange(string? Host, int Port, string? Transport);
/// <summary>A mailbox to create.</summary>
public sealed record NewUser(string? Email, string? DisplayName, string? Password, int QuotaMb);
/// <summary>Changes to a mailbox; an empty Password leaves it unchanged.</summary>
public sealed record UserUpdate(string? DisplayName, bool Enabled, int QuotaMb, string? Password, int? Blocked = null, bool? Directory = null,
    string? Resource = null, int? DeletedDays = null, int? JunkDays = null, int? RetentionDays = null, bool? Hold = null);
/// <summary>A shared mailbox to create. Level 1 lets members read, 2 lets them change.</summary>
public sealed record NewSharedMailbox(string? Email, string? DisplayName, long[]? Members, int Level, bool SendAs);
/// <summary>An extra address to add to a mailbox.</summary>
public sealed record NewAlias(string? Alias);
/// <summary>Settings page submission. An empty smart host password keeps the stored one unless the flag is set.</summary>
public sealed record SettingsUpdate(ServerOptions? Settings, bool ClearSmartHostPassword, bool ClearUpdateToken = false);
/// <summary>A certificate to install: either a base64 PFX, or PEM text with an optional key.</summary>
public sealed record CertificateUpload(string? Pfx, string? Password, string? CertificatePem, string? KeyPem);
/// <summary>Recipient of a test message.</summary>
public sealed record TestMail(string? To);

/// <summary>The web administration interface: static pages plus a JSON API, on its own HTTPS listener.</summary>
public static partial class AdminApi
{
    /// <summary>Set on connections accepted by the administration listener.</summary>
    public const string ConnectionMarker = "rjlp-mail-admin";
    internal const string Cookie = "__Host-rjlp-mail-admin";
    private const string RequestHeader = "X-Admin-Request";

    private static string TokenFile(ServerOptions o) => Path.Combine(o.DataDirectory, "admin-setup-token.txt");

    /// <summary>Adds the administration pages and API, and creates the setup code if no administrator exists.</summary>
    public static void Map(WebApplication app)
    {
        var options = app.Services.GetRequiredService<ServerOptions>();
        var store = app.Services.GetRequiredService<MailStore>();
        if (options.Admin.Port != 0 && !store.HasAdmins())
        {
            if (!File.Exists(TokenFile(options)))
                PrivateFile.Write(TokenFile(options), System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));
            app.Logger.LogWarning("Web administration has no account yet. Open it and enter the setup code from {File}", TokenFile(options));
        }

        var security = options.Security;
        var adminRules = new SignInRules(security.AdminNetworks, security.AdminCountries, options.CountryDatabase, security.AdminBlockedCountries);
        var webmailRules = new SignInRules(security.WebmailNetworks, security.WebmailCountries, options.CountryDatabase, security.WebmailBlockedCountries);
        foreach (var problem in new[] { adminRules.Problem, webmailRules.Problem }.OfType<string>().Distinct())
            app.Logger.LogError("Sign-in restrictions: {Problem}", problem);
        static Task Refuse(HttpContext http)
        {
            http.Response.StatusCode = 403;
            return http.Response.WriteAsync("This page cannot be used from where you are.");
        }

        FirewallRequest.Write(options, app.Logger);

        app.Use(async (HttpContext http, RequestDelegate next) =>
        {
            if (http.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(ConnectionMarker) != true)
            {
                // Public listeners never serve administration paths.
                if (http.Request.Path == "/") await http.Response.WriteAsync("RJLP-Mail Server is running.");
                else if (http.Request.Path.StartsWithSegments("/api")) http.Response.StatusCode = 404;
                else if (options.Webmail.Enabled && http.Request.Path.StartsWithSegments("/mail", out var rest) &&
                         rest != "/config-v1.1.xml")
                {
                    Harden(http);
                    if (!webmailRules.Allows(Remote(http))) await Refuse(http);
                    else if (rest.StartsWithSegments("/api")) await next(http);
                    else if (!await ServeFileAsync(http, rest.Value is "" or "/" or null ? "webmail.html" : rest.Value[1..], WebmailFiles))
                        http.Response.StatusCode = 404;
                }
                else await next(http);
                return;
            }
            Harden(http);
            if (!adminRules.Allows(Remote(http))) await Refuse(http);
            else if (!await ServeAsync(http, next)) http.Response.StatusCode = 404;
        });

        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            // A script's token. No web page can send one, so the header below is not asked of it.
            var bearer = http.Request.Headers.Authorization.ToString();
            if (bearer.StartsWith("Bearer " + TokenPrefix, StringComparison.Ordinal))
                return RefusedInSite(http.RequestServices.GetRequiredService<ServerOptions>(), null, http.Request.Path) is { } wholeServer
                    ? Fail(wholeServer, 403) : CheckToken(http, bearer[7..]) ?? await Guarded(context, next);
            // A cross-site page cannot add a custom header without a CORS preflight, which is never granted.
            if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey(RequestHeader))
                return Results.StatusCode(403);
            var path = http.Request.Path.Value;
            if (TooFast(http, path!)) return Fail("Too many attempts. Wait a minute and try again.", 429);
            if (path is not ("/api/session" or "/api/login" or "/api/setup" or "/api/passkey/challenge" or "/api/passkey/login" or
                    "/api/oidc/start" or "/api/oidc/callback") &&
                http.RequestServices.GetRequiredService<AdminSessions>().Find(http.Request.Cookies[Cookie]) is null)
                return Results.StatusCode(401);
            var who = http.RequestServices.GetRequiredService<AdminSessions>().Find(http.Request.Cookies[Cookie]);
            if (RefusedInSite(http.RequestServices.GetRequiredService<ServerOptions>(), who, http.Request.Path) is { } elsewhere)
                return Fail(elsewhere, 403);
            if (who is { } admin &&
                !MayCall(http.RequestServices.GetRequiredService<MailStore>(), admin, http.Request))
                return Fail("Your administrator role does not allow this.", 403);
            return await Guarded(context, next);
        });

        MapSession(api);
        MapSites(api);
        MapRoles(api);
        MapSingleSignOn(api);
        MapTokens(api);
        MapUsers(api);
        MapSystem(api);
        MapCertificates(api);
        MapCollaboration(api);
        MapTotp(api);
        MapAdminPasskeys(api);
        MapMailbox(api);
        MapPim(api);
        MapPersonal(api);
        MapBackups(api);
        MapRestoreMail(api);
        MapAdministration(api);
        MapGuard(api);
        MapReports(api);
        MapModules(api);
        MapUpgrade(api);
        MapHighAvailability(api);
        MapMigration(api);
        MapExtras(api);
        MapSetup(api);
        MapOrganization(api);
        MapOutlookTrace(api);
        MapExposure(api);
        MapWebmail(app, options);
    }

    /// <summary>Response headers for every page and API answer of the web interfaces.</summary>
    private static void Harden(HttpContext http)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        // Browsers that have been here over HTTPS are not to try without it.
        if (http.Request.IsHttps) headers.StrictTransportSecurity = "max-age=31536000";
    }

    private static readonly SignInThrottle Throttle = new(perMinute: 30);

    // The calls that can be used to guess at a way in.
    private static bool TooFast(HttpContext http, string path) => HttpMethods.IsPost(http.Request.Method) &&
        (path.EndsWith("/login", StringComparison.Ordinal) || path.Contains("/setup", StringComparison.Ordinal) && !path.Contains("/users/") ||
         path.EndsWith("/passkey/challenge", StringComparison.Ordinal)) && !Throttle.Allow(Remote(http));

    private static TimeSpan? StayAsked(HttpContext http) =>
        StaySignedIn.Length(int.TryParse(http.Request.Query["stay"], out var minutes) ? minutes : null);

    /// <summary>Turns expected failures into an error message for the page.</summary>
    private static async ValueTask<object?> Guarded(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or CryptographicException or
                                       IOException or UnauthorizedAccessException)
        {
            return Fail(ex.Message);
        }
    }

    // Only the files each interface needs; the webmail never serves the administration script.
    private static readonly string[] AdminFiles = ["index.html", "app.js", "restore.js", "passkeys.js", "modules.js", "security-updates.js", "upgrade.js", "ha.js", "migration.js", "organization.js", "home.js", "access.js", "sites.js", "app.css", "ui.js", "mailbox.js", "pim.js", "personal.js", "compose.js", "calendar.js", "frame.js", "webmail.css", "themes.css"];
    private static readonly string[] WebmailFiles = ["webmail.html", "webmail.js", "passkeys.js", "composer.js", "webmail.css", "themes.css", "app.css", "ui.js", "mailbox.js", "pim.js", "personal.js", "compose.js", "calendar.js", "frame.js",
        "manifest.webmanifest", "sw.js", "icon-192.png", "icon-512.png"];

    private static async Task<bool> ServeFileAsync(HttpContext http, string name, string[] allowed)
    {
        if (!HttpMethods.IsGet(http.Request.Method) || !allowed.Contains(name)) return false;
        // The service worker sits under /mail/ and also has to cover the page at /mail itself.
        if (name == "sw.js") http.Response.Headers["Service-Worker-Allowed"] = "/mail";
        await using var stream = typeof(AdminApi).Assembly.GetManifestResourceStream("admin/" + name)!;
        http.Response.ContentType = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8", ".css" => "text/css; charset=utf-8", ".png" => "image/png",
            ".webmanifest" => "application/manifest+json", _ => "text/javascript; charset=utf-8"
        };
        // The installed app is called what the site is called.
        if (name == "manifest.webmanifest" &&
            http.RequestServices.GetRequiredService<MailStore>().Organization().SiteName is { Length: > 0 } site)
        {
            var manifest = JsonNode.Parse(stream)!;
            manifest["name"] = site;
            manifest["short_name"] = site;
            await http.Response.WriteAsync(manifest.ToJsonString());
            return true;
        }
        await stream.CopyToAsync(http.Response.Body);
        return true;
    }

    private static async Task<bool> ServeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path.StartsWithSegments("/api"))
        {
            await next(http);
            return true;
        }
        var path = http.Request.Path.Value;
        return await ServeFileAsync(http, path is "/" or "" or null ? "index.html" : path[1..], AdminFiles);
    }

    private static IResult Fail(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
    private static readonly object Done = new { ok = true };

    private static void Audit(HttpContext http, string action)
    {
        if (http.Items.TryGetValue(WebmailItem, out var mailUser))
        {
            // Anyone working in another's mailbox is logged; owners working in their own only at the debug level.
            WebmailLog(http, (string)mailUser!, action, http.Items.ContainsKey(ViewerItem) ? LogLevel.Information : LogLevel.Debug);
            return;
        }
        var name = http.Items.TryGetValue(TokenItem, out var token) ? $"token {token}"
            : http.RequestServices.GetRequiredService<AdminSessions>().Find(http.Request.Cookies[Cookie]) ?? "setup";
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Admin")
            .LogInformation("{Admin} from {Address}: {Action}", name, http.Connection.RemoteIpAddress, action);
    }

    private static void SignIn(HttpContext http, AdminSessions sessions, string name, TimeSpan? lasting = null)
    {
        lasting = StaySignedIn.Capped(lasting, http.RequestServices.GetRequiredService<ServerOptions>().Security.MaxStayAdminMinutes);
        http.RequestServices.GetRequiredService<SignInLog>().Record(SignInLog.Admin(name), Remote(http), "the administration pages", web: true);
        http.Response.Cookies.Append(Cookie, sessions.Create(name.Trim().ToLowerInvariant(), lasting),
            new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = lasting });
    }

    // ---- signing in ----

    private static void MapSession(RouteGroupBuilder api)
    {
        api.MapGet("/session", (HttpContext http, AdminSessions sessions, MailStore store) =>
        {
            var name = sessions.Find(http.Request.Cookies[Cookie]);
            var totp = name is not null && store.Security(name).Secret.Length > 0;
            var oidc = http.RequestServices.GetRequiredService<ServerOptions>().Oidc;
            var sso = oidc is { Enabled: true, Admins.Count: > 0 } ? oidc.ButtonText : null;
            var role = name is null ? null : store.AdminRole(name);
            var options = http.RequestServices.GetRequiredService<ServerOptions>();
            var super = name?.StartsWith(AdminSessions.Super, StringComparison.Ordinal) == true;
            // A full administrator of the first site is the super administrator.
            var mayChooseSites = super || name is not null && !options.IsSite && role == "full";
            var site = options.IsSite ? new { id = options.SiteId, domain = options.Domains[0], locked = store.PrivacyLocked } : null;
            return Results.Json(new { name = super ? name![AdminSessions.Super.Length..] : name, sso, maxStay = options.Security.MaxStayAdminMinutes, setupRequired = !store.HasAdmins(), totp,
                organization = Brand(store), role, site, superAdmin = mayChooseSites, domains = name is null ? null : options.Domains,
                roleName = name is null ? null : role == "sitekeeper" ? "Super administrator (manage only)" : RoleName(store, role),
                permissions = name is null ? null : Granted(store, name),
                // Shown as a warning until a full administrator of the first site says they know.
                exposed = name is not null && mayChooseSites && !options.IsSite && FirewallRequest.Exposed(options) &&
                    ExposureAcknowledged(options, store) is null ? Endpoint(options) : null });
        });

        api.MapPost("/setup", (Credentials c, HttpContext http, AdminSessions sessions, MailStore store, ServerOptions options) =>
        {
            if (store.HasAdmins()) return Fail("Setup is already complete.", 409);
            var expected = File.Exists(TokenFile(options)) ? File.ReadAllText(TokenFile(options)).Trim() : "";
            if (expected.Length == 0 || !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(c.Token?.Trim() ?? "")))
                return Fail("Wrong setup code.", 403);
            if (string.IsNullOrWhiteSpace(c.Name)) return Fail("Enter a name.");
            store.SetAdmin(c.Name, Passwords.Hash(c.Password ?? ""));
            File.Delete(TokenFile(options));
            SignIn(http, sessions, c.Name, StaySignedIn.Length(c.Stay));
            Audit(http, $"created the first administrator {c.Name}");
            return Results.Json(Done);
        });

        api.MapPost("/login", (Credentials c, HttpContext http, AdminSessions sessions, Authenticator auth, MailStore store) =>
        {
            var address = http.Connection.RemoteIpAddress ?? IPAddress.None;
            if (!auth.AuthenticateAdmin(c.Name ?? "", c.Password ?? "", address))
                return auth.IsLockedOut(address) ? Fail("Too many attempts. Try again later.", 429) : Fail("Wrong name or password.", 401);
            if (store.Security(c.Name!).Secret.Length > 0)
            {
                // The password was right; ask for the second factor.
                if (string.IsNullOrWhiteSpace(c.Code))
                    return Results.Json(new { error = "Enter the code from your authenticator app.", totpRequired = true }, statusCode: 401);
                if (!SecondFactor(store, auth, c.Name!, c.Code, address))
                {
                    auth.RecordGuess(SignInLog.Admin(c.Name!));
                    return Fail("That code is not right or was already used.", 401);
                }
            }
            SignIn(http, sessions, c.Name!, StaySignedIn.Length(c.Stay));
            return Results.Json(Done);
        });

        api.MapPost("/logout", (HttpContext http, AdminSessions sessions) =>
        {
            sessions.Remove(http.Request.Cookies[Cookie]);
            http.Response.Cookies.Delete(Cookie, new CookieOptions { Secure = true, Path = "/" });
            return Results.Json(Done);
        });

        api.MapPost("/admin/password", (PasswordChange change, HttpContext http, AdminSessions sessions, MailStore store, Authenticator auth) =>
        {
            var token = http.Request.Cookies[Cookie];
            var name = sessions.Find(token)!;
            if (!auth.AuthenticateAdmin(name, change.Current ?? "", http.Connection.RemoteIpAddress ?? IPAddress.None))
                return Fail("The current password is wrong.", 403);
            store.SetAdmin(name, Passwords.Hash(change.Password ?? ""));
            sessions.RemoveAll(name, except: token);
            Audit(http, "changed their password");
            return Results.Json(Done);
        });
    }

    // ---- mailboxes, aliases and devices ----

    private static void MapUsers(RouteGroupBuilder api)
    {
        api.MapGet("/users", (MailStore store, ServerOptions options) =>
        {
            var aliases = store.Aliases().ToLookup(a => a.Email, a => a.Alias);
            return Results.Json(store.Users().Select(u =>
            {
                var (messages, bytes) = store.Usage(u.Id);
                return new
                {
                    u.Id, u.Email, u.DisplayName, u.Enabled, u.QuotaMb, messages, bytes, blocked = (int)u.Blocked, u.Directory,
                    u.Resource, retentionDays = store.RetentionDays(u.Id), hold = store.IsHeld(u.Id), shared = store.IsSharedMailbox(u.Id),
                    deletedDays = store.CleanupDays(u.Id).Deleted, junkDays = store.CleanupDays(u.Id).Junk,
                    appPasswords = store.AppPasswords(u.Id).Count,
                    webmail = store.Webmail(u.Id) is var web && web.Secret.Length > 0 ? "on"
                        : web.Tries >= options.Webmail.SetupChances ? "blocked" : "off",
                    webmailTries = store.Webmail(u.Id).Tries,
                    aliases = aliases[u.Email],
                    devices = store.Devices(u.Id).Select(d => new
                    {
                        d.DeviceId, d.DeviceType, wipe = d.WipeRequested, waiting = !d.Approved,
                        lastSeen = new DateTime(d.LastSeenTicks, DateTimeKind.Utc)
                    })
                };
            }));
        });

        api.MapPost("/users", (NewUser user, HttpContext http, MailStore store) =>
        {
            if (store.PasswordRules().Problem(user.Password ?? "") is { } problem) return Fail(problem);
            var created = store.CreateUser(user.Email ?? "", user.DisplayName ?? "", Passwords.Hash(user.Password ?? ""));
            store.UpdateUser(created.Id, created.DisplayName, true, user.QuotaMb);
            Audit(http, $"created mailbox {created.Email}");
            return Results.Json(new { created.Id });
        });

        api.MapPost("/shared-mailboxes", (NewSharedMailbox mailbox, HttpContext http, MailStore store) =>
        {
            var members = mailbox.Members ?? [];
            if (members.Length == 0) return Fail("Choose at least one member.");
            if (mailbox.Level is not (1 or 2)) return Fail("Choose what members may do.");
            if (members.Any(m => store.GetUser(m) is null)) return Fail("No such mailbox.", 404);
            // Nobody signs in to it, so its password is one that nobody knows.
            var hash = Passwords.Hash(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            var created = store.CreateSharedMailbox(mailbox.Email ?? "", mailbox.DisplayName ?? "", hash, members,
                (Access)mailbox.Level, mailbox.SendAs);
            Audit(http, $"created the shared mailbox {created.Email} with {members.Length} member(s)");
            return Results.Json(new { created.Id });
        });

        api.MapPut("/users/{id:long}", (long id, UserUpdate update, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (!string.IsNullOrEmpty(update.Password) && store.PasswordRules().Problem(update.Password) is { } problem) return Fail(problem);
            var hash = string.IsNullOrEmpty(update.Password) ? null : Passwords.Hash(update.Password);
            if (update.Resource is { } resource) store.SetResource(id, resource);
            var (deleted, junk) = store.CleanupDays(id);
            store.SetCleanupDays(id, update.DeletedDays ?? deleted, update.JunkDays ?? junk);
            if (update.RetentionDays is { } keep) store.SetRetentionDays(id, keep);
            if (update.Hold is { } hold && hold != store.IsHeld(id))
            {
                store.SetHold(id, hold);
                Audit(http, $"{(hold ? "placed a legal hold on" : "lifted the legal hold on")} {user.Email}");
            }
            store.UpdateUser(id, string.IsNullOrWhiteSpace(update.DisplayName) ? user.Email : update.DisplayName,
                update.Enabled, update.QuotaMb);
            if (hash is not null)
            {
                store.SetPassword(id, hash);
                store.DeletePasskeys(MailStore.PasskeyOwner(id)); // a new password set for someone shuts every way in
                TellOfSignInChange(http, store, user, "set a new password");
            }
            store.SetAccess(id, update.Blocked is { } off ? (Protocol)(off & 63) : user.Blocked, update.Directory ?? user.Directory);
            Audit(http, $"updated mailbox {user.Email}{(hash is null ? "" : " and its password")}");
            return Results.Json(Done);
        });

        api.MapDelete("/users/{id:long}", (long id, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            store.DeleteUser(id);
            Audit(http, $"deleted mailbox {user.Email}");
            return Results.Json(Done);
        });

        api.MapPost("/users/{id:long}/webmail/reset", (long id, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            store.ResetWebmailTotp(id);
            TellOfSignInChange(http, store, user, "reset the two-factor sign-in");
            Audit(http, $"reset webmail two-factor sign-in of {user.Email}");
            return Results.Json(Done);
        });

        api.MapPost("/users/{id:long}/aliases", (long id, NewAlias alias, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var address = alias.Alias?.Trim() ?? "";
            if (!MailboxAddress.TryParse(address, out var parsed) || parsed.Address != address || !address.Contains('@'))
                return Fail("Not a valid email address.");
            store.AddAlias(address, id);
            Audit(http, $"added alias {address} to {user.Email}");
            return Results.Json(Done);
        });

        api.MapDelete("/aliases", (string address, HttpContext http, MailStore store) =>
        {
            if (!store.DeleteAlias(address)) return Fail("No such alias.", 404);
            Audit(http, $"deleted alias {address}");
            return Results.Json(Done);
        });

        api.MapPost("/users/{id:long}/devices/{device}/{action}", (long id, string device, string action, HttpContext http, MailStore store) =>
        {
            var done = action switch
            {
                "approve" => store.ApproveDevice(id, device),
                "wipe" => store.SetWipe(id, device, true),
                "unwipe" => store.SetWipe(id, device, false),
                "remove" => store.RemoveDevice(id, device),
                _ => false
            };
            if (!done) return Fail("No such device.", 404);
            Audit(http, $"{action} device {device} of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
    }

    // ---- status, settings, queue, DNS, logs and backup ----

    private static void MapSystem(RouteGroupBuilder api)
    {
        api.MapGet("/dashboard", async (HttpContext http, ServerOptions options, MailStore store, CertificateProvider certificates, AdminControl control, Upgrade.UpdateService updates, ClockCheck clock) =>
        {
            var users = store.Users();
            var usage = users.Select(u => store.Usage(u.Id)).ToList();
            return Results.Json(new
            {
                options.Hostname,
                control.Started,
                mailboxes = users.Count,
                messages = usage.Sum(u => u.Messages),
                bytes = usage.Sum(u => u.Bytes),
                devices = users.Sum(u => store.Devices(u.Id).Count),
                queued = store.QueueSummary().Count,
                certificateExpires = certificates.Leaf.NotAfter.ToUniversalTime(),
                // The computer belongs to the first site; a further one is told nothing about it.
                system = options.IsSite ? null : await SystemInfo.ReadAsync(options, http.RequestAborted),
                advice = Advice(options, store, certificates, updates.Latest, clock.Problem,
                    http.RequestServices.GetRequiredService<VulnerabilityService>().Warning().Count)
            });
        });

        api.MapGet("/settings", (ServerOptions options) =>
        {
            var raw = ConfigFile.ReadRaw(options);
            var hasPassword = raw.Outbound.SmartHostPassword.Length > 0;
            raw.Outbound.SmartHostPassword = ""; // never sent to the browser
            raw.Oidc.ClientSecret = "";
            var hasMaxMindKey = raw.Security.MaxMindLicenseKey.Length > 0;
            raw.Security.MaxMindLicenseKey = "";
            raw.Updates.Token = raw.Backup.Passphrase = raw.Backup.S3.SecretKey = raw.Backup.CopyPassword = raw.Backup.Ftp.Password = "";
            var restartRequired = File.Exists(options.ConfigFile) && NeedsRestart(ConfigFile.Load(options.ConfigFile), options);
            return Results.Json(new { settings = raw, hasSmartHostPassword = hasPassword, hasMaxMindKey, file = options.ConfigFile, restartRequired });
        });

        api.MapPut("/settings", (SettingsUpdate update, HttpContext http, ServerOptions options) =>
        {
            if (update.Settings is not { } next) return Fail("No settings received.");
            var previous = ConfigFile.ReadRaw(options);
            // These are managed elsewhere and cannot be changed from the settings page.
            next.DataDirectory = previous.DataDirectory;
            next.Tls = previous.Tls;
            next.Acme = previous.Acme;
            next.Backup = previous.Backup;
            next.Logging = previous.Logging;
            next.Outbound.DkimKeyFile = previous.Outbound.DkimKeyFile;
            if (next.Outbound.SmartHostPassword.Length == 0 && !update.ClearSmartHostPassword)
                next.Outbound.SmartHostPassword = previous.Outbound.SmartHostPassword;
            if (next.Updates.Token.Length == 0 && !update.ClearUpdateToken) next.Updates.Token = previous.Updates.Token;
            if (next.Oidc.ClientSecret.Length == 0) next.Oidc.ClientSecret = previous.Oidc.ClientSecret;
            next.Security.MaxMindAccountId = next.Security.MaxMindAccountId.Trim();
            next.Security.MaxMindLicenseKey = next.Security.MaxMindAccountId.Length == 0 ? ""
                : next.Security.MaxMindLicenseKey.Trim() is { Length: > 0 } key ? key : previous.Security.MaxMindLicenseKey;
            if (!next.Security.MaxMindAccountId.All(char.IsAsciiDigit)) return Fail("The MaxMind account ID is a number.");
            if (next.Oidc.Enabled && (!Uri.TryCreate(next.Oidc.Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps ||
                                      next.Oidc.ClientId.Trim().Length == 0))
                return Fail("Single sign-on needs the provider's https address and a client id.");
            next.Domains = next.Domains.Select(d => d.Trim().ToLowerInvariant()).Where(d => d.Length > 0).Distinct().ToList();

            var errors = Validate(next, options);
            next.Compliance.JournalMailbox = next.Compliance.JournalMailbox.Trim();
            if (next.Compliance.JournalMailbox.Length > 0 &&
                http.RequestServices.GetRequiredService<MailStore>().FindRecipient(next.Compliance.JournalMailbox) is null)
                errors.Add("The journal mailbox must be a mailbox on this server.");
            var (s, from) = (next.Security, Remote(http));
            var database = s.CountryFile.Length > 0 ? s.CountryFile : options.CountryDatabase;
            var admins = new SignInRules(s.AdminNetworks, s.AdminCountries, database, s.AdminBlockedCountries);
            var mail = new SignInRules(s.WebmailNetworks, s.WebmailCountries, database, s.WebmailBlockedCountries);
            var programs = new SignInRules([], s.MailCountries, database, s.MailBlockedCountries);
            var junked = new SignInRules([], next.Filtering.JunkCountries, database);
            errors.AddRange(new[] { admins.Problem, mail.Problem, programs.Problem, junked.Problem }.OfType<string>().Distinct());
            s.TrustedProxies = s.TrustedProxies.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (s.TrustedProxies.Any(p => p.Contains('/') ? !IPNetwork.TryParse(p, out _) || p.EndsWith("/0") : !IPAddress.TryParse(p, out _)))
                errors.Add("Each trusted proxy is an address such as 192.168.1.10, or a network such as 10.0.0.0/28.");
            if (next.Smtp.MtaSts is not ("off" or "testing" or "enforce")) errors.Add("Choose an MTA-STS mode.");
            next.Time.Server = next.Time.Server.Trim();
            if (next.Time.Server.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(next.Time.Server, @"^[A-Za-z0-9.\-]{1,253}(:\d{1,5})?$"))
                errors.Add("The time server is a name or address, such as pool.ntp.org.");
            if (s.SignInAlerts is not ("web" or "all" or "off")) errors.Add("Choose when to tell about new sign-ins.");
            if (errors.Count == 0 && !admins.Allows(from))
                errors.Add($"These limits would shut you out: you are connected from {from}. Add it first.");
            if (errors.Count > 0) return Fail(string.Join(" ", errors));
            var store = http.RequestServices.GetRequiredService<MailStore>();
            var admin = http.RequestServices.GetRequiredService<AdminSessions>().Find(http.Request.Cookies[Cookie]);
            if (store.AdminRole(admin ?? "") != "full" && OnlyFullMayChange(ConfigFile.ReadRaw(options), next))
                return Fail("Only a full administrator can change sign-in services, the directory, journaling, updates or who may reach these pages.", 403);
            ConfigFile.Save(options.ConfigFile, next);
            Audit(http, "saved settings");
            return Results.Json(Done);
        });

        api.MapPost("/restart", (HttpContext http, AdminControl control) =>
        {
            Audit(http, "restarted the server");
            control.Restart();
            return Results.Json(Done);
        });

        api.MapGet("/queue", (MailStore store) => Results.Json(store.QueueSummary()
            .Select(q => new { q.Id, q.Sender, q.Recipient, q.Attempts, q.Error })));
        api.MapPost("/queue/{id:long}/retry", (long id, MailStore store) => { store.RetryNow(id); return Results.Json(Done); });
        api.MapDelete("/queue/{id:long}", (long id, HttpContext http, MailStore store) =>
        {
            store.Dequeue(id);
            Audit(http, $"removed queued message {id}");
            return Results.Json(Done);
        });

        api.MapPost("/test-mail", (TestMail test, HttpContext http, ServerOptions options, MailStore store, Delivery delivery) =>
        {
            var to = test.To?.Trim() ?? "";
            if (!MailboxAddress.TryParse(to, out var recipient) || !to.Contains('@')) return Fail("Enter a valid address.");
            var domain = options.Domains.FirstOrDefault() ?? options.Hostname;
            using var message = new MimeMessage();
            message.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{domain}"));
            message.To.Add(recipient);
            message.Subject = "Test message";
            message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(domain);
            message.Body = new TextPart("plain") { Text = $"This is a test from {options.Hostname}.\r\n" };
            using var ms = new MemoryStream();
            message.WriteCrlf(ms);
            delivery.Route($"postmaster@{domain}", [recipient.Address], ms.ToArray(), fromServer: true);
            Audit(http, $"sent a test message to {recipient.Address}");
            return Results.Json(new { local = store.FindRecipient(recipient.Address) is not null });
        });

        api.MapGet("/dns", (ServerOptions options, MailStore store) =>
        {
            var (records, hasDkim) = DnsRecords(options, ReportsMailbox(store));
            return Results.Json(new { options.Hostname, records, hasDkim, smartHost = options.Outbound.SmartHost });
        });
        // Asked separately: looking the records up takes a moment, and the list need not wait for it.
        api.MapGet("/dns/check", async (ServerOptions options, MailStore store, Mail.DnsLookup dns, CancellationToken stop) =>
            Results.Json(await DnsRecordCheck.RunAsync(DnsRecords(options, ReportsMailbox(store)).Records, options.Hostname, dns, stop)));

        api.MapPost("/dkim", (HttpContext http, ServerOptions options) =>
        {
            var raw = ConfigFile.ReadRaw(options);
            var path = Path.Combine(options.DataDirectory, "dkim.pem");
            if (File.Exists(path)) return Fail("A DKIM key already exists.", 409);
            using var key = RSA.Create(2048);
            PrivateFile.Write(path, System.Text.Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
            if (raw.Outbound.DkimSelector.Length == 0) raw.Outbound.DkimSelector = "mail";
            raw.Outbound.DkimKeyFile = path;
            ConfigFile.Save(options.ConfigFile, raw);
            // The outbound worker reads these each time, so signing starts at once.
            options.Outbound.DkimSelector = raw.Outbound.DkimSelector;
            options.Outbound.DkimKeyFile = path;
            Audit(http, "generated a DKIM key");
            return Results.Json(Done);
        });

        api.MapGet("/logs", (string? kind, string? level, string? q, LogBuffer logs) => Results.Json(new
        {
            capture = logs.Level.ToString(),
            keepDays = logs.KeepDays,
            folder = logs.Folder,
            files = logs.Files().Select(f => new { name = f.Name, size = f.Length }),
            entries = logs.Recent(kind, Enum.TryParse<LogLevel>(level, true, out var least) ? least : LogLevel.Trace, q)
        }));

        // Only names from the list are opened, so no other file can be asked for.
        api.MapGet("/logs/files/{name}", (string name, HttpContext http, LogBuffer logs) =>
        {
            if (logs.Files().FirstOrDefault(f => f.Name == name) is not { } file) return Fail("No such log file.", 404);
            Audit(http, $"downloaded {file.Name}");
            return Results.File(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                "text/plain", file.Name);
        });

        api.MapGet("/storage", (ServerOptions options) =>
            Results.Ok(new { version = StorageLocations.Version, locations = StorageLocations.List(options) }));

        api.MapGet("/connection-test", async (HttpContext http, ConnectionTest test) =>
        {
            Audit(http, "ran the connection test");
            return Results.Json(await test.RunAsync(http.RequestAborted));
        });

        api.MapPost("/logs/level", (LogLevelChange change, HttpContext http, ServerOptions options, LogBuffer logs) =>
        {
            if (!Enum.TryParse<LogLevel>(change.Level, true, out var level) || !LogBuffer.Levels.Contains(level))
                return Fail("Choose Error, Warning, Information or Debug.");
            var days = change.KeepDays ?? logs.KeepDays;
            if (days is < 0 or > 365) return Fail("Keep log files for 0 to 365 days.");
            var saved = ConfigFile.ReadRaw(options);
            saved.Logging.Level = level.ToString();
            ConfigFile.Save(options.ConfigFile, saved);
            options.Logging.Level = level.ToString();
            saved = ConfigFile.ReadRaw(options);
            saved.Logging.KeepDays = options.Logging.KeepDays = logs.KeepDays = days;
            ConfigFile.Save(options.ConfigFile, saved);
            logs.Level = level;
            Audit(http, $"set the log level to {level}, keeping files for {days} day(s)");
            return Results.Json(Done);
        });

        api.MapGet("/logs/forward", (ServerOptions options, SyslogForwarder forwarder) => Results.Json(new
        {
            options.Logging.Syslog.Host, options.Logging.Syslog.Port, options.Logging.Syslog.Transport,
            forwarder.Problem, forwarder.LastSent
        }));

        api.MapPut("/logs/forward", (LogForwardChange change, HttpContext http, ServerOptions options, SyslogForwarder forwarder) =>
        {
            if (options.IsSite) return Fail("That concerns the whole server, which the super administrator looks after.", 403);
            var host = change.Host?.Trim() ?? "";
            if (host.Length > 0 && Uri.CheckHostName(host) == UriHostNameType.Unknown) return Fail("Enter the collector's name or address.");
            if (change.Port is < 1 or > 65535) return Fail("Enter a port from 1 to 65535.");
            if (change.Transport is not ("udp" or "tcp" or "tls")) return Fail("Choose UDP, TCP or TLS.");
            var wanted = new SyslogOptions { Host = host, Port = change.Port, Transport = change.Transport };
            var saved = ConfigFile.ReadRaw(options);
            saved.Logging.Syslog = wanted;
            ConfigFile.Save(options.ConfigFile, saved);
            options.Logging.Syslog = wanted;
            forwarder.Configure(wanted, options.Hostname);
            Audit(http, host.Length > 0 ? $"set the log to be sent to {host}:{change.Port} over {change.Transport}" : "stopped sending the log elsewhere");
            return Results.Json(Done);
        });

        api.MapGet("/backup", (HttpContext http, ServerOptions options, MailStore store) =>
        {
            var file = Path.Combine(options.DataDirectory, $"backup-{Guid.NewGuid():N}.db");
            store.Backup(file);
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.DeleteOnClose);
            Audit(http, "downloaded a database backup");
            return Results.File(stream, "application/octet-stream", $"mail-{DateTime.UtcNow:yyyyMMdd-HHmm}.db");
        });
    }

    private static bool NeedsRestart(ServerOptions saved, ServerOptions running)
    {
        // Certificate and DKIM changes are applied as they are made, so they match already.
        static string Text(ServerOptions o) => System.Text.Json.JsonSerializer.Serialize(o);
        var current = ConfigFile.Clone(running);
        current.DataDirectory = saved.DataDirectory;
        return Text(saved) != Text(current);
    }

    private static List<string> Validate(ServerOptions next, ServerOptions running)
    {
        var errors = new List<string>();
        void Check(bool ok, string message) { if (!ok) errors.Add(message); }
        bool IsName(string name) => Uri.CheckHostName(name) == UriHostNameType.Dns;

        Check(IsName(next.Hostname), "Server name is not a valid host name.");
        Check(next.Domains.All(IsName), "A mail domain is not valid.");
        Check(next.MaxMessageBytes is >= 1024 * 1024 and <= 200 * 1024 * 1024, "Maximum message size must be 1 to 200 MB.");
        Check(next.Smtp.MaxConnections is >= 1 and <= 10_000, "SMTP connections must be 1 to 10000.");
        Check(next.Imap.MaxConnections is >= 1 and <= 10_000, "IMAP connections must be 1 to 10000.");
        Check(!next.Ldap.Enabled || Uri.CheckHostName(next.Ldap.Server) != UriHostNameType.Unknown, "Enter the directory server.");
        Check(next.Ldap.Port is >= 1 and <= 65535, "The directory port is not valid.");
        Check(!next.Ldap.Enabled || next.Ldap.BindName.Contains("{email}") || next.Ldap.BindName.Contains("{user}"),
            "The directory sign-in name needs {email} or {user}.");
        Check(next.Filtering.SpamScannerUrl.Length == 0 || Uri.TryCreate(next.Filtering.SpamScannerUrl, UriKind.Absolute, out var spam) &&
            (spam.Scheme == Uri.UriSchemeHttp || spam.Scheme == Uri.UriSchemeHttps), "The spam filter address must start with http:// or https://.");
        Check(next.Filtering.SpamThreshold is >= 0 and <= 1000, "The spam score must be 0 to 1000.");
        next.Filtering.SpamAllow = Tidy(next.Filtering.SpamAllow);
        next.Filtering.SpamBlock = Tidy(next.Filtering.SpamBlock);
        next.Filtering.SpamLanguages = Tidy(next.Filtering.SpamLanguages)?.Select(l => l.ToLowerInvariant()).ToList();
        Check((next.Filtering.SpamAllow?.Count ?? 0) <= 1000 && (next.Filtering.SpamBlock?.Count ?? 0) <= 1000, "A spam list is too long.");
        Check(next.Filtering.SpamLanguages?.All(l => l.Length is 2 or 3 && l.All(char.IsAsciiLetter)) != false,
            "Give languages as two-letter codes, such as en or fr.");
        Check(!next.Antivirus.Enabled || next.Antivirus.Host.Length > 0 && next.Antivirus.Port is > 0 and < 65536,
            "Virus scanning needs the scanner's computer name and port.");
        Check(next.Filtering.RecoverableDays is >= 0 and <= 365, "Recovery days must be 0 to 365.");
        Check(next.Filtering.DeleteMailAfterDays is >= 0 and <= 36500, "The retention period must be 0 to 36500 days.");
        Check(next.Addresses.CatchAll.All(r => System.Text.RegularExpressions.Regex.IsMatch(r, @"^[^@=\s]+=[^@=\s]+@[^@=\s]+$")),
            "Give each catch-all as domain=mailbox, such as example.com=info@example.com.");
        Check(next.Monitoring.Token.Length is 0 or >= 20, "Make the monitoring token at least 20 characters.");
        next.Monitoring.PublicAddressUrl = next.Monitoring.PublicAddressUrl.Trim();
        Check(next.Monitoring.PublicAddressUrl.Length == 0 || Uri.TryCreate(next.Monitoring.PublicAddressUrl, UriKind.Absolute, out var asked) &&
            asked.Scheme == Uri.UriSchemeHttps, "The public address service must be an https address, or empty.");
        Check(next.Filtering.Blocklists.All(z => System.Text.RegularExpressions.Regex.IsMatch(z, @"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$")), "Give blocklists as names such as zen.spamhaus.org.");
        Check(next.Filtering.QuotaWarningPercent is >= 0 and <= 100, "The quota warning must be 0 to 100 percent.");
        Check(next.Webmail.SetupChances is >= 1 and <= 20, "Webmail setup chances must be 1 to 20.");
        Check(next.Security.MaxAuthFailures is >= 3 and <= 1000, "Failed sign-ins before lockout must be 3 to 1000.");
        Check(next.Security.LockoutMinutes is >= 1 and <= 1440, "Lockout must be 1 to 1440 minutes.");
        Check(StaySignedIn.Choices.Contains(next.Security.MaxStayAdminMinutes) && StaySignedIn.Choices.Contains(next.Security.MaxStayWebmailMinutes),
            "Choose the longest sign-in from the list.");
        Check(next.Outbound.SmartHost.Length == 0 || Uri.CheckHostName(next.Outbound.SmartHost) != UriHostNameType.Unknown, "Smart host is not valid.");
        Check(next.Outbound.SmartHostPort is >= 1 and <= 65535, "Smart host port is not valid.");
        Check(next.Outbound.DnsServer.Length == 0 || IPAddress.TryParse(next.Outbound.DnsServer, out _), "DNS server must be an IP address.");
        Check(next.Outbound.DkimSelector.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'), "DKIM selector is not valid.");
        Check(next.Admin.Port != 0, "The administration port cannot be disabled here.");
        Check(next.Http.HttpsPort != 0 || next.Http.HttpPort != 0, "Enable an HTTPS or HTTP port for phones.");

        var listeners = new (string Label, string Address, int Port, int Running, string RunningAddress)[]
        {
            ("HTTPS", next.Http.Address, next.Http.HttpsPort, running.Http.HttpsPort, running.Http.Address),
            ("HTTP", next.Http.Address, next.Http.HttpPort, running.Http.HttpPort, running.Http.Address),
            ("SMTP", next.Smtp.Address, next.Smtp.Port, running.Smtp.Port, running.Smtp.Address),
            ("Submission", next.Smtp.Address, next.Smtp.SubmissionPort, running.Smtp.SubmissionPort, running.Smtp.Address),
            ("IMAP", next.Imap.Address, next.Imap.Port, running.Imap.Port, running.Imap.Address),
            ("IMAP over TLS", next.Imap.Address, next.Imap.TlsPort, running.Imap.TlsPort, running.Imap.Address),
            ("POP3", next.Imap.Address, next.Imap.Pop3Port, running.Imap.Pop3Port, running.Imap.Address),
            ("POP3 over TLS", next.Imap.Address, next.Imap.Pop3TlsPort, running.Imap.Pop3TlsPort, running.Imap.Address),
            ("ManageSieve", next.Imap.Address, next.Sieve.Port, running.Sieve.Port, running.Imap.Address),
            ("Administration", next.Admin.Address, next.Admin.Port, running.Admin.Port, running.Admin.Address)
        };
        var ours = listeners.Select(l => l.Running).Where(p => p > 0).ToHashSet();
        foreach (var l in listeners)
        {
            if (!IPAddress.TryParse(l.Address, out var address)) errors.Add($"{l.Label} listen address is not an IP address.");
            else if (l.Port is < 0 or > 65535) errors.Add($"{l.Label} port is out of range.");
            else if (l.Port != 0 && !ours.Contains(l.Port))
            {
                // Catch a port that is taken before it stops the server from starting.
                try
                {
                    var probe = new TcpListener(address, l.Port);
                    probe.Start();
                    probe.Stop();
                }
                catch (SocketException ex) { errors.Add($"{l.Label} port {l.Port} is unavailable: {ex.Message}"); }
            }
        }
        foreach (var clash in listeners.Where(l => l.Port > 0).GroupBy(l => l.Port).Where(g => g.Count() > 1))
            errors.Add($"Port {clash.Key} is used more than once.");
        return errors.Distinct().ToList();
    }

    private static List<object> Advice(ServerOptions options, MailStore store, CertificateProvider certificates, Upgrade.Release? latest,
        string? clockProblem, int vulnerable)
    {
        var list = new List<object>();
        void Add(string level, string page, string text) => list.Add(new { level, page, text });
        var leaf = certificates.Leaf;
        var days = (leaf.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays;

        if (Upgrade.UpdateService.Newer(latest)) Add("info", "updates", $"Version {latest!.Version} is available.");
        if (clockProblem is not null) Add("danger", "clock", clockProblem);
        if (days < 0) Add("danger", "certificate", "The TLS certificate has expired.");
        else if (days < 21) Add("warning", "certificate", $"The TLS certificate expires in {(int)days} days.");
        if (leaf.Subject == leaf.Issuer) Add("warning", "certificate", "Using a self-signed certificate. Most phones will refuse it.");
        else if (!leaf.MatchesHostname(options.Hostname)) Add("danger", "certificate", $"The certificate does not cover {options.Hostname}.");
        if (options.Acme.Enabled && certificates.Leaf.Subject == certificates.Leaf.Issuer)
            Add("danger", "certificate", "Automatic certificates are on but none has been issued yet.");
        if (options.Hostname == "localhost") Add("warning", "settings", "Set the server's public DNS name.");
        if (options.Domains.Count == 0) Add("warning", "settings", "Add the mail domains this server receives for.");
        if (store.Users().Count == 0) Add("warning", "users", "Create the first mailbox.");
        if (options.Outbound.DkimKeyFile.Length == 0) Add("info", "dns", "Set up DKIM so other servers trust your mail.");
        if (options.Http.AllowInsecureAuth || options.Smtp.AllowInsecureAuth || options.Imap.AllowInsecureAuth)
            Add("danger", "network", "Passwords are accepted without encryption.");
        if (options.Ldap.Enabled && !options.Ldap.Tls)
            Add("danger", "signin", "Directory passwords are sent without encryption.");
        if (store.Admins().Any(a => store.Security(a).Secret.Length == 0))
            Add("warning", "account", "Turn on two-factor sign-in for every administrator.");
        if (!options.Backup.Full.Enabled)
            Add("warning", "backups", "Schedule automatic backups.");
        if (!options.Security.RequireProvisioning) Add("warning", "security", "Provisioning is off, so phones cannot be remotely wiped.");
        if (!options.IsSite && FirewallRequest.Exposed(options))
            Add(ExposureAcknowledged(options, store) is null ? "warning" : "info", "network",
                "This administration page is reachable from outside this computer. Limit who may use it under Settings, Security or Country filtering.");
        if (vulnerable > 0)
            Add("danger", "cve", $"{vulnerable} component(s) in use have known vulnerabilities.");
        if (options.Filtering.SpamScannerUrl.Length == 0)
            Add("info", options.IsSite ? "settings" : "modules", options.Filtering.SenderChecks == SenderCheckMode.Off
                ? "Spam Scanner is not set up, and SPF, DKIM and DMARC checks are off: incoming mail is not filtered for spam."
                : "Spam Scanner is not set up, so incoming mail is not filtered for spam. SPF, DKIM and DMARC are still checked.");
        return list;
    }

    private static (List<DnsRecord> Records, bool HasDkim) DnsRecords(ServerOptions options, string? reports)
    {
        string? publicKey = null;
        if (options.Outbound.DkimKeyFile.Length > 0 && File.Exists(options.Outbound.DkimKeyFile))
        {
            try
            {
                using var key = RSA.Create();
                key.ImportFromPem(File.ReadAllText(options.Outbound.DkimKeyFile));
                publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException) { }
        }
        var records = options.Domains.SelectMany(domain =>
        {
            var list = new List<DnsRecord>
            {
                new(domain, "MX", $"10 {options.Hostname}."),
                new("autodiscover." + domain, "CNAME", options.Hostname + "."),
                new("autoconfig." + domain, "CNAME", options.Hostname + "."),
                new("_imaps._tcp." + domain, "SRV", $"0 1 {options.Imap.TlsPort} {options.Hostname}."),
                new("_submission._tcp." + domain, "SRV", $"0 1 {options.Smtp.SubmissionPort} {options.Hostname}."),
                new("_caldavs._tcp." + domain, "SRV", $"0 1 {options.Http.HttpsPort} {options.Hostname}."),
                new("_carddavs._tcp." + domain, "SRV", $"0 1 {options.Http.HttpsPort} {options.Hostname}."),
                new(domain, "TXT", "v=spf1 mx -all"),
                new("_dmarc." + domain, "TXT", "v=DMARC1; p=quarantine" + (reports is null ? "" : $"; rua=mailto:{reports}"))
            };
            if (Mail.MtaSts.Policy(options) is { } policy)
            {
                list.Add(new("mta-sts." + domain, "CNAME", options.Hostname + "."));
                list.Add(new("_mta-sts." + domain, "TXT", $"v=STSv1; id={Mail.MtaSts.Id(policy)}"));
            }
            if (reports is not null) list.Add(new("_smtp._tls." + domain, "TXT", $"v=TLSRPTv1; rua=mailto:{reports}"));
            if (publicKey is not null)
                list.Add(new($"{options.Outbound.DkimSelector}._domainkey.{domain}", "TXT", $"v=DKIM1; k=rsa; p={publicKey}"));
            return list;
        }).ToList();
        // The name everything else points at needs an address of its own.
        if (records.Count > 0) records.Insert(0, new(options.Hostname, "A", "This server's public address (AAAA too for IPv6)"));
        return (records, publicKey is not null);
    }

    // ---- certificates ----

    private static void MapCertificates(RouteGroupBuilder api)
    {
        api.MapGet("/certificate", (CertificateProvider provider, ServerOptions options, Acme.AcmeService acme) =>
        {
            var leaf = provider.Leaf;
            return Results.Json(new
            {
                subject = leaf.Subject,
                issuer = leaf.Issuer,
                names = leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()),
                notBefore = leaf.NotBefore.ToUniversalTime(),
                notAfter = leaf.NotAfter.ToUniversalTime(),
                thumbprint = leaf.GetCertHashString(HashAlgorithmName.SHA256),
                selfSigned = leaf.Subject == leaf.Issuer,
                file = options.Tls.CertificateFile.Length > 0 ? options.Tls.CertificateFile : provider.SelfSignedFile,
                suggestedNames = provider.Names(),
                pendingRequest = File.Exists(PendingKey(options)),
                acme = new
                {
                    options.Acme.Enabled, options.Acme.AgreeToTerms, options.Acme.Email, names = acme.Names(), options.Acme.HttpPort,
                    directory = options.Acme.DirectoryUrl == AcmeOptions.Production ? "production"
                        : options.Acme.DirectoryUrl == AcmeOptions.Staging ? "staging" : "custom",
                    acme.LastError, acme.LastAttempt
                }
            });
        });

        api.MapGet("/certificate/download", (CertificateProvider provider) => Results.File(
            provider.Leaf.Export(X509ContentType.Cert), "application/pkix-cert", "server.cer"));

        api.MapPost("/certificate/upload", (CertificateUpload upload, HttpContext http, CertificateProvider provider, ServerOptions options) =>
        {
            X509Certificate2Collection certificates;
            if (!string.IsNullOrEmpty(upload.Pfx))
                certificates = X509CertificateLoader.LoadPkcs12Collection(Convert.FromBase64String(upload.Pfx), upload.Password,
                    X509KeyStorageFlags.Exportable);
            else
            {
                if (string.IsNullOrWhiteSpace(upload.CertificatePem)) return Fail("Choose a certificate file.");
                var key = upload.KeyPem;
                var fromRequest = string.IsNullOrWhiteSpace(key);
                if (fromRequest)
                {
                    if (!File.Exists(PendingKey(options))) return Fail("Choose the private key file.");
                    key = File.ReadAllText(PendingKey(options));
                }
                certificates = CertificateProvider.FromPem(upload.CertificatePem, key!);
                if (fromRequest) File.Delete(PendingKey(options));
            }
            var leaf = certificates.FirstOrDefault(c => c.HasPrivateKey);
            if (leaf is null) return Fail("No private key was included.");
            if (leaf.NotAfter.ToUniversalTime() < DateTime.UtcNow) return Fail("That certificate has already expired.");

            provider.Install(certificates);
            Audit(http, $"installed the certificate {leaf.Subject}");
            return Results.Json(Done);
        });

        api.MapPost("/certificate/self-signed", (HttpContext http, CertificateProvider provider, ServerOptions options) =>
        {
            provider.CreateSelfSigned();
            provider.Use("");
            Audit(http, "generated a self-signed certificate");
            return Results.Json(Done);
        });

        api.MapPost("/certificate/request", (HttpContext http, CertificateProvider provider, ServerOptions options) =>
        {
            using var key = RSA.Create(2048);
            var pem = CertificateProvider.Request(key, provider.Names()).CreateSigningRequestPem();
            PrivateFile.Write(PendingKey(options), System.Text.Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
            Audit(http, "created a certificate signing request");
            return Results.Json(new { pem });
        });
    }

    private static string PendingKey(ServerOptions options) => Path.Combine(options.DataDirectory, "request.key");
}
