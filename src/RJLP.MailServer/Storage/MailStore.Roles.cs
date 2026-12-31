using System.Text.Json;

namespace RJLP.MailServer.Storage;

/// <summary>What a new mailbox password has to be like.</summary>
public sealed record PasswordRules
{
    /// <summary>Shortest password accepted.</summary>
    public int MinLength { get; init; } = 8;
    /// <summary>Whether three of small letters, capitals, digits and other characters are needed.</summary>
    public bool Mixed { get; init; }

    /// <summary>Why a password is refused, or null if it will do.</summary>
    public string? Problem(string password)
    {
        if (password.Length < MinLength) return $"A password needs at least {MinLength} characters.";
        var kinds = new[] { password.Any(char.IsLower), password.Any(char.IsUpper), password.Any(char.IsDigit),
            password.Any(c => !char.IsLetterOrDigit(c)) }.Count(x => x);
        return Mixed && kinds < 3 ? "Use at least three of: small letters, capitals, digits and other characters." : null;
    }
}

/// <summary>A named set of things an administrator may do.</summary>
public sealed record AdminRole(string Id, string Name, List<string> Permissions);

/// <summary>Administrator roles, password rules and passwords that have to be changed.</summary>
public sealed partial class MailStore
{
    private void CreateRoleSchema()
    {
        // Administrators from before roles existed keep every right.
        Column("admins", "role", "TEXT NOT NULL DEFAULT 'full'");
        Column("users", "must_change", "INTEGER NOT NULL DEFAULT 0");
    }

    /// <summary>The role that is always there.</summary>
    public static readonly AdminRole Helpdesk = new("helpdesk", "Helpdesk", ["resets", "details"]);

    /// <summary>Every role but the full administrator's: the helpdesk and those made here.</summary>
    public List<AdminRole> Roles() =>
        [Helpdesk, .. GetMeta("admin.roles") is { } json ? JsonSerializer.Deserialize<List<AdminRole>>(json) ?? [] : []];

    /// <summary>Adds or changes a role.</summary>
    public void SaveRole(AdminRole role) => SaveRoles([.. Roles().Where(r => r.Id != role.Id), role]);

    /// <summary>Removes a role.</summary>
    public void DeleteRole(string id) => SaveRoles([.. Roles().Where(r => r.Id != id)]);

    private void SaveRoles(List<AdminRole> roles) => SetMeta("admin.roles",
        JsonSerializer.Serialize(roles.Where(r => r.Id != Helpdesk.Id).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)));

    /// <summary>"full" or a role's id; null when there is no such administrator.</summary>
    public string? AdminRole(string name) =>
        // The super administrator working here: everything, unless this site keeps its mail to itself.
        name.StartsWith(Admin.AdminSessions.Super, StringComparison.Ordinal) ? (PrivacyLocked ? "sitekeeper" : "full") : _db.Query("SELECT role FROM admins WHERE name=?", r => r.Text(0), Norm(name)).FirstOrDefault();

    /// <summary>Whether this site has shut the super administrator out of its mail.</summary>
    public bool PrivacyLocked => GetMeta("privacy.locked") == "1";

    /// <summary>Shuts the super administrator out of this site's mail. It cannot be undone.</summary>
    public void LockPrivacy() => SetMeta("privacy.locked", "1");

    /// <summary>Changes what an administrator may do.</summary>
    public bool SetAdminRole(string name, string role) =>
        _db.Execute("UPDATE admins SET role=? WHERE name=?", role, Norm(name)) > 0;

    /// <summary>Whether a mailbox owner has to choose a new password at the next webmail sign-in.</summary>
    public bool MustChangePassword(long userId) =>
        _db.Query("SELECT must_change FROM users WHERE id=?", r => r.Int(0), userId).FirstOrDefault() != 0;

    /// <summary>Requires, or stops requiring, a new password.</summary>
    public void SetMustChangePassword(long userId, bool must) =>
        _db.Execute("UPDATE users SET must_change=? WHERE id=?", must ? 1 : 0, userId);

    /// <summary>The rules for new mailbox passwords.</summary>
    public PasswordRules PasswordRules() =>
        GetMeta("password.rules") is { } json ? JsonSerializer.Deserialize<PasswordRules>(json) ?? new() : new();

    /// <summary>Stores those rules.</summary>
    public void SetPasswordRules(PasswordRules rules) => SetMeta("password.rules", JsonSerializer.Serialize(rules));
}
