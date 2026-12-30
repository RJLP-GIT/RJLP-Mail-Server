using RJLP.MailServer.Backup;
using RJLP.MailServer.Eas;

namespace RJLP.MailServer.Admin;

/// <summary>Messages to put back, and whether into a folder of their own.</summary>
public sealed record MailRestore(List<BackupRef>? Messages, string? Backup, string? Mailbox, bool Separate, string? Passphrase);
/// <summary>A message in a backup to look at.</summary>
public sealed record MailView(string? Backup, long Id, string? Passphrase);

/// <summary>Finding, reading and restoring single messages from backups.</summary>
public static partial class AdminApi
{
    private static void MapRestoreMail(RouteGroupBuilder api)
    {
        static async Task<IResult> Reading<T>(BackupBrowser browser, Func<T> work, Func<T, IResult> answer, CancellationToken stop)
        {
            try { return answer(await browser.UseAsync(work, stop)); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or Storage.SqliteException) { return Fail(ex.Message); }
        }

        api.MapPost("/restore-mail/search", (BackupQuery query, HttpContext http, BackupBrowser browser) =>
        {
            Audit(http, $"searched backups (mailbox {query.Mailbox ?? "any"}, words {query.Words ?? "any"})");
            return Reading(browser, () => browser.Search(query), found => Results.Json(found), http.RequestAborted);
        });

        api.MapPost("/restore-mail/view", (MailView view, HttpContext http, BackupBrowser browser) =>
            Reading(browser, () => browser.Read(new BackupRef(view.Backup ?? "", view.Id), view.Passphrase), mail =>
            {
                using var mime = EmailData.Parse(mail.Raw);
                Audit(http, $"read a message of {mail.Mailbox} in backup {view.Backup}");
                return Results.Json(new
                {
                    mailbox = mail.Mailbox, folder = string.Join(" / ", mail.Path.Select(p => p.Name)),
                    subject = mime.Subject ?? "", from = mime.From.ToString(), to = mime.To.ToString(), cc = mime.Cc.ToString(),
                    received = mail.Received,
                    text = mime.TextBody ?? (mime.HtmlBody is { } html ? EmailData.HtmlToText(html) : ""),
                    attachments = mime.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name ?? "attachment").ToList()
                });
            }, http.RequestAborted));

        api.MapGet("/restore-mail/eml", (string backup, long id, HttpContext http, BackupBrowser browser) =>
            Reading(browser, () => browser.Read(new BackupRef(backup, id), null), mail =>
            {
                Audit(http, $"downloaded a message of {mail.Mailbox} from backup {backup}");
                return Results.File(mail.Raw, "message/rfc822", $"message-{id}.eml");
            }, http.RequestAborted));

        api.MapPost("/restore-mail/restore", (MailRestore request, HttpContext http, BackupBrowser browser) =>
        {
            if (request.Messages is not { Count: > 0 and <= 500 } chosen) return Task.FromResult(Fail("Choose between 1 and 500 messages."));
            return Reading(browser, () => browser.RestoreMessages(chosen, request.Separate, request.Passphrase), done =>
            {
                Audit(http, $"restored {done.Restored} message(s) from backups");
                return Results.Json(done);
            }, http.RequestAborted);
        });

        api.MapPost("/restore-mail/mailbox", (MailRestore request, HttpContext http, BackupBrowser browser) =>
            Reading(browser, () => browser.RestoreMailbox(request.Backup ?? "", request.Mailbox?.Trim() ?? "", request.Separate, request.Passphrase),
                done =>
                {
                    Audit(http, $"restored {done.Restored} message(s) and {done.Items} item(s) of {request.Mailbox} from backup {request.Backup}");
                    return Results.Json(done);
                }, http.RequestAborted));
    }
}
