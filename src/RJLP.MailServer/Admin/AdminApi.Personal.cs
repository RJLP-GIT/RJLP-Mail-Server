using System.Security.Cryptography.X509Certificates;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A time zone to use; empty for none of its own.</summary>
public sealed record ZoneChoice(string? Zone);

/// <summary>An answer to an invitation: accept, tentative or decline.</summary>
public sealed record MeetingReply(string? Answer);
/// <summary>A signature or template to add (no id) or change.</summary>
public sealed record SnippetEdit(long? Id, string? Kind, string? Name, string? Subject, string? Html);
/// <summary>A public certificate file, base64 encoded.</summary>
public sealed record PublicCertificate(string? Data);

/// <summary>A new app password's label.</summary>
public sealed record NewAppPassword(string? Name);
/// <summary>Whether programs must use an app password.</summary>
public sealed record AppPasswordRule(bool Only);

/// <summary>Invitations, automatic replies, certificates, app passwords, rules and recovery for one mailbox.</summary>
public static partial class AdminApi
{
    private static void MapPersonal(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/timezone", (long id, MailStore store) =>
            Results.Json(new { own = store.OwnTimeZone(id), usual = store.DefaultTimeZone() }));

        api.MapPut("/users/{id:long}/timezone", (long id, ZoneChoice choice, MailStore store) =>
        {
            var zone = choice.Zone?.Trim() ?? "";
            if (store.GetUser(id) is null) return Fail("No such mailbox.", 404);
            if (!KnownZone(zone)) return Fail("Unknown time zone.");
            store.SetTimeZone(id, zone);
            return Results.Json(Done);
        });

        // Recipients offered while writing: this mailbox's contacts and the directory of this server.
        api.MapGet("/users/{id:long}/addresses", (long id, string? q, MailStore store) =>
            store.GetUser(id) is { } owner ? Results.Json(Recipients(store, owner, q)) : Fail("No such mailbox.", 404));

        // Signatures and saved replies, and which signature a message starts with.
        api.MapGet("/users/{id:long}/snippets", (long id, MailStore store) =>
        {
            // The signature an administrator hands out, filled in for this mailbox.
            object? company = null;
            if (store.GetUser(id) is { } owner && store.AssignedSignature(id) is { } assigned)
                company = new
                {
                    assigned.Template.Name, assigned.OnReplies,
                    html = SignatureFields.Render(assigned.Template.Html,
                        SignatureFields.Values(owner, store.Profile(id), store.Organization()))
                };
            return Results.Json(new { items = store.Snippets(id), choice = store.SignatureChoice(id), company });
        });

        api.MapPost("/users/{id:long}/snippets", (long id, SnippetEdit edit, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (edit.Kind is not ("signature" or "template")) return Fail("Unknown kind.");
            var name = edit.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100) return Fail("Give it a name of up to 100 characters.");
            if ((edit.Html?.Length ?? 0) > 500_000 || (edit.Subject?.Length ?? 0) > 500) return Fail("It is too large. Use a smaller picture.");
            if ((edit.Id ?? 0) == 0 && store.Snippets(id).Count >= 50) return Fail("Up to 50 signatures and templates can be kept.");
            var saved = store.SaveSnippet(id, edit.Id ?? 0, edit.Kind, name, edit.Subject ?? "", edit.Html ?? "");
            if (saved == 0) return Fail("No such entry.", 404);
            Audit(http, $"saved a {edit.Kind} of {user.Email}");
            return Results.Json(new { id = saved });
        });

        api.MapDelete("/users/{id:long}/snippets/{snippetId:long}", (long id, long snippetId, HttpContext http, MailStore store) =>
        {
            store.DeleteSnippet(id, snippetId);
            Audit(http, $"removed a signature or template of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        api.MapPut("/users/{id:long}/signaturechoice", (long id, SignatureChoice choice, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var own = store.Snippets(id).Where(s => s.Kind == "signature").Select(s => s.Id).Append(0).ToHashSet();
            if (!own.Contains(choice.New) || !own.Contains(choice.Reply)) return Fail("No such signature.", 404);
            store.SetSignatureChoice(id, choice);
            Audit(http, $"chose the signatures of {user.Email}");
            return Results.Json(Done);
        });

        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}/respond",
            (long id, long messageId, MeetingReply reply, HttpContext http, MailStore store, Meetings meetings) =>
            {
                if (store.GetUser(id) is not { } user || store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
                MeetingAnswer? answer = reply.Answer switch
                {
                    "accept" => MeetingAnswer.Accept, "tentative" => MeetingAnswer.Tentative, "decline" => MeetingAnswer.Decline, _ => null
                };
                if (answer is null) return Fail("Unknown answer.");
                using var mime = EmailData.Parse(raw);
                if (MeetingCalendar.Read(mime) is not { Method: "REQUEST" } invite || store.FindRecipient(invite.Organizer)?.Id == id)
                    return Fail("This message is not an invitation you can answer.");
                var found = MeetingCalendar.Find(store, id, invite.Uid);
                // Declining removes the entry; answering again later puts it back first.
                var item = found?.Item ?? store.GetItem(id, store.AddItem(id, store.FolderOfType(id, FolderType.Calendar).Id,
                    PimData.Serialize(MeetingCalendar.Fields(invite))))!;
                meetings.Respond(user, item, answer.Value, notify: true);
                Audit(http, $"answered an invitation for {user.Email}");
                return Results.Json(Done);
            });

        api.MapGet("/users/{id:long}/apppasswords", (long id, MailStore store) => Results.Json(new
        {
            only = store.GetUser(id)?.AppPasswordOnly,
            passwords = store.AppPasswords(id).Select(p => new
            {
                p.Id, p.Name, created = new DateTime(p.CreatedTicks, DateTimeKind.Utc),
                used = p.UsedTicks == 0 ? (DateTime?)null : new DateTime(p.UsedTicks, DateTimeKind.Utc)
            })
        }));
        api.MapPost("/users/{id:long}/apppasswords", (long id, NewAppPassword request, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var password = store.CreateAppPassword(id, request.Name ?? "");
            Audit(http, $"created an app password for {user.Email}");
            return Results.Json(new { password }); // shown once
        });
        api.MapDelete("/users/{id:long}/apppasswords/{passwordId:long}", (long id, long passwordId, HttpContext http, MailStore store) =>
        {
            store.DeleteAppPassword(id, passwordId);
            Audit(http, $"removed an app password of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
        api.MapPut("/users/{id:long}/apppasswords", (long id, AppPasswordRule rule, HttpContext http, MailStore store) =>
        {
            store.SetAppPasswordOnly(id, rule.Only);
            Audit(http, $"changed the app password rule of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/rules", (long id, MailStore store) => Results.Json(MailRules.Load(store, id)));
        api.MapPut("/users/{id:long}/rules", (long id, List<MailRule> rules, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            MailRules.Save(store, id, rules);
            Audit(http, $"changed the mail rules of {user.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/deleted", (long id, MailStore store) => Results.Json(store.Deleted(id).Select(d => new
        {
            d.Id, d.Folder, d.Title, d.Size, kind = d.Kind == "mail" ? "mail" : FolderType.KindOf(d.FolderType).ToString().ToLowerInvariant(),
            deleted = new DateTime(d.DeletedTicks, DateTimeKind.Utc)
        })));
        api.MapPost("/users/{id:long}/deleted/{entryId:long}", (long id, long entryId, HttpContext http, MailStore store) =>
        {
            if (!store.Restore(id, entryId)) return Fail("No longer available.", 404);
            Audit(http, $"recovered a deleted item of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
        api.MapDelete("/users/{id:long}/deleted", (long id, HttpContext http, MailStore store) =>
        {
            store.Forget(id, null);
            Audit(http, $"emptied the recoverable items of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/oof", (long id, MailStore store) => Results.Json(OofSettings.Load(store, id)));
        api.MapPut("/users/{id:long}/oof", (long id, OofSettings settings, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            settings.Save(store, id);
            Audit(http, $"changed automatic replies of {user.Email}");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/certificate", (long id, MailStore store) =>
        {
            if (store.Certificate(id) is not { } der) return Results.Json(new { certificate = (object?)null });
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            return Results.Json(new { certificate = new { certificate.Subject, expires = certificate.NotAfter.ToUniversalTime() } });
        });
        api.MapPut("/users/{id:long}/certificate", (long id, PublicCertificate upload, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (string.IsNullOrEmpty(upload.Data) || upload.Data.Length > 30_000) return Fail("Choose a certificate file (.cer, .crt or .pem).");
            using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(upload.Data));
            store.SetCertificate(id, certificate.RawData); // the public part only
            Audit(http, $"set the S/MIME certificate of {user.Email}");
            return Results.Json(Done);
        });
        api.MapDelete("/users/{id:long}/certificate", (long id, HttpContext http, MailStore store) =>
        {
            store.SetCertificate(id, null);
            Audit(http, $"removed the S/MIME certificate of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });
    }
}
