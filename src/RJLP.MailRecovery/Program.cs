using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using RJLP.MailRecovery;
using RJLP.MailServer.Storage;

// RJLP-Mail Emergency Recovery. Its pages are served to this computer only, to whoever holds the address
// printed at start-up, which carries a key made for this run.

var port = 0;
var openBrowser = true;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var chosen) && chosen is > 0 and < 65536)
    {
        port = chosen;
        i++;
    }
    else if (args[i] == "--no-browser") openBrowser = false;
    else
    {
        Console.WriteLine("RJLP-Mail Emergency Recovery\n\n  --port <number>   serve the pages on this port\n  --no-browser      print the address only");
        return 1;
    }
}

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, port));
var app = builder.Build();

var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
var tickets = new ConcurrentDictionary<string, List<Pick>>();
var gate = new SemaphoreSlim(1, 1); // one request at a time touches the opened data
Source? source = null;
Recovery? recovery = null;

Source.RemoveLeftovers();

app.Use(async (http, next) =>
{
    // Only this computer, asked for by its own name: a web site cannot reach these pages under another name.
    if (http.Request.Host.Host is not ("127.0.0.1" or "localhost"))
    {
        http.Response.StatusCode = 403;
        return;
    }
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (http.Request.Path.StartsWithSegments("/api") && !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(http.Request.Headers["X-Recovery-Token"].ToString()), Encoding.UTF8.GetBytes(secret)))
    {
        http.Response.StatusCode = 401;
        return;
    }
    try { await next(http); }
    catch (Exception e) when (!http.Response.HasStarted)
    {
        http.Response.StatusCode = e is ArgumentException or ServerRefused ? 400 : 500;
        await http.Response.WriteAsJsonAsync(new { error = e.Message });
    }
});

foreach (var (path, file, type) in new[]
         {
             ("/", "index.html", "text/html; charset=utf-8"),
             ("/recovery.js", "recovery.js", "text/javascript; charset=utf-8"),
             ("/recovery.css", "recovery.css", "text/css; charset=utf-8")
         })
    app.MapGet(path, () => Results.Stream(typeof(Source).Assembly.GetManifestResourceStream("ui/" + file)!, type));

app.MapGet("/favicon.ico", () => Results.NoContent()); // there is none

async Task<IResult> With(Func<Source, object?> work)
{
    await gate.WaitAsync();
    try
    {
        return source is null ? Results.Json(new { error = "Nothing is open." }, statusCode: 409) : Results.Json(work(source));
    }
    finally { gate.Release(); }
}

bool Busy() => recovery is { Finished: false };

app.MapGet("/api/state", () => Results.Json(new { open = source?.Summary }));

// A small file chooser, since a browser does not tell a page where a chosen file is.
app.MapGet("/api/list", (string? folder) =>
{
    var path = string.IsNullOrWhiteSpace(folder) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : folder;
    if (path == "*")
        return Results.Json(new { folder = "", parent = (string?)null, folders = Directory.GetLogicalDrives(), files = Array.Empty<object>() });
    var here = new DirectoryInfo(path);
    if (!here.Exists) throw new ArgumentException("There is no such folder.");
    try
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true };
        return Results.Json(new
        {
            folder = here.FullName,
            parent = here.Parent?.FullName ?? (OperatingSystem.IsWindows() ? "*" : null),
            folders = here.EnumerateDirectories("*", options).Select(d => d.FullName).Order().Take(2000),
            files = here.EnumerateFiles("*", options).OrderByDescending(f => f.LastWriteTimeUtc).Take(2000)
                .Select(f => new { path = f.FullName, size = f.Length, changed = f.LastWriteTime })
        });
    }
    catch (UnauthorizedAccessException) { throw new ArgumentException("You may not look in that folder."); }
});

app.MapPost("/api/inspect", (OpenRequest request) => Results.Json(new { needs = Source.Needs(request.File) }));

app.MapPost("/api/open", async (OpenRequest request) =>
{
    if (Busy()) throw new ArgumentException("A recovery is running. Stop it first.");
    await gate.WaitAsync();
    try
    {
        source?.Dispose();
        source = null;
        recovery = null;
        tickets.Clear();
        source = await Task.Run(() => Source.Open(request));
        return Results.Json(new { open = source.Summary });
    }
    catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
    {
        throw new ArgumentException($"It could not be opened: {e.Message}");
    }
    finally { gate.Release(); }
});

app.MapPost("/api/check", () => With(s => new { result = s.Check() }));

app.MapGet("/api/mailboxes", () => With(s => s.Store.Users().Select(u =>
{
    var (messages, bytes) = s.Store.Usage(u.Id);
    return new { u.Id, u.Email, u.DisplayName, messages, bytes };
}).ToList()));

app.MapGet("/api/mailboxes/{id:long}/folders", (long id) => With(s =>
{
    var user = s.User(id);
    return s.Store.Folders(user.Id).Select(f =>
    {
        var kind = FolderType.KindOf(f.Type);
        int? count;
        try { count = kind == FolderKind.Mail ? s.Store.Messages(id, f.Id).Count : s.Store.Items(id, f.Id).Count; }
        catch (SqliteException) { count = null; } // damaged
        return new { f.Id, f.ParentId, f.Name, kind = kind.ToString().ToLowerInvariant(), count };
    }).ToList();
}));

app.MapGet("/api/mailboxes/{id:long}/folders/{folderId:long}", (long id, long folderId, string? q, int? skip) => With(s =>
{
    var folder = s.Store.Folders(id).FirstOrDefault(f => f.Id == folderId) ?? throw new ArgumentException("No such folder.");
    var all = FolderType.KindOf(folder.Type) == FolderKind.Mail
        ? s.Store.Messages(id, folderId).Select(m => new Entry(m.Id, m.Subject, m.From, m.Received, m.Size))
        : s.Store.Items(id, folderId).Select(i => Entry.Of(folder, i));
    if (!string.IsNullOrWhiteSpace(q))
        all = all.Where(e => e.Title.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) ||
                             e.Detail.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));
    var list = all.ToList();
    return new { total = list.Count, entries = list.Skip(Math.Max(0, skip ?? 0)).Take(200).ToList() };
}));

app.MapGet("/api/mailboxes/{id:long}/messages/{messageId:long}", (long id, long messageId) => With(s => s.Message(id, messageId)));

app.MapPost("/api/export", (List<Pick> picks) => With(s =>
{
    if (picks.Count == 0) throw new ArgumentException("Choose something first.");
    foreach (var pick in picks) s.User(pick.User);
    var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    tickets[ticket] = picks;
    return new { ticket };
}));

// A download cannot carry the key in a header, so it is fetched with a ticket that works once.
app.MapGet("/download/{ticket}", async (string ticket, HttpContext http) =>
{
    if (!tickets.TryRemove(ticket, out var picks))
    {
        http.Response.StatusCode = 404;
        return;
    }
    await gate.WaitAsync();
    try
    {
        if (source is not { } open) return;
        http.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
        http.Response.ContentType = "application/zip";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"rjlp-mail-recovered-{DateTime.Now:yyyyMMdd-HHmmss}.zip\"";
        await Task.Run(() => Zip.Write(open, picks, http.Response.Body));
    }
    catch (Exception e)
    {
        // Part has been sent already; cutting the connection marks the file as incomplete.
        Console.Error.WriteLine($"The download failed: {e.Message}");
        http.Abort();
    }
    finally { gate.Release(); }
});

app.MapPost("/api/recover", async (RecoverRequest request) =>
{
    if (Busy()) throw new ArgumentException("A recovery is already running.");
    if (source is not { } open) throw new ArgumentException("Nothing is open.");
    if (request.Picks is not { Count: > 0 }) throw new ArgumentException("Choose something first.");
    var server = new ServerClient(request.Server ?? "", request.Trust);
    var made = new Recovery(open, request, server);
    try { await made.SignIn(); }
    catch (Exception e) when (e is HttpRequestException or ServerRefused or TaskCanceledException)
    {
        server.Dispose();
        return server.Fingerprint is { Length: > 0 } fingerprint
            ? Results.Json(new { error = "This computer does not trust the server's certificate.", fingerprint }, statusCode: 400)
            : Results.Json(new { error = e is ServerRefused ? e.Message : $"The server could not be reached: {e.Message}" }, statusCode: 400);
    }
    recovery = made;
    _ = Task.Run(async () =>
    {
        await gate.WaitAsync();
        try { await made.Run(); }
        finally { gate.Release(); }
    });
    return Results.Json(new { started = true });
});

app.MapGet("/api/recover", () => Results.Json(recovery?.Status()));
app.MapPost("/api/recover/stop", () =>
{
    recovery?.Cancel();
    return Results.Json(new { ok = true });
});

app.MapPost("/api/quit", () =>
{
    recovery?.Cancel();
    _ = Task.Run(async () =>
    {
        await Task.Delay(300);
        app.Lifetime.StopApplication();
    });
    return Results.Json(new { ok = true });
});

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
var link = $"{address}/#{secret}";
Console.WriteLine($"RJLP-Mail Emergency Recovery is running.\n\nOpen this address in a browser on this computer:\n  {link}\n\n" +
                  "Keep this window open while you work. Press Ctrl+C to close.");
if (openBrowser)
    try
    {
        using var _ = OperatingSystem.IsWindows()
            ? Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })
            : Process.Start(new ProcessStartInfo("xdg-open", link) { RedirectStandardError = true });
    }
    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // the address is printed
await app.WaitForShutdownAsync();

recovery?.Cancel();
// A moment for what is running to let go of the copy; anything left is removed at the next start.
if (await gate.WaitAsync(TimeSpan.FromSeconds(10))) source?.Dispose();
return 0;
