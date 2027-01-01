using System.Net;
using System.Text;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace RJLP.MailServer.Replication;

/// <summary>
/// What runs on a standby instead of the mail server: the link that receives the copy, and one page, on the
/// administration port, which says how things stand and takes over at the press of a button. No mail ports are open.
/// </summary>
public static class StandbyHost
{
    /// <summary>Set once the administrator has taken over; the server then starts normally.</summary>
    public sealed class Outcome
    {
        /// <summary>The standby is now the main server.</summary>
        public bool TookOver { get; set; }
    }

    /// <summary>Builds, but does not start, the standby.</summary>
    public static WebApplication Build(ServerOptions options)
    {
        ReplicationListener.SetAside(options);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Host.UseWindowsService().UseSystemd();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseKestrelHttpsConfiguration();
        var identity = ReplicationListener.Identity(options);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 16 * 1024;
            if (options.Admin.Port != 0)
                kestrel.Listen(IPAddress.Parse(options.Admin.Address), Math.Max(options.Admin.Port, 0), l => l.UseHttps(identity));
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<Outcome>();
        builder.Services.AddSingleton<ReplicationListener>();
        builder.Services.AddHostedService(p => p.GetRequiredService<ReplicationListener>());
        var app = builder.Build();

        var tries = new Queue<DateTime>();
        IResult Page(ReplicationListener listener, string message = "", int status = 200)
        {
            var state = ReplicationState.Load(options);
            static string E(string s) => WebUtility.HtmlEncode(s);
            var ready = state.Complete.Contains(ReplicatedFiles.MainDatabase);
            var heard = state.LastSync is { } at ? $"{at:yyyy-MM-dd HH:mm:ss} UTC" : "never";
            var html = new StringBuilder("<!doctype html><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
                "<title>Standby server</title><style>body{font:16px/1.5 system-ui,sans-serif;max-width:34rem;margin:3rem auto;padding:0 1rem}" +
                "input{font:inherit;padding:.5rem;width:100%;box-sizing:border-box}button{font:inherit;padding:.6rem 1.2rem;margin-top:.8rem;" +
                "background:#0f6cbd;color:#fff;border:0;border-radius:4px}code{word-break:break-all}.note{color:#a4262c}</style>");
            html.Append("<h1>Standby server</h1><p>This computer holds a copy of the main server and takes no mail.</p>")
                .Append($"<p>Copy: <b>{(ready ? "complete" : "not yet complete")}</b><br>Main server last confirmed: <b>{E(heard)}</b></p>");
            if (message.Length > 0) html.Append($"<p class=note>{E(message)}</p>");
            html.Append("<h2>Take over</h2><p>Use this when the main server is down. This computer becomes the mail server. " +
                    "Then point your mail address (DNS or the moving IP address) at it.</p>" +
                    "<form method=post action=/takeover><label>Takeover password<input type=password name=password required></label>" +
                    "<button>Take over now</button></form>")
                .Append("<h2>Pairing code</h2><p>Typed into the main server once, under High availability.</p>" +
                    "<form method=post action=/code><label>Takeover password<input type=password name=password required></label>" +
                    "<button>Show the code</button></form>");
            return Results.Content(html.ToString(), "text/html; charset=utf-8", statusCode: status);
        }

        // A handful of tries a minute is plenty for a person and useless for guessing.
        async Task<bool> AllowedAsync(HttpContext http)
        {
            lock (tries)
            {
                while (tries.Count > 0 && tries.Peek() < DateTime.UtcNow.AddMinutes(-1)) tries.Dequeue();
                if (tries.Count >= 10) return false;
                tries.Enqueue(DateTime.UtcNow);
            }
            if (!http.Request.HasFormContentType) return false;
            var form = await http.Request.ReadFormAsync();
            return Passwords.Verify(form["password"].ToString(), ReplicationState.Load(options).Password);
        }

        app.MapGet("/", (ReplicationListener listener, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Page(listener);
        });
        // A load balancer sends people to the main server while this says no.
        app.MapGet("/healthz", () => Results.Text("standby", statusCode: 503));
        app.MapPost("/code", async (ReplicationListener listener, HttpContext http) =>
            await AllowedAsync(http)
                ? Results.Content($"<!doctype html><meta charset=utf-8><p>Pairing code:<p><code>" +
                    $"{ReplicationState.Load(options).PairingCode(ReplicationListener.Fingerprint(options))}</code><p><a href=/>Back</a>", "text/html")
                : Page(listener, "That password is not right, or there were too many tries.", 403));
        app.MapPost("/takeover", async (ReplicationListener listener, HttpContext http, Outcome outcome, IHostApplicationLifetime lifetime,
            ILoggerFactory logs) =>
        {
            if (!await AllowedAsync(http)) return Page(listener, "That password is not right, or there were too many tries.", 403);
            await listener.StopAsync(CancellationToken.None);
            try { ReplicationListener.TakeOver(options, logs.CreateLogger("Standby")); }
            catch (InvalidOperationException ex)
            {
                await listener.StartAsync(CancellationToken.None);
                return Page(listener, ex.Message, 409);
            }
            outcome.TookOver = true;
            _ = Task.Run(async () =>
            {
                await Task.Delay(500); // let the page reach the browser
                // A stopped service cannot be started again from inside; ending abnormally makes the service manager do it.
                if (WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService()) Environment.Exit(75);
                lifetime.StopApplication();
            });
            return Results.Content("<!doctype html><meta charset=utf-8><h1>Taking over</h1><p>The mail server is starting. " +
                "Point your mail address at this computer, then sign in to the administration page as usual.</p>", "text/html");
        });
        return app;
    }
}
