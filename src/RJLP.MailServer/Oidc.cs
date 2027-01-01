using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RJLP.MailServer;

/// <summary>Who the identity provider says has signed in, or what went wrong.</summary>
public sealed record OidcResult(string? Email, bool Admin, string? Error, int? Stay = null);

/// <summary>
/// Single sign-on with OpenID Connect: the authorization code flow with PKCE. The identity token is read from the
/// provider's own answer over TLS, which OpenID Connect Core 3.1.3.7 accepts in place of checking its signature.
/// </summary>
public sealed class OidcService
{
    /// <summary>Ties an answer to the browser that asked.</summary>
    public const string Cookie = "__Host-rjlp-mail-sso";

    private sealed record Pending(string Verifier, string Nonce, string Redirect, string Browser, bool Admin, DateTime Expires, int? Stay = null);

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly ServerOptions _options;
    private readonly ILogger<OidcService> _log;

    public OidcService(ServerOptions options, ILogger<OidcService> log)
    {
        (_options, _log) = (options, log);
        var web = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        Fetch = async (request, ct) =>
        {
            using var response = await web.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct);
        };
    }

    /// <summary>Asks the provider. Replaced in tests.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<string>> Fetch { get; set; }

    public bool Offered => _options.Oidc is { Enabled: true, Issuer.Length: > 0, ClientId.Length: > 0 };

    private static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string value) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    private async Task<(string Issuer, Uri Authorize, Uri Token)> DiscoverAsync(CancellationToken ct)
    {
        var issuer = _options.Oidc.Issuer.TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, issuer + "/.well-known/openid-configuration");
        if (request.RequestUri!.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("The issuer must be an https address.");
        using var document = JsonDocument.Parse(await Fetch(request, ct));
        var root = document.RootElement;
        Uri Https(string name) => new Uri(root.GetProperty(name).GetString()!) is { Scheme: "https" } url
            ? url : throw new InvalidDataException($"The provider's {name} is not an https address.");
        var named = root.GetProperty("issuer").GetString()!;
        if (named.TrimEnd('/') != issuer) throw new InvalidDataException("The provider names a different issuer.");
        return (named, Https("authorization_endpoint"), Https("token_endpoint"));
    }

    /// <summary>Where to send the browser, having noted what to expect back.</summary>
    public async Task<IResult> StartAsync(HttpContext http, string callbackPath, bool admin)
    {
        if (!Offered) return Results.NotFound();
        try
        {
            var provider = await DiscoverAsync(http.RequestAborted);
            foreach (var old in _pending.Where(p => p.Value.Expires < DateTime.UtcNow).Select(p => p.Key).ToList())
                _pending.TryRemove(old, out _);
            if (_pending.Count > 10_000) return Failed(http, "Too many sign-ins are under way. Try again shortly.", admin);
            var (state, verifier, nonce, browser) = (Random(), Random(), Random(), Random());
            // The webmail address is the server's own name; the administration pages are reached as they are reached.
            var port = http.Request.Host.Port is { } p && p != 443 ? $":{p}" : "";
            var redirect = $"https://{(admin ? http.Request.Host.Value : _options.Hostname + port)}{callbackPath}";
            _pending[state] = new Pending(verifier, nonce, redirect, Hash(browser), admin, DateTime.UtcNow.AddMinutes(10),
                int.TryParse(http.Request.Query["stay"], out var stay) ? stay : null);
            http.Response.Cookies.Append(Cookie, browser, new CookieOptions
                { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromMinutes(10) });
            var query = new Dictionary<string, string>
            {
                ["response_type"] = "code", ["client_id"] = _options.Oidc.ClientId, ["redirect_uri"] = redirect,
                ["scope"] = "openid email", ["state"] = state, ["nonce"] = nonce,
                ["code_challenge"] = Hash(verifier), ["code_challenge_method"] = "S256"
            };
            var address = provider.Authorize.AbsoluteUri;
            return Results.Redirect(address + (address.Contains('?') ? "&" : "?") +
                string.Join('&', query.Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value)}")));
        }
        catch (Exception ex) when (Expected(ex))
        {
            _log.LogError("Single sign-on could not be started: {Error}", ex.Message);
            return Failed(http, "The sign-in service cannot be reached.", admin);
        }
    }

    /// <summary>Checks the provider's answer and says who it names.</summary>
    public async Task<OidcResult> FinishAsync(HttpContext http, bool admin)
    {
        var query = http.Request.Query;
        var browser = http.Request.Cookies[Cookie] ?? "";
        http.Response.Cookies.Delete(Cookie, new CookieOptions { Secure = true, Path = "/" });
        if (!Offered || !_pending.TryRemove(query["state"].ToString(), out var pending) || pending.Expires < DateTime.UtcNow ||
            pending.Admin != admin || pending.Browser != Hash(browser))
            return new(null, admin, "That sign-in has expired. Start again.");
        if (query["code"].ToString() is not { Length: > 0 } code) return new(null, admin, "The sign-in was not completed.");
        try
        {
            var provider = await DiscoverAsync(http.RequestAborted);
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = pending.Redirect,
                ["client_id"] = _options.Oidc.ClientId, ["code_verifier"] = pending.Verifier
            };
            if (_options.Oidc.ClientSecret.Length > 0) form["client_secret"] = _options.Oidc.ClientSecret;
            using var request = new HttpRequestMessage(HttpMethod.Post, provider.Token) { Content = new FormUrlEncodedContent(form) };
            using var answer = JsonDocument.Parse(await Fetch(request, http.RequestAborted));
            var parts = answer.RootElement.GetProperty("id_token").GetString()!.Split('.');
            using var token = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var claims = token.RootElement;
            string Text(string name) => claims.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var audience = claims.GetProperty("aud");
            var ours = audience.ValueKind == JsonValueKind.Array
                ? audience.EnumerateArray().Any(a => a.GetString() == _options.Oidc.ClientId)
                : audience.GetString() == _options.Oidc.ClientId;
            if (Text("iss") != provider.Issuer || !ours || Text("nonce") != pending.Nonce ||
                DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64()) < DateTimeOffset.UtcNow)
                return new(null, admin, "The sign-in service gave an answer that does not check out.");
            var verified = claims.TryGetProperty("email_verified", out var checkedIt) &&
                           (checkedIt.ValueKind == JsonValueKind.True || checkedIt.ValueKind == JsonValueKind.String && checkedIt.GetString() == "true");
            // An address the provider has not checked may be anyone's, unless the administrator vouches for the provider.
            var email = verified || _options.Oidc.TrustUnverifiedEmail ? Text("email") : "";
            return email.Contains('@') ? new(email, admin, null, pending.Stay) : new(null, admin, "The sign-in service did not give a verified email address.");
        }
        catch (Exception ex) when (Expected(ex))
        {
            _log.LogError("Single sign-on failed: {Error}", ex.Message);
            return new(null, admin, "The sign-in could not be completed.");
        }
    }

    private static bool Expected(Exception ex) => ex is HttpRequestException or InvalidDataException or JsonException or FormatException
        or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or UriFormatException or TaskCanceledException
        or ArgumentException;

    /// <summary>The page shown when signing in did not work.</summary>
    public static IResult Failed(HttpContext http, string problem, bool admin) => PublicPage.Show(http, "Sign-in failed",
        $"<p>{PublicPage.E(problem)}</p><p><a href=\"{(admin ? "/" : "/mail")}\">Back</a></p>", 403);
}
