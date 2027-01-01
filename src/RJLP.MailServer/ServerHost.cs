using System.Net;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Sites;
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
        var forwarder = new SyslogForwarder();
        forwarder.Configure(options.Logging?.Syslog ?? new SyslogOptions(), options.Hostname);
        logs.Forwarder = forwarder;
        builder.Services.AddSingleton(_ => forwarder);
        builder.Logging.AddProvider(logs);
        // The web interface's log does its own level filtering, so that the level can change without a restart.
        builder.Logging.AddFilter<LogBuffer>(null, LogLevel.Trace);
        builder.Logging.AddFilter<LogBuffer>("Microsoft", LogLevel.Warning);
        // Failed TLS handshakes are what explains a program that "cannot connect", so those are kept at Debug.
        builder.Logging.AddFilter<LogBuffer>("Microsoft.AspNetCore.Server.Kestrel.Https", LogLevel.Debug);
        SiteHost? named = null;
        var tls = new TlsHandshakeCallbackOptions
        {
            OnConnection = c => ValueTask.FromResult(new System.Net.Security.SslServerAuthenticationOptions
            {
                ServerCertificateContext = (named?.ForHost(c.ClientHelloInfo.ServerName)?.Get<CertificateProvider>() ?? certificates).Context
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
            // Behind a load balancer, learn who is really there before anything else is read.
            void Proxied(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions l) => l.Use(next => async connection =>
            {
                try { await Mail.ProxyProtocol.ApplyAsync(connection, options.Security.TrustedProxies); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { return; }
                await next(connection);
            });
            if (options.Http.HttpsPort != 0)
                kestrel.Listen(address, Math.Max(options.Http.HttpsPort, 0), l => { Proxied(l); l.UseHttps(tls); });
            if (options.Http.HttpPort != 0)
                kestrel.Listen(address, Math.Max(options.Http.HttpPort, 0), Proxied);
            if (options.Admin.Port != 0)
                kestrel.Listen(IPAddress.Parse(options.Admin.Address), Math.Max(options.Admin.Port, 0), l =>
                {
                    Proxied(l);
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
        AddServices(services, options, certificates, logs, control: null);
        // Filled in once the first site's services exist; every site can ask it which site an address belongs to.
        SiteHost sites = null!;
        sites = new SiteHost(options, site => SiteServices(site, sites));
        services.AddSingleton(sites);
        named = sites;
        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(logs.CloseFile);
        sites.Load(app.Services, app.Logger);
        app.Lifetime.ApplicationStopping.Register(() => sites.DisposeAsync().AsTask().GetAwaiter().GetResult());
        app.Use((HttpContext http, RequestDelegate next) => SiteRouting.InvokeAsync(http, next, sites));
        app.Use(LogRequestsAsync);
        // Whatever a request changed is on the standby, if there is one, before the answer says it was done.
        var replica = app.Services.GetRequiredService<Replication.Replicator>();
        app.Use((HttpContext http, RequestDelegate next) =>
        {
            var method = http.Request.Method;
            if (replica.Link == Replication.ReplicationLink.InSync && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) &&
                !HttpMethods.IsOptions(method) && !http.Request.Path.StartsWithSegments("/api/ha"))
                http.Response.OnStarting(async () =>
                {
                    if (!await replica.CommittedAsync()) http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                });
            return next(http);
        });
        app.Use((HttpContext http, RequestDelegate next) =>
        {
            TraceOrigin.From(http.Connection.RemoteIpAddress);
            return next(http);
        });
        app.Use((HttpContext http, RequestDelegate next) => http.RequestServices.GetRequiredService<Mapi.MapiTrace>().Invoke(http, next));
        AdminApi.Map(app);
        // For uptime monitors: answers 200 while the server can read its database and has room to write. Says no more.
        app.MapMethods("/healthz", ["GET", "HEAD"], (MailStore store, ServerOptions options) => Healthy(store, options)
            ? Results.Text("ok") : Results.Text("unavailable", statusCode: 503));
        // The links of the junk summary. Opening one only asks; mail programs and scanners follow links by themselves.
        app.MapGet("/calendars/{token}.ics", (string token, CalendarFeeds feeds, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return feeds.Export(token) is { } text ? Results.Text(text, "text/calendar; charset=utf-8") : Results.NotFound();
        });

        BookingSite.Map(app);
        PasswordResetSite.Map(app);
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
        app.MapGet(Mail.MtaSts.Path, (HttpContext http, ServerOptions options) =>
            http.Request.Host.Host.StartsWith("mta-sts.", StringComparison.OrdinalIgnoreCase) && Mail.MtaSts.Policy(options) is { } policy
                ? Results.Text(policy, "text/plain") : Results.NotFound());
        app.MapGet("/.well-known/acme-challenge/{token}", (string token, Acme.AcmeService acme) =>
            acme.Answer(token) is { } answer ? Results.Text(answer) : Results.NotFound());
        foreach (var path in new[] { "/mail/config-v1.1.xml", "/.well-known/autoconfig/mail/config-v1.1.xml" })
            app.MapGet(path, (ServerOptions options) => ClientSetup.Thunderbird(options) is { } xml ? Results.Text(xml, "text/xml") : Results.NotFound());
        // Programs post their request; a browser, or someone checking the address, gets an answer that says it is there.
        // Files sent as links, and the page that tells someone how to add their mailbox to a phone.
        app.MapMethods("/files/{token}/{*name}", ["GET", "HEAD"], (string token, HttpContext http, MailStore store, ServerOptions options) =>
            AdminApi.Download(token, http, store, options));
        app.MapGet("/setup", (HttpContext http, string? email, ServerOptions options) => DeviceSetup.Page(http, email, options));
        app.MapGet("/setup/iphone.mobileconfig", (string? email, ILoggerFactory logs, ServerOptions options, CertificateProvider certificates) =>
            DeviceSetup.Profile(email, options, certificates, logs));
        app.MapGet("/autodiscover/autodiscover.xml", (HttpContext http, ServerOptions options) => http.Request.IsHttps
            ? Results.Text(Autodiscover.Invalid, "text/xml")
            // Outlook tries plain HTTP to be told where the secure address is.
            : Results.Redirect($"https://{http.Request.Host.Host}{(options.Http.HttpsPort is 443 or <= 0 ? "" : ":" + options.Http.HttpsPort)}/autodiscover/autodiscover.xml"));
        app.MapPost("/autodiscover/autodiscover.xml", (HttpContext http, Authenticator auth, ServerOptions options) =>
            Autodiscover.HandleAsync(http, options, auth));
        foreach (var path in new[] { Mapi.MapiEndpoint.MailboxPath, Mapi.MapiEndpoint.AddressBookPath })
            app.Map(path + "/{**rest}", (HttpContext http, Mapi.MapiEndpoint mapi) => mapi.HandleAsync(http));
        app.MapPost(Mapi.ExchangeWebServices.Path, (HttpContext http, Authenticator auth, MailStore store, ServerOptions options) =>
            Mapi.ExchangeWebServices.HandleAsync(http, options, auth, store));
        app.MapMethods("/OAB/{list}/{file}", ["GET", "HEAD"], (string list, string file, HttpContext http, Authenticator auth, MailStore store, ServerOptions options) =>
            Mapi.OfflineAddressBook.HandleAsync(http, options, auth, store, list, file));
        app.MapMethods("/dav/{**path}", Dav.DavEndpoint.Methods, (HttpContext http, Dav.DavEndpoint dav) => dav.HandleAsync(http));
        // How CalDAV and CardDAV clients find the address above from a server name alone (RFC 6764).
        foreach (var path in new[] { "/.well-known/caldav", "/.well-known/carddav" })
            app.MapMethods(path, Dav.DavEndpoint.Methods, () => Results.Redirect("/dav/", permanent: true, preserveMethod: true));
        return app;
    }

    // Everything one site needs. The first site's live in the web application; each further site has a set of its own.
    private static void AddServices(IServiceCollection services, ServerOptions options, CertificateProvider certificates, LogBuffer logs,
        AdminControl? control)
    {
        services.AddSingleton(options);
        services.AddSingleton(certificates);
        services.AddSingleton(logs);
        // Registered first, so that it is the last to stop: whatever is taken on the way down still reaches the standby.
        if (!options.IsSite)
        {
            services.AddSingleton<Replication.Replicator>();
            services.AddHostedService(p => p.GetRequiredService<Replication.Replicator>());
            // Only listens on a server which has taken over from another, to tell that one so.
            services.AddSingleton<Replication.ReplicationListener>();
            services.AddHostedService(p => p.GetRequiredService<Replication.ReplicationListener>());
        }
        services.AddSingleton<AdminSessions>();
        services.AddSingleton<GeoIpService>();
        if (!options.IsSite) services.AddHostedService(p => p.GetRequiredService<GeoIpService>());
        services.AddSingleton<WebmailSessions>();
        if (control is null) services.AddSingleton<AdminControl>();
        else services.AddSingleton(control);
        services.AddSingleton<Acme.AcmeService>();
        services.AddHostedService(p => p.GetRequiredService<Acme.AcmeService>());
        services.AddSingleton(p =>
        {
            var store = new MailStore(DatabaseFile(options), options.DatabaseKey) { RecoveryDays = options.Filtering.RecoverableDays };
            var sites = p.GetService<SiteHost>();
            store.AddressRefused = address =>
            {
                var domain = address[(address.LastIndexOf('@') + 1)..];
                if (options.IsSite)
                    return options.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase) ? null : $"This site's addresses end in @{options.Domains[0]}.";
                return sites?.ForDomain(domain) is { Id.Length: > 0 } ? $"@{domain} belongs to another site." : null;
            };
            return store;
        });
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
        // Upgrades and the clock are matters of the whole server.
        if (!options.IsSite) services.AddHostedService(p => p.GetRequiredService<Upgrade.UpdateService>());
        services.AddSingleton<VulnerabilityService>();
        services.AddSingleton<Upgrade.ComponentUpdater>();
        if (!options.IsSite) services.AddHostedService(p => p.GetRequiredService<VulnerabilityService>());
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
        services.AddSingleton<Pop3.Pop3Server>();
        services.AddHostedService(p => p.GetRequiredService<Pop3.Pop3Server>());
        services.AddSingleton<Sieve.ManageSieveServer>();
        services.AddHostedService(p => p.GetRequiredService<Sieve.ManageSieveServer>());
        services.AddSingleton<SmtpServer>();
        services.AddHostedService(p => p.GetRequiredService<SmtpServer>());
        services.AddHostedService<OutboundWorker>();
        services.AddSingleton<ClockCheck>();
        if (!options.IsSite) services.AddHostedService(p => p.GetRequiredService<ClockCheck>());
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
            if (!options.IsSite) p.GetRequiredService<Replication.Replicator>().Warn = alert => alerts.Raise(alert);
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
    }

    private static IServiceProvider SiteServices(ServerOptions options, SiteHost sites)
    {
        var logs = new LogBuffer { Folder = Path.Combine(options.DataDirectory, "logs"), KeepDays = options.Logging?.KeepDays ?? 14 };
        if (Enum.TryParse<LogLevel>(options.Logging?.Level, true, out var level) && LogBuffer.Levels.Contains(level)) logs.Level = level;
        // One collector for the whole server.
        var forwarder = sites.Main.Get<SyslogForwarder>();
        logs.Forwarder = forwarder;
        var services = new ServiceCollection();
        services.AddSingleton(_ => forwarder);
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Information);
            b.AddConsole();
            b.AddProvider(logs);
            b.AddFilter<LogBuffer>(null, LogLevel.Trace);
            b.AddFilter<LogBuffer>("Microsoft", LogLevel.Warning);
        });
        services.AddSingleton(sites);
        services.AddSingleton(_ => sites.Main.Get<Replication.Replicator>());
        AddServices(services, options, new CertificateProvider(options), logs, sites.Main.Get<AdminControl>());
        // The ports, the clock and upgrades are the server's: a site asks the first one about them.
        services.AddSingleton(_ => sites.Main.Get<ClockCheck>());
        services.AddSingleton(_ => sites.Main.Get<Upgrade.UpdateService>());
        services.AddSingleton(p => ActivatorUtilities.CreateInstance<ConnectionTest>(p, sites.Main.Get<Imap.ImapServer>(),
            sites.Main.Get<SmtpServer>(), sites.Main.Get<Microsoft.AspNetCore.Hosting.Server.IServer>()));
        var provider = services.BuildServiceProvider();
        var sessions = provider.GetRequiredService<AdminSessions>();
        // The super administrator's sign-in to the first site counts here too.
        sessions.Elsewhere = token => sites.Main.Get<AdminSessions>().Find(token) is { } name &&
            sites.Main.Get<MailStore>().AdminRole(name) == "full" ? AdminSessions.Super + name : null;
        return provider;
    }

    /// <summary>Loads the further sites and runs them for as long as the server runs.</summary>
    public static async Task StartSitesAsync(WebApplication app)
    {
        var sites = app.Services.GetRequiredService<SiteHost>();
        await sites.StartAsync(app.Lifetime.ApplicationStopping);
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
