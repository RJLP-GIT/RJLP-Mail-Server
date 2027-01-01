using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A token a script signs in with. Only a hash of it is kept.</summary>
public sealed record ApiToken(string Id, string Name, string Hash, bool Manage, DateTime Created, DateTime Expires);
/// <summary>A token to make, with the password of whoever makes it.</summary>
public sealed record NewApiToken(string? Name, bool Manage, int Days, string? Current);

/// <summary>Access to the administration API for scripts and other programs.</summary>
public static partial class AdminApi
{
    private const string TokenItem = "api-token";
    private const string TokenPrefix = "asm_";

    // What a token may call. Anything not listed, including whatever is added later, is refused: no mail,
    // settings, administrators, backups or upgrades.
    [GeneratedRegex(@"^GET /api/(users|users/\d+/(shares|profile)|groups|addresses|queue|trace|dashboard)$")]
    private static partial Regex ReadingCalls();

    [GeneratedRegex(@"^(POST /api/(users|groups|users/\d+/aliases)|PUT /api/(users/\d+|users/\d+/(shares|profile)|groups/\d+)" +
                    @"|DELETE /api/(aliases|users/\d+|users/\d+/shares/\d+|groups/\d+))$")]
    private static partial Regex ManagingCalls();

    private static List<ApiToken> ApiTokens(MailStore store) =>
        store.GetMeta("api.tokens") is { } json ? JsonSerializer.Deserialize<List<ApiToken>>(json) ?? [] : [];

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Lets a call with a token through, or says why not.</summary>
    private static IResult? CheckToken(HttpContext http, string token)
    {
        var services = http.RequestServices;
        var auth = services.GetRequiredService<Authenticator>();
        var from = Remote(http);
        if (auth.IsLockedOut(from)) return Fail("Too many attempts. Try again later.", 429);
        var hash = HashToken(token);
        if (ApiTokens(services.GetRequiredService<MailStore>()).FirstOrDefault(t => t.Hash == hash && t.Expires > DateTime.UtcNow) is not { } found)
        {
            auth.RecordFailure(from);
            return Results.StatusCode(401);
        }
        var call = $"{http.Request.Method} {http.Request.Path.Value}";
        if (!ReadingCalls().IsMatch(call) && !(found.Manage && ManagingCalls().IsMatch(call)))
            return Fail("This token does not allow that.", 403);
        http.Items[TokenItem] = found.Name;
        return null;
    }

    private static void MapSingleSignOn(RouteGroupBuilder api)
    {
        api.MapGet("/oidc/start", (HttpContext http, OidcService oidc) => oidc.StartAsync(http, "/api/oidc/callback", admin: true));
        api.MapGet("/oidc/callback", async (HttpContext http, OidcService oidc, AdminSessions sessions, MailStore store, ServerOptions options) =>
        {
            var result = await oidc.FinishAsync(http, admin: true);
            if (result.Email is null) return OidcService.Failed(http, result.Error!, admin: true);
            var name = options.Oidc.Admins.Select(a => a.Split('=', 2)).Where(a => a.Length == 2 &&
                a[0].Trim().Equals(result.Email, StringComparison.OrdinalIgnoreCase)).Select(a => a[1].Trim().ToLowerInvariant()).FirstOrDefault();
            if (name is null || !store.Admins().Contains(name, StringComparer.OrdinalIgnoreCase))
                return OidcService.Failed(http, $"{result.Email} is not an administrator here.", admin: true);
            SignIn(http, sessions, name, StaySignedIn.Length(result.Stay));
            return Results.Redirect("/");
        });
    }

    private static void MapTokens(RouteGroupBuilder api)
    {
        api.MapGet("/tokens", (MailStore store) => Results.Json(ApiTokens(store)
            .Select(t => new { t.Id, t.Name, t.Manage, t.Created, t.Expires })));

        api.MapPost("/tokens", (NewApiToken wanted, HttpContext http, AdminSessions sessions, MailStore store, Authenticator auth) =>
        {
            if (Confirm(http, sessions, auth, wanted.Current) is { } refused) return refused;
            var name = wanted.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100 || name.Any(char.IsControl)) return Fail("Give the token a name.");
            if (wanted.Days is < 1 or > 730) return Fail("A token can last from 1 to 730 days.");
            var tokens = ApiTokens(store);
            if (tokens.Count >= 50) return Fail("Remove a token you no longer use first.");
            var token = TokenPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var now = DateTime.UtcNow;
            tokens.Add(new ApiToken(Guid.NewGuid().ToString("N"), name, HashToken(token), wanted.Manage, now, now.AddDays(wanted.Days)));
            store.SetMeta("api.tokens", JsonSerializer.Serialize(tokens));
            Audit(http, $"made the API token {name}");
            return Results.Json(new { token });
        });

        api.MapDelete("/tokens/{id}", (string id, HttpContext http, MailStore store) =>
        {
            var tokens = ApiTokens(store);
            if (tokens.RemoveAll(t => t.Id == id) == 0) return Fail("No such token.", 404);
            store.SetMeta("api.tokens", JsonSerializer.Serialize(tokens));
            Audit(http, "removed an API token");
            return Results.Json(Done);
        });
    }
}
