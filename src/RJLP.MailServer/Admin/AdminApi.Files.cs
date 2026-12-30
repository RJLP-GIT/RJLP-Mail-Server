using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.AspNetCore.Http.Features;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Admin;

/// <summary>
/// Files too big to attach: the owner stores one here from webmail and sends its address. Whoever has the address
/// can download the file until it expires, so the address holds 256 random bits and only a hash of them is kept.
/// </summary>
public static partial class AdminApi
{
    private static string LinkHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static void MapFiles(RouteGroupBuilder api)
    {
        // The files are the signed-in person's own: nobody shares files as, or sees the links of, another mailbox.
        api.MapGet("/users/{id:long}/files", (long id, HttpContext http, MailStore store, ServerOptions options) =>
            http.Items.ContainsKey(ViewerItem) ? Fail("Links belong to their owner.", 403) : Results.Json(new
            {
                enabled = options.Links.Enabled, overMb = options.Links.OverMb, maxMb = options.Links.MaxMb, days = options.Links.Days,
                files = store.Links(id).Select(l => new
                {
                    l.Id, l.Name, l.Size, l.Downloads, created = new DateTime(l.CreatedTicks, DateTimeKind.Utc),
                    expires = new DateTime(l.ExpiresTicks, DateTimeKind.Utc)
                })
            }));

        api.MapPost("/users/{id:long}/files", UploadAsync);

        api.MapDelete("/users/{id:long}/files/{linkId:long}", (long id, long linkId, HttpContext http, MailStore store) =>
        {
            if (http.Items.ContainsKey(ViewerItem)) return Fail("Links belong to their owner.", 403);
            if (!store.DeleteLink(id, linkId)) return Fail("No such link.", 404);
            Audit(http, "removed a file link");
            return Results.Json(Done);
        });
    }

    // The file is the whole request body, so that large ones are streamed to disk rather than held in memory.
    private static async Task<IResult> UploadAsync(long id, string? name, HttpContext http, MailStore store, ServerOptions options,
        Antivirus antivirus)
    {
        if (http.Items.ContainsKey(ViewerItem)) return Fail("Links belong to their owner.", 403);
        if (!options.Links.Enabled) return Fail("Sending files as links is switched off.", 403);
        if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
        var fileName = new string(Path.GetFileName(name ?? "").Where(c => !char.IsControl(c) && c is not ('"' or '\\')).Take(150).ToArray()).Trim();
        if (fileName is "" or "." or "..") fileName = "file";

        const long mb = 1024 * 1024;
        var used = store.Links(id).Sum(l => l.Size);
        var limit = Math.Min(options.Links.MaxMb * mb, options.Links.TotalMb * mb - used);
        var tooBig = $"Too large. A file may be up to {options.Links.MaxMb} MB, and {options.Links.TotalMb} MB at a time may be shared.";
        if (limit <= 0 || http.Request.ContentLength > limit) return Fail(tooBig, 413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = limit;

        var folder = CleanupService.LinkFolder(options);
        Directory.CreateDirectory(folder);
        // Never fill the disk that mail is stored on.
        if (new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace < (http.Request.ContentLength ?? 0) + 512 * mb)
            return Fail("The server does not have room for that file.", 507);
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var path = Path.Combine(folder, LinkHash(token));
        var kept = false;
        try
        {
            long length = 0;
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
                {
                    if ((length += read) > limit) return Fail(tooBig, 413);
                    await file.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                }
            }
            if (length == 0) return Fail("The file is empty.");

            if (antivirus.Enabled)
            {
                ScanResult result;
                await using (var file = File.OpenRead(path)) result = await Task.Run(() => antivirus.Scan(file));
                if (result.Outcome == ScanOutcome.Found) return Fail($"Not shared: a virus was found ({result.Detail}).");
                if (result.Outcome != ScanOutcome.Clean && !options.Antivirus.AcceptUnscanned)
                    return Fail(result.Outcome == ScanOutcome.TooLarge ? "Not shared: too large for the virus scanner."
                        : "Not shared: it could not be checked for viruses. Try again later.");
            }

            var expires = DateTime.UtcNow.AddDays(Math.Clamp(options.Links.Days, 1, 365));
            store.AddLink(id, LinkHash(token), fileName, length, expires);
            kept = true;
            Audit(http, $"shared a file of {length / mb} MB by link from {user.Email}");
            var port = http.Request.Host.Port is { } p && p != 443 ? $":{p}" : "";
            return Results.Json(new
            {
                url = $"https://{options.Hostname}{port}/files/{token}/{Uri.EscapeDataString(fileName)}",
                name = fileName, size = length, expires
            });
        }
        finally
        {
            if (!kept) File.Delete(path);
        }
    }

    /// <summary>Gives a shared file to whoever has its address. The name at the end is only for the reader.</summary>
    public static IResult Download(string token, HttpContext http, MailStore store, ServerOptions options)
    {
        if (options.Links.Enabled && token.Length is > 20 and < 100 && store.FindLink(LinkHash(token)) is { } link)
        {
            var path = Path.GetFullPath(Path.Combine(CleanupService.LinkFolder(options), link.TokenHash));
            if (File.Exists(path))
            {
                if (HttpMethods.IsGet(http.Request.Method)) store.CountDownload(link.Id);
                http.Response.Headers.XContentTypeOptions = "nosniff";
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                // Always a download: the content is whatever someone uploaded.
                return Results.File(path, "application/octet-stream", link.Name, enableRangeProcessing: true);
            }
        }
        return Results.Text("This link has expired or was removed.", "text/plain", statusCode: StatusCodes.Status404NotFound);
    }
}
