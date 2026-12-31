using System.Text.Json;

namespace RJLP.MailServer.Storage;

/// <summary>The name of this site and of the organisation it belongs to, shown on the pages and in signatures.</summary>
public sealed record Organization
{
    /// <summary>Site name.</summary>
    public string SiteName { get; init; } = "";
    /// <summary>Company.</summary>
    public string Company { get; init; } = "";
    /// <summary>Website.</summary>
    public string Website { get; init; } = "";
    /// <summary>Phone.</summary>
    public string Phone { get; init; } = "";
    /// <summary>Address.</summary>
    public string Address { get; init; } = "";
}

/// <summary>How the pages look for someone who has not chosen for themselves. Empty colours are the style's own.</summary>
public sealed record Appearance(string Look = "outlook", string Accent = "", string Suite = "", string Rail = "");

/// <summary>Who a mailbox belongs to, beyond its display name.</summary>
public sealed record Profile
{
    /// <summary>First name.</summary>
    public string FirstName { get; init; } = "";
    /// <summary>Last name.</summary>
    public string LastName { get; init; } = "";
    /// <summary>Job title.</summary>
    public string JobTitle { get; init; } = "";
    /// <summary>Department.</summary>
    public string Department { get; init; } = "";
    /// <summary>Phone.</summary>
    public string Phone { get; init; } = "";
    /// <summary>Mobile.</summary>
    public string Mobile { get; init; } = "";
    /// <summary>Fax.</summary>
    public string Fax { get; init; } = "";
    /// <summary>Office.</summary>
    public string Office { get; init; } = "";
    /// <summary>Street.</summary>
    public string Street { get; init; } = "";
    /// <summary>City.</summary>
    public string City { get; init; } = "";
    /// <summary>State.</summary>
    public string State { get; init; } = "";
    /// <summary>Postal code.</summary>
    public string PostalCode { get; init; } = "";
    /// <summary>Country.</summary>
    public string Country { get; init; } = "";
}

/// <summary>
/// What people may do with their own contact details in webmail: Access is "hidden", "view" or "edit", and Fields
/// names what may be changed.
/// </summary>
public sealed record ProfilePolicy
{
    public string Access { get; init; } = "view";
    public List<string> Fields { get; init; } = [];
}

/// <summary>A signature written by an administrator, with places such as {JobTitle} filled in for each mailbox.</summary>
public sealed record SignatureTemplate(long Id, string Name, string Html);

/// <summary>Who is given a template. Kind is "all", "group" or "user"; template 0 means none, as an exception.</summary>
public sealed record SignatureAssignment(string Kind, long Target, long TemplateId, bool OnReplies);

/// <summary>Organisation details, contact details of mailboxes and the signatures handed out to them.</summary>
public sealed partial class MailStore
{
    private void CreateOrganizationSchema()
    {
        _db.Script("""
        CREATE TABLE IF NOT EXISTS profiles(user_id INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE, data TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS signature_templates(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, html TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS signature_assignments(kind TEXT NOT NULL, target INTEGER NOT NULL, template_id INTEGER NOT NULL,
          on_replies INTEGER NOT NULL, PRIMARY KEY(kind, target));
        """);
        Column("users", "profile_access", "TEXT NOT NULL DEFAULT ''");
        Column("users", "time_zone", "TEXT NOT NULL DEFAULT ''");
    }

    /// <summary>The organisation's details; all empty until an administrator fills them in.</summary>
    public Organization Organization() =>
        GetMeta("organization") is { } json ? JsonSerializer.Deserialize<Organization>(json) ?? new() : new();

    /// <summary>Stores the organisation's details.</summary>

    public void SetOrganization(Organization organization) => SetMeta("organization", JsonSerializer.Serialize(organization));

    /// <summary>A mailbox's contact details.</summary>
    public Profile Profile(long userId) =>
        _db.Query("SELECT data FROM profiles WHERE user_id=?", r => r.Text(0), userId).FirstOrDefault() is { } json
            ? JsonSerializer.Deserialize<Profile>(json) ?? new() : new();

    /// <summary>Stores a mailbox's contact details.</summary>

    public void SetProfile(long userId, Profile profile) => _db.Execute(
        "INSERT INTO profiles(user_id, data) VALUES(?,?) ON CONFLICT(user_id) DO UPDATE SET data=excluded.data",
        userId, JsonSerializer.Serialize(profile));

    /// <summary>Contact details of every mailbox that has any.</summary>
    public Dictionary<long, Profile> Profiles() => _db.Query("SELECT user_id, data FROM profiles", r => (r.Long(0), r.Text(1)))
        .ToDictionary(x => x.Item1, x => JsonSerializer.Deserialize<Profile>(x.Item2) ?? new());

    /// <summary>The look everyone starts with.</summary>
    public Appearance Appearance() =>
        GetMeta("appearance") is { } json ? JsonSerializer.Deserialize<Appearance>(json) ?? new() : new();

    /// <summary>Sets the look everyone starts with.</summary>
    public void SetAppearance(Appearance appearance) => SetMeta("appearance", JsonSerializer.Serialize(appearance));

    /// <summary>The company logo as a data address, or empty.</summary>
    public string Logo() => GetMeta("logo") ?? "";

    /// <summary>Stores or (empty) removes the logo.</summary>
    public void SetLogo(string dataUrl) => SetMeta("logo", dataUrl);

    /// <summary>What people may do with their own details, unless a mailbox has its own rule.</summary>
    public ProfilePolicy DefaultProfilePolicy() =>
        GetMeta("profile.policy") is { } json ? JsonSerializer.Deserialize<ProfilePolicy>(json) ?? new() : new();

    /// <summary>Sets the rule for everyone without their own.</summary>
    public void SetDefaultProfilePolicy(ProfilePolicy policy) => SetMeta("profile.policy", JsonSerializer.Serialize(policy));

    /// <summary>A mailbox's own rule, or null when it follows the default.</summary>
    public ProfilePolicy? OwnProfilePolicy(long userId) =>
        _db.Query("SELECT profile_access FROM users WHERE id=?", r => r.Text(0), userId).FirstOrDefault() is { Length: > 0 } json
            ? JsonSerializer.Deserialize<ProfilePolicy>(json) : null;

    /// <summary>Gives a mailbox its own rule, or (null) returns it to the default.</summary>
    public void SetOwnProfilePolicy(long userId, ProfilePolicy? policy) => _db.Execute(
        "UPDATE users SET profile_access=? WHERE id=?", policy is null ? "" : JsonSerializer.Serialize(policy), userId);

    /// <summary>Whether the server adds company signatures to mail from phones and mail programs.</summary>
    public bool SignsOnServer() => GetMeta("signature.server") == "1";

    /// <summary>Switches that on or off.</summary>
    public void SetSignsOnServer(bool on) => SetMeta("signature.server", on ? "1" : "0");

    /// <summary>All signature templates, by name.</summary>

    public List<SignatureTemplate> SignatureTemplates() => _db.Query("SELECT id, name, html FROM signature_templates ORDER BY name, id",
        r => new SignatureTemplate(r.Long(0), r.Text(1), r.Text(2)));

    /// <summary>Adds (id 0) or changes a template. Returns its id, or 0 if there is no such one.</summary>
    public long SaveSignatureTemplate(long id, string name, string html)
    {
        if (id == 0) return _db.Insert("INSERT INTO signature_templates(name, html) VALUES(?,?)", name, html);
        return _db.Execute("UPDATE signature_templates SET name=?, html=? WHERE id=?", name, html, id) > 0 ? id : 0;
    }

    /// <summary>Removes a template and every assignment of it.</summary>
    public void DeleteSignatureTemplate(long id) => _db.Transaction(() =>
    {
        _db.Execute("DELETE FROM signature_templates WHERE id=?", id);
        _db.Execute("DELETE FROM signature_assignments WHERE template_id=?", id);
    });

    /// <summary>Every assignment of a template.</summary>

    public List<SignatureAssignment> SignatureAssignments() => _db.Query(
        "SELECT kind, target, template_id, on_replies FROM signature_assignments ORDER BY kind, target",
        r => new SignatureAssignment(r.Text(0), r.Long(1), r.Long(2), r.Int(3) != 0));

    /// <summary>Gives a template to everyone, a group or one mailbox.</summary>

    public void AssignSignature(SignatureAssignment a) => _db.Execute(
        "INSERT INTO signature_assignments(kind, target, template_id, on_replies) VALUES(?,?,?,?) " +
        "ON CONFLICT(kind, target) DO UPDATE SET template_id=excluded.template_id, on_replies=excluded.on_replies",
        a.Kind, a.Target, a.TemplateId, a.OnReplies ? 1 : 0);

    /// <summary>Takes an assignment away.</summary>

    public void RemoveSignatureAssignment(string kind, long target) =>
        _db.Execute("DELETE FROM signature_assignments WHERE kind=? AND target=?", kind, target);

    /// <summary>
    /// The template a mailbox is given: its own assignment, else that of the first of its groups by name, else the
    /// one for everyone. Null when there is none.
    /// </summary>
    public (SignatureTemplate Template, bool OnReplies)? AssignedSignature(long userId)
    {
        var all = SignatureAssignments();
        if (all.Count == 0) return null;
        var chosen = all.FirstOrDefault(a => a.Kind == "user" && a.Target == userId)
            ?? Groups().Select(g => all.FirstOrDefault(a => a.Kind == "group" && a.Target == g.Id && GroupUsers(g.Id).Contains(userId)))
                .FirstOrDefault(a => a is not null)
            ?? all.FirstOrDefault(a => a.Kind == "all");
        return chosen is null || SignatureTemplates().FirstOrDefault(t => t.Id == chosen.TemplateId) is not { } template
            ? null : (template, chosen.OnReplies);
    }
}
