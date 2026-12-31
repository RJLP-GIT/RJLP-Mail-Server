using System.Text.RegularExpressions;

namespace RJLP.MailServer.Admin;

/// <summary>One thing a role may allow, and the calls that make it up.</summary>
public sealed record AdminPermission(string Id, string Name, string Help, Regex Calls);

/// <summary>
/// What an administrator who does not have every right may call. A call that no ticked permission lists is refused,
/// including whatever is added to the server later. Administrators, roles, API tokens, upgrades, downloading and
/// restoring backups and private keys are listed nowhere, so only a full administrator reaches them.
/// </summary>
public static class AdminPermissions
{
    // Everyone who has signed in: their own session, password, two-factor and passkeys.
    private static readonly Regex Own = Of(
        @"GET /api/(session|passkeys|oidc/start|oidc/callback)",
        @"POST /api/(setup|login|logout|admin/password|admin/totp/(begin|enable|disable)|passkey/challenge|passkey/login|passkeys|passkeys/challenge)",
        @"DELETE /api/passkeys/\d+");

    // What is inside a mailbox, or gives a way into it.
    private const string Inside = "mail|folders|items|export|import|deleted|apppasswords|rules|oof|certificate|search|shares|calendars|" +
        "contactgroups|snippets|signaturechoice|recovery|signins|files|booking|push|appsessions|blocked|mydevices|freebusy|reminders|outlooktrace";

    /// <summary>Every permission, in the order they are offered.</summary>
    public static readonly IReadOnlyList<AdminPermission> All =
    [
        new("mailboxes", "Mailboxes", "Add, change and delete mailboxes, aliases, shared mailboxes and devices. Includes setting passwords, so whoever has this can sign in as a mailbox.", Of(
            @"GET /api/(users|groups|addresses|password-rules)",
            @"POST /api/(users|shared-mailboxes)",
            @"(PUT|DELETE) /api/users/\d+",
            @"DELETE /api/aliases",
            @"POST /api/users/\d+/(aliases|devices/[^/]+/[^/]+|setup/send|webmail/reset|helpdesk-reset)",
            @"GET /api/users/\d+/(addresses|profile|profile-policy|sendlimit|password-state|setup|timezone)",
            @"PUT /api/users/\d+/(profile|profile-policy|sendlimit|password-state|timezone)")),
        new("resets", "Sign-in help", "Reset passwords and two-factor sign-in and lift lockouts. Whoever can reset a password can then sign in with it.", Of(
            @"GET /api/(users|security)",
            @"GET /api/users/\d+/password-state",
            @"POST /api/security/unlock",
            @"POST /api/users/\d+/(helpdesk-reset|webmail/reset)")),
        new("details", "Contact details", "See and change people's names, job titles, phone numbers and addresses.", Of(
            @"GET /api/users",
            @"(GET|PUT) /api/users/\d+/profile")),
        new("content", "Mail and data", "Open any mailbox: read and change mail, calendars and contacts, share, export, import, move mail in and restore from backups.", Of(
            @"GET /api/(users|groups|addresses|migrations)",
            $@"(GET|POST|PUT|DELETE) /api/users/\d+/({Inside})(/[^?]*)?",
            @"(GET|POST) /api/folders/\d+/(import|items)",
            @"(PUT|DELETE) /api/folders/\d+/items/\d+",
            @"POST /api/migrations", @"DELETE /api/migrations/\d+",
            @"(GET|POST) /api/restore-mail/(eml|mailbox|restore|search|view)")),
        new("groups", "Groups and lists", "Add, change and delete groups and distribution lists. A group that a mailbox is shared with gives its members that access.", Of(
            @"GET /api/(users|groups|addresses)",
            @"POST /api/groups",
            @"(PUT|DELETE) /api/groups/\d+")),
        new("mailflow", "Mail flow", "Mail queue, message trace, block and allow lists, DNS records, DKIM and mail reports.", Of(
            @"GET /api/(users|queue|trace|security|dns|dns/check|reports)",
            @"POST /api/(security/blocks|security/unlock|dkim|test-mail)",
            @"POST /api/queue/\d+/retry", @"DELETE /api/queue/\d+",
            @"DELETE /api/security/blocks/\d+",
            @"PUT /api/reports")),
        new("monitoring", "Monitoring", "Overview figures, health checks, the clock, logs and alerts.", Of(
            @"GET /api/(dashboard|connection-test|storage|logs|logs/files/[^/]+|alerts|clock)",
            @"POST /api/(logs/level|alerts/test|clock/check)",
            @"PUT /api/alerts")),
        new("server", "Server settings", "Settings, certificate and scanners. This can redirect mail, so give it only to people you trust with all of it.", Of(
            @"GET /api/(dashboard|storage|users|settings|certificate|password-rules|antivirus|modules|modules/latest|modules/clamav/stats)",
            @"PUT /api/(settings|password-rules)",
            @"POST /api/(restart|test-mail|antivirus/test|certificate/(acme|request|self-signed|upload))",
            @"POST /api/modules/(clamav|spamscanner)/(enable|disable|start|stop|restart|signatures|logs|cloudflare-on|cloudflare-off)",
            @"POST /api/modules/(clamav/reload|spamscanner/(learn|scan))")),
        new("customization", "Customization", "Site name, logo, default appearance and company signatures. Signatures are added to mail people send.", Of(
            @"GET /api/organization",
            @"PUT /api/(organization|organization/(appearance|logo|profile-policy|signing|timezone)|signature-assignments)",
            @"POST /api/(signature-templates|signature-templates/preview)",
            @"DELETE /api/signature-templates/\d+")),
        new("backups", "Backups", "See the backups and run one. Downloading, restoring and changing where they go stay with full administrators.", Of(
            @"GET /api/backups",
            @"GET /api/backups/progress",
            @"POST /api/backups"))
    ];

    private static Regex Of(params string[] calls) => new($"^(?:{string.Join('|', calls.Select(c => $"(?:{c})"))})$", RegexOptions.CultureInvariant);

    /// <summary>Whether someone with these permissions may make this call.</summary>
    public static bool Allow(IReadOnlyCollection<string> permissions, string method, string path)
    {
        var call = $"{method} {path}";
        return Own.IsMatch(call) || All.Any(p => permissions.Contains(p.Id) && p.Calls.IsMatch(call));
    }
}
