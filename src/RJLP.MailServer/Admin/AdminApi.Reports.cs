using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>Which mailbox receives the reports of other providers.</summary>
public sealed record ReportsSettings(string? Mailbox);

/// <summary>The DMARC and TLS reports that have arrived.</summary>
public static partial class AdminApi
{
    private const string ReportsKey = "reports.mailbox";

    // Where the DNS records ask for reports to be sent: the chosen mailbox, if it is still there.
    private static string? ReportsMailbox(MailStore store) => store.GetMeta(ReportsKey) is { Length: > 0 } address &&
        store.FindRecipient(address) is not null ? address : null;

    private static void MapReports(RouteGroupBuilder api)
    {
        api.MapGet("/reports", (MailStore store) =>
        {
            var dmarc = new List<DmarcRow>();
            var tls = new List<TlsRow>();
            var mailbox = ReportsMailbox(store);
            var read = 0;
            if (mailbox is not null && store.FindRecipient(mailbox) is { } user)
                foreach (var message in store.Folders(user.Id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail)
                             .SelectMany(f => store.Messages(user.Id, f.Id, DateTime.UtcNow.AddDays(-90))).Take(2000))
                {
                    if (store.GetRaw(user.Id, message.Id) is not { } raw) continue;
                    var before = dmarc.Count + tls.Count;
                    MailReports.Read(raw, dmarc, tls);
                    if (dmarc.Count + tls.Count > before) read++;
                }
            return Results.Json(new
            {
                mailbox = store.GetMeta(ReportsKey) ?? "", found = mailbox is not null, messages = read,
                dmarc = dmarc.OrderByDescending(r => r.To).ThenByDescending(r => r.Count),
                tls = tls.OrderByDescending(r => r.To)
            });
        });

        api.MapPut("/reports", (ReportsSettings settings, HttpContext http, MailStore store) =>
        {
            var address = settings.Mailbox?.Trim() ?? "";
            if (address.Length > 0 && store.FindRecipient(address) is null) return Fail("No mailbox receives mail for that address.");
            store.SetMeta(ReportsKey, address);
            Audit(http, address.Length == 0 ? "stopped asking for mail reports" : $"set {address} to receive mail reports");
            return Results.Json(Done);
        });
    }
}
