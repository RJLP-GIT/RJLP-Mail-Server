using System.Net;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Smtp;
using RJLP.MailServer.Storage;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace RJLP.MailServer;

/// <summary>Assembles the server: listeners, services and routes.</summary>
public static class ServerHost
{
    /// <summary>Path of the SQLite database.</summary>
    public static string DatabaseFile(ServerOptions options) => Path.Combine(options.DataDirectory, "mail.db");

    /// <summary>Builds, but does not start, a server for these settings.</summary>
    public static WebApplication Build(ServerOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Host.UseWindowsService().UseSystemd();
        // Request logs would record user names from query strings on every call.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var certificates = new CertificateProvider(options);
        var logs = new LogBuffer();
        if (Enum.TryParse<LogLevel>(options.Logging?.Level, true, out var level) && LogBuffer.Levels.Contains(level)) logs.Level = level;
        logs.Folder = Path.Combine(options.DataDirectory, "logs");
        logs.KeepDays = options.Logging?.KeepDays ?? 14;
        builder.Logging.AddProvider(logs);
        // The web interface's log does its own level filtering, so that the level can change without a restart.
        builder.Logging.AddFilter<LogBuffer>(null, LogLevel.Trace);
        builder.Logging.AddFilter<LogBuffer>("Microsoft", LogLevel.Warning);
        // Failed TLS handshakes are what explains a program that "cannot connect", so those are kept at Debug.
        builder.Logging.AddFilter<LogBuffer>("Microsoft.AspNetCore.Server.Kestrel.Https", LogLevel.Debug);
        var tls = new TlsHandshakeCallbackOptions
        {
            OnConnection = _ => ValueTask.FromResult(new System.Net.Security.SslServerAuthenticationOptions
            {
                ServerCertificateContext = certificates.Context
            })
        };
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Base64 and WBXML framing make requests somewhat larger than the message inside.
            kestrel.Limits.MaxRequestBodySize = options.MaxMessageBytes * 2L;
            var address = IPAddress.Parse(options.Http.Address);
            // A port of 0 disables a listener; a negative port picks a free one (used by tests).
            if (options.Http.HttpsPort != 0)
                kestrel.Listen(address, Math.Max(options.Http.HttpsPort, 0), l => l.UseHttps(tls));
            if (options.Http.HttpPort != 0)
                kestrel.Listen(address, Math.Max(options.Http.HttpPort, 0));
            if (options.Admin.Port != 0)
                kestrel.Listen(IPAddress.Parse(options.Admin.Address), Math.Max(options.Admin.Port, 0), l =>
                {
                    // Mark the connection so that administration routes answer on this listener only.
                    l.Use(next => connection =>
                    {
                        connection.Features.Get<IConnectionItemsFeature>()!.Items[AdminApi.ConnectionMarker] = true;
                        return next(connection);
                    });
                    l.UseHttps(tls);
                });
        });

        var services = builder.Services;
        services.AddSingleton(options);
        services.AddSingleton(certificates);
        services.AddSingleton(logs);
        services.AddSingleton<AdminSessions>();
        services.AddSingleton<WebmailSessions>();
        services.AddSingleton<AdminControl>();
        services.AddSingleton<Acme.AcmeService>();
        services.AddHostedService(p => p.GetRequiredService<Acme.AcmeService>());
        services.AddSingleton(_ => new MailStore(DatabaseFile(options)) { RecoveryDays = options.Filtering.RecoverableDays });
        services.AddSingleton<DnsLookup>();
        services.AddSingleton<ArcSealing>();
        services.AddSingleton<TlsReporting>();
        services.AddSingleton<SignInLog>();
        services.AddSingleton<Passkeys>();
        services.AddSingleton<SenderChecks>();
        services.AddSingleton<InboundFilter>();
        services.AddSingleton<Gatekeeper>();
        services.AddSingleton<Migration>();
        services.AddSingleton<CalendarFeeds>();
        services.AddSingleton<Bookings>();
        services.AddSingleton<PasswordResets>();
        services.AddSingleton<OidcService>();
        services.AddHostedService<AttachmentIndexer>();
        services.AddHostedService(p => p.GetRequiredService<CalendarFeeds>());
        services.AddHostedService(p => p.GetRequiredService<Migration>());
        services.AddSingleton<JunkDigest>();
        services.AddHostedService(p => p.GetRequiredService<JunkDigest>());
        services.AddSingleton<Authenticator>();
        services.AddSingleton<Antivirus>();
        services.AddSingleton<ModuleControl>();
        services.AddSingleton<Upgrade.UpdateService>();
        services.AddHostedService(p => p.GetRequiredService<Upgrade.UpdateService>());
        services.AddSingleton<Delivery>();
        services.AddSingleton<Calendaring.Meetings>();
        services.AddSingleton<Backup.BackupService>();
        services.AddHostedService(p => p.GetRequiredService<Backup.BackupService>());
        services.AddSingleton<Backup.BackupBrowser>();
        services.AddHostedService(p => p.GetRequiredService<Backup.BackupBrowser>());
        services.AddSingleton<ChangeNotifier>();
        services.AddSingleton<SyncHandler>();
        services.AddSingleton<FolderHandler>();
        services.AddSingleton<ItemHandler>();
        services.AddSingleton<CollaborationHandler>();
        services.AddSingleton<ComposeHandler>();
        services.AddSingleton<PingHandler>();
        services.AddSingleton<ProvisionHandler>();
        services.AddSingleton<EasEndpoint>();
        services.AddSingleton<Mapi.MapiEndpoint>();
        services.AddSingleton<Mapi.MapiTrace>();
        services.AddSingleton<CleanupService>();
        services.AddHostedService(p => p.GetRequiredService<CleanupService>());
        services.AddSingleton<Dav.DavEndpoint>();
        services.AddSingleton<ConnectionTest>();
        services.AddSingleton<Imap.ImapServer>();
        services.AddHostedService(p => p.GetRequiredService<Imap.ImapServer>());
        services.AddSingleton<Sieve.ManageSieveServer>();
        services.AddHostedService(p => p.GetRequiredService<Sieve.ManageSieveServer>());
        services.AddSingleton<SmtpServer>();
        services.AddHostedService(p => p.GetRequiredService<SmtpServer>());
        services.AddHostedService<OutboundWorker>();
        services.AddSingleton<ClockCheck>();
        services.AddHostedService(p => p.GetRequiredService<ClockCheck>());
        services.AddSingleton<AlertService>();
        services.AddHostedService(p =>
        {
            var alerts = p.GetRequiredService<AlertService>();
            p.GetRequiredService<Delivery>().VirusFound = (user, virus) =>
            {
                // From a mailbox of this server it may mean an infected computer or a stolen password.
                if (user is not null)
                    alerts.Raise(new Alert($"virus.{user.Id}", "A virus was stopped on its way out",
                        $"{user.Email} tried to send {virus}. Check that person's computer and change the password."));
            };
            p.GetRequiredService<Delivery>().LimitReached = user => alerts.Raise(new Alert($"limit.{user.Id}",
                "A mailbox reached its sending limit", $"{user.Email} was stopped from sending more. If this was not expected, change its password."));
            return alerts;
        });
        services.AddSingleton<PushService>();
        services.AddHostedService(p =>
        {
            var push = p.GetRequiredService<PushService>();
            p.GetRequiredService<Delivery>().Delivered = push.NewMail;
            return push;
        });
        services.AddSingleton<FollowUps>();
        services.AddHostedService(p => p.GetRequiredService<FollowUps>());
        services.AddSingleton<ScheduledSender>();
        services.AddHostedService(p => p.GetRequiredService<ScheduledSender>());

        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(logs.CloseFile);
        app.Use(LogRequestsAsync);
        app.Use((HttpContext http, RequestDelegate next) =>
        {
            TraceOrigin.From(http.Connection.RemoteIpAddress);
            return next(http);
        });
        app.Use(app.Services.GetRequiredService<Mapi.MapiTrace>().Invoke);
        AdminApi.Map(app);
        // For uptime monitors: answers 200 while the server can read its database and has room to write. Says no more.
        app.MapMethods("/healthz", ["GET", "HEAD"], (MailStore store) => Healthy(store, options)
            ? Results.Text("ok") : Results.Text("unavailable", statusCode: 503));
        // The links of the junk summary. Opening one only asks; mail programs and scanners follow links by themselves.
        app.MapGet("/calendars/{token}.ics", (string token, CalendarFeeds feeds, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return feeds.Export(token) is { } text ? Results.Text(text, "text/calendar; charset=utf-8") : Results.NotFound();
        });

        BookingSite.Map(app);
        PasswordResetSite.Map(app, options);
        MetricsSite.Map(app);

        app.MapGet("/junk/release/{user:long}/{message:long}/{code}", (long user, long message, string code, HttpContext http, JunkDigest digest) =>
            digest.Find(user, message, code) is { } found
                ? PublicPage.Show(http, "Move to Inbox", $"<p>From: {PublicPage.E(found.From)}<br>Subject: {PublicPage.E(found.Subject)}</p>" +
                    "<form method=\"post\"><button>Move to my Inbox</button></form>")
                : PublicPage.Show(http, "Not found", "<p>That message is no longer in Junk Email.</p>", 404));
        app.MapPost("/junk/release/{user:long}/{message:long}/{code}", (long user, long message, string code, HttpContext http, JunkDigest digest) =>
            digest.Release(user, message, code)
                ? PublicPage.Show(http, "Moved", "<p>The message is in your Inbox.</p>")
                : PublicPage.Show(http, "Not found", "<p>That message is no longer in Junk Email.</p>", 404));
        const string eas = "/Microsoft-Server-ActiveSync";
        app.MapMethods(eas, ["OPTIONS"], (HttpContext http, EasEndpoint endpoint) => endpoint.OptionsAsync(http));
        app.MapPost(eas, (HttpContext http, EasEndpoint endpoint) => endpoint.PostAsync(http));
        // Used when the plain HTTP listener is on the challenge port; otherwise AcmeService listens itself.
        app.MapGet(Mail.MtaSts.Path, (HttpContext http) =>
            http.Request.Host.Host.StartsWith("mta-sts.", StringComparison.OrdinalIgnoreCase) && Mail.MtaSts.Policy(options) is { } policy
                ? Results.Text(policy, "text/plain") : Results.NotFound());
        app.MapGet("/.well-known/acme-challenge/{token}", (string token, Acme.AcmeService acme) =>
            acme.Answer(token) is { } answer ? Results.Text(answer) : Results.NotFound());
        foreach (var path in new[] { "/mail/config-v1.1.xml", "/.well-known/autoconfig/mail/config-v1.1.xml" })
            app.MapGet(path, () => ClientSetup.Thunderbird(options) is { } xml ? Results.Text(xml, "text/xml") : Results.NotFound());
        // Programs post their request; a browser, or someone checking the address, gets an answer that says it is there.
        // Files sent as links, and the page that tells someone how to add their mailbox to a phone.
        app.MapMethods("/files/{token}/{*name}", ["GET", "HEAD"], (string token, HttpContext http, MailStore store) =>
            AdminApi.Download(token, http, store, options));
        app.MapGet("/setup", (HttpContext http, string? email) => DeviceSetup.Page(http, email, options));
        app.MapGet("/setup/iphone.mobileconfig", (string? email, ILoggerFactory logs) => DeviceSetup.Profile(email, options, certificates, logs));
        app.MapGet("/autodiscover/autodiscover.xml", (HttpContext http) => http.Request.IsHttps
            ? Results.Text(Autodiscover.Invalid, "text/xml")
            // Outlook tries plain HTTP to be told where the secure address is.
            : Results.Redirect($"https://{http.Request.Host.Host}{(options.Http.HttpsPort is 443 or <= 0 ? "" : ":" + options.Http.HttpsPort)}/autodiscover/autodiscover.xml"));
        app.MapPost("/autodiscover/autodiscover.xml", (HttpContext http, Authenticator auth) =>
            Autodiscover.HandleAsync(http, options, auth));
        foreach (var path in new[] { Mapi.MapiEndpoint.MailboxPath, Mapi.MapiEndpoint.AddressBookPath })
            app.Map(path + "/{**rest}", (HttpContext http, Mapi.MapiEndpoint mapi) => mapi.HandleAsync(http));
        app.MapPost(Mapi.ExchangeWebServices.Path, (HttpContext http, Authenticator auth, MailStore store) =>
            Mapi.ExchangeWebServices.HandleAsync(http, options, auth, store));
        app.MapMethods("/OAB/{list}/{file}", ["GET", "HEAD"], (string list, string file, HttpContext http, Authenticator auth, MailStore store) =>
            Mapi.OfflineAddressBook.HandleAsync(http, options, auth, store, list, file));
        app.MapMethods("/dav/{**path}", Dav.DavEndpoint.Methods, (HttpContext http, Dav.DavEndpoint dav) => dav.HandleAsync(http));
        // How CalDAV and CardDAV clients find the address above from a server name alone (RFC 6764).
        foreach (var path in new[] { "/.well-known/caldav", "/.well-known/carddav" })
            app.MapMethods(path, Dav.DavEndpoint.Methods, () => Results.Redirect("/dav/", permanent: true, preserveMethod: true));
        return app;
    }

    private static bool Healthy(MailStore store, ServerOptions options)
    {
        try
        {
            store.HasAdmins();
            var root = Path.GetPathRoot(Path.GetFullPath(options.DataDirectory));
            return OperatingSystem.IsWindows() && root is not [_, ':', ..] ||
                   new DriveInfo(OperatingSystem.IsWindows() ? root! : Path.GetFullPath(options.DataDirectory)).AvailableFreeSpace > 100L * 1024 * 1024;
        }
        catch (Exception ex) when (ex is Storage.SqliteException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Every request from phones and mail programs, found or not, at the Debug level. The administration pages are
    // left out, as reading the log would fill it. Query strings are not recorded.
    private static async Task LogRequestsAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(AdminApi.ConnectionMarker) == true)
        {
            await next(http);
            return;
        }
        var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Http");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        string? failed = "failed";
        try
        {
            await next(http);
            failed = null;
        }
        catch (Exception e)
        {
            failed = $"failed ({e.GetType().Name})";
            throw;
        }
        finally
        {
            log.LogDebug("{Method} {Scheme}://{Host}{Path} from {Address} ({Agent}) -> {Status} in {Milliseconds} ms",
                http.Request.Method, http.Request.Scheme, Printable(http.Request.Host.Value), Printable(http.Request.Path.Value),
                http.Connection.RemoteIpAddress, Printable(http.Request.Headers.UserAgent),
                (object?)failed ?? http.Response.StatusCode, (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>Text from a client, shortened and without control characters, for the log.</summary>
    internal static string Printable(string? text) => new((text ?? "").Take(200).Where(c => !char.IsControl(c)).ToArray());
}
