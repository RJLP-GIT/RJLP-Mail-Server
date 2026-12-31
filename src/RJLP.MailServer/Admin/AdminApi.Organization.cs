using System.Text.Json;
using System.Text.Json.Nodes;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A signature template to add (no id) or change.</summary>
public sealed record TemplateEdit(long? Id, string? Name, string? Html);
/// <summary>Who is given a template; a null TemplateId removes the assignment.</summary>
public sealed record AssignmentEdit(string? Kind, long Target, long? TemplateId, bool OnReplies);
/// <summary>A template to try out on one mailbox.</summary>
public sealed record TemplatePreview(string? Html, long UserId);

/// <summary>Whether the server signs mail from phones and mail programs.</summary>
public sealed record ServerSigning(bool On);
/// <summary>A new logo, base64 encoded; empty removes it.</summary>
public sealed record LogoUpload(string? Data);
/// <summary>A mailbox's own rule about its details; null Access follows the default.</summary>
public sealed record ProfileRule(string? Access, List<string>? Fields);

/// <summary>Organisation details, contact details and signature templates, for administrators only.</summary>
public static partial class AdminApi
{
    private static void MapOrganization(RouteGroupBuilder api)
    {
        api.MapGet("/organization", (MailStore store) => Results.Json(new
        {
            organization = store.Organization(),
            logo = store.Logo(),
            appearance = store.Appearance(),
            timeZone = store.DefaultTimeZone(),
            policy = store.DefaultProfilePolicy(),
            signsOnServer = store.SignsOnServer(),
            templates = store.SignatureTemplates(),
            assignments = store.SignatureAssignments(),
            groups = store.Groups().Select(g => new { g.Id, g.Name }),
            users = store.Users().Select(u => new { u.Id, u.Email, u.DisplayName })
        }));

        api.MapPut("/organization", (Organization next, HttpContext http, MailStore store) =>
        {
            var tidy = new Organization
            {
                SiteName = Trimmed(next.SiteName), Company = Trimmed(next.Company), Website = Trimmed(next.Website),
                Phone = Trimmed(next.Phone), Address = Trimmed(next.Address)
            };
            if (tidy.SiteName.Length > 60) return Fail("The site name can be up to 60 characters.");
            if (new[] { tidy.Company, tidy.Website, tidy.Phone }.Any(v => v.Length > 200) || tidy.Address.Length > 500)
                return Fail("One of the details is too long.");
            store.SetOrganization(tidy);
            Audit(http, "saved the site and company details");
            return Results.Json(Done);
        });

        api.MapPut("/organization/appearance", (Appearance next, HttpContext http, MailStore store) =>
        {
            static bool Colour(string? value) => value is { Length: 0 } ||
                value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit);
            if (next.Look is not ("standard" or "roundcube" or "firefox" or "outlook")) return Fail("Unknown style.");
            if (!Colour(next.Accent) || !Colour(next.Suite) || !Colour(next.Rail)) return Fail("Colours are written as #rrggbb.");
            store.SetAppearance(next);
            Audit(http, "changed the default appearance");
            return Results.Json(Done);
        });

        api.MapPut("/organization/timezone", (ZoneChoice choice, HttpContext http, MailStore store) =>
        {
            var zone = choice.Zone?.Trim() ?? "";
            if (!KnownZone(zone)) return Fail("Unknown time zone.");
            store.SetDefaultTimeZone(zone);
            Audit(http, $"set the default time zone to {(zone.Length > 0 ? zone : "none")}");
            return Results.Json(Done);
        });

        api.MapPut("/organization/signing", (ServerSigning signing, HttpContext http, MailStore store) =>
        {
            store.SetSignsOnServer(signing.On);
            Audit(http, $"turned {(signing.On ? "on" : "off")} signing of mail from phones and mail programs");
            return Results.Json(Done);
        });

        api.MapPut("/organization/logo", (LogoUpload upload, HttpContext http, MailStore store) =>
        {
            if (string.IsNullOrEmpty(upload.Data)) store.SetLogo("");
            else
            {
                var bytes = Convert.FromBase64String(upload.Data);
                if (bytes.Length > 200 * 1024) return Fail("The logo can be up to 200 KB.");
                if (PreviewType(bytes) is not { } type || type == "application/pdf") return Fail("Choose a PNG, JPEG, GIF or WebP picture.");
                store.SetLogo($"data:{type};base64,{Convert.ToBase64String(bytes)}");
            }
            Audit(http, "changed the logo");
            return Results.Json(Done);
        });

        api.MapPut("/organization/profile-policy", (ProfileRule rule, HttpContext http, MailStore store) =>
        {
            if (Policy(rule) is not { } policy) return Fail("Unknown choice.");
            store.SetDefaultProfilePolicy(policy);
            Audit(http, "changed what people may do with their contact details");
            return Results.Json(Done);
        });

        api.MapGet("/users/{id:long}/profile-policy", (long id, MailStore store) =>
            store.GetUser(id) is null ? Fail("No such mailbox.", 404)
                : Results.Json(new { own = store.OwnProfilePolicy(id), usual = store.DefaultProfilePolicy() }));

        api.MapPut("/users/{id:long}/profile-policy", (long id, ProfileRule rule, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var policy = string.IsNullOrEmpty(rule.Access) ? null : Policy(rule);
            if (policy is null && !string.IsNullOrEmpty(rule.Access)) return Fail("Unknown choice.");
            store.SetOwnProfilePolicy(id, policy);
            Audit(http, $"changed the contact-detail permission of {user.Email}");
            return Results.Json(Done);
        });

        api.MapPost("/signature-templates", (TemplateEdit edit, HttpContext http, MailStore store) =>
        {
            var name = Trimmed(edit.Name);
            if (name.Length is 0 or > 100) return Fail("Give it a name of up to 100 characters.");
            if (string.IsNullOrWhiteSpace(edit.Html)) return Fail("The signature is empty.");
            if (edit.Html.Length > 500_000) return Fail("It is too large. Use a smaller picture.");
            var saved = store.SaveSignatureTemplate(edit.Id ?? 0, name, edit.Html);
            if (saved == 0) return Fail("No such template.", 404);
            Audit(http, $"saved the signature template {name}");
            return Results.Json(new { id = saved });
        });

        api.MapDelete("/signature-templates/{id:long}", (long id, HttpContext http, MailStore store) =>
        {
            store.DeleteSignatureTemplate(id);
            Audit(http, $"removed signature template {id}");
            return Results.Json(Done);
        });

        api.MapPut("/signature-assignments", (AssignmentEdit edit, HttpContext http, MailStore store) =>
        {
            var target = edit.Kind == "all" ? 0 : edit.Target;
            var exists = edit.Kind switch
            {
                "all" => true,
                "group" => store.Groups().Any(g => g.Id == target),
                "user" => store.GetUser(target) is not null,
                _ => false
            };
            if (!exists) return Fail("No such mailbox or group.", 404);
            if (edit.TemplateId is not { } template) store.RemoveSignatureAssignment(edit.Kind!, target);
            else
            {
                if (template != 0 && store.SignatureTemplates().All(t => t.Id != template)) return Fail("No such template.", 404);
                store.AssignSignature(new SignatureAssignment(edit.Kind!, target, template, edit.OnReplies));
            }
            Audit(http, $"changed the signature assignment of {edit.Kind} {target}");
            return Results.Json(Done);
        });

        api.MapPost("/signature-templates/preview", (TemplatePreview preview, MailStore store) =>
            store.GetUser(preview.UserId) is { } user
                ? Results.Json(new { html = SignatureFields.Render(preview.Html ?? "",
                    SignatureFields.Values(user, store.Profile(user.Id), store.Organization())) })
                : Fail("No such mailbox.", 404));

        api.MapGet("/users/{id:long}/profile", (long id, MailStore store) =>
            store.GetUser(id) is null ? Fail("No such mailbox.", 404) : Results.Json(store.Profile(id)));

        api.MapPut("/users/{id:long}/profile", (long id, Profile next, HttpContext http, MailStore store) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (Tidy(next) is not { } tidy) return Fail("Each field can be up to 200 characters.");
            store.SetProfile(id, tidy);
            Audit(http, $"changed the contact details of {user.Email}");
            return Results.Json(Done);
        });
    }

    private static string Trimmed(string? value) => value?.Trim() ?? "";

    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);
    private static readonly string[] ProfileFields =
        typeof(Profile).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToArray();

    // Spaces trimmed from every field; null if one is too long.
    private static Profile? Tidy(Profile profile)
    {
        var node = JsonSerializer.SerializeToNode(profile, Camel)!.AsObject();
        foreach (var field in ProfileFields)
        {
            var value = Trimmed((string?)node[field]);
            if (value.Length > 200) return null;
            node[field] = value;
        }
        return node.Deserialize<Profile>(Camel);
    }

    private static ProfilePolicy? Policy(ProfileRule rule) => rule.Access is "hidden" or "view" or "edit"
        ? new ProfilePolicy { Access = rule.Access, Fields = rule.Access == "edit" ? ProfileFields.Intersect(rule.Fields ?? []).ToList() : [] }
        : null;

    // For webmail: the signed-in person's own details, as far as the rule for their mailbox allows.
    private static void MapMyProfile(RouteGroupBuilder api)
    {
        api.MapGet("/myprofile", (HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            var user = SignedIn(sessions, store, http)!;
            var policy = store.OwnProfilePolicy(user.Id) ?? store.DefaultProfilePolicy();
            return Results.Json(new { policy.Access, policy.Fields, profile = policy.Access == "hidden" ? null : store.Profile(user.Id) });
        });

        api.MapPut("/myprofile", (Profile next, HttpContext http, WebmailSessions sessions, MailStore store) =>
        {
            var user = SignedIn(sessions, store, http)!;
            var policy = store.OwnProfilePolicy(user.Id) ?? store.DefaultProfilePolicy();
            if (policy.Access != "edit" || policy.Fields.Count == 0) return Fail("Your administrator manages these details.", 403);
            if (Tidy(next) is not { } tidy) return Fail("Each field can be up to 200 characters.");
            // Only what may be changed is taken; the rest stays as it was.
            var current = JsonSerializer.SerializeToNode(store.Profile(user.Id), Camel)!.AsObject();
            var given = JsonSerializer.SerializeToNode(tidy, Camel)!.AsObject();
            foreach (var field in policy.Fields) current[field] = (string?)given[field] ?? "";
            store.SetProfile(user.Id, current.Deserialize<Profile>(Camel)!);
            WebmailLog(http, user.Email, "changed their contact details");
            return Results.Json(Done);
        });
    }

    /// <summary>What the pages need to name themselves, safe to show before anyone has signed in.</summary>
    private static object Brand(MailStore store)
    {
        var organization = store.Organization();
        return new { organization.SiteName, organization.Company, Logo = store.Logo(), Appearance = store.Appearance() };
    }
}
