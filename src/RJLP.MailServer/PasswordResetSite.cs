using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer;

/// <summary>
/// Sends a link to the recovery address of someone who forgot their password. It changes the password only:
/// webmail still asks for the authenticator code.
/// </summary>
public sealed class PasswordResets(MailStore store, ServerOptions options, Delivery delivery, ILogger<PasswordResets> log)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<DateTime>> _asked = [];

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    // A few an hour for each mailbox and each visitor, so that nobody can fill an inbox with these.
    private bool Allow(string key, int most)
    {
        lock (_gate)
        {
            var since = DateTime.UtcNow.AddHours(-1);
            foreach (var old in _asked.Where(a => a.Value.All(t => t < since)).Select(a => a.Key).ToList()) _asked.Remove(old);
            if (!_asked.TryGetValue(key, out var times)) _asked[key] = times = [];
            times.RemoveAll(t => t < since);
            if (times.Count >= most) return false;
            times.Add(DateTime.UtcNow);
            return true;
        }
    }

    private User? Eligible(User? user) => user is { Enabled: true, Directory: false } ? user : null;

    /// <summary>Sends a link if there is somewhere to send it. Says nothing either way.</summary>
    public void Ask(string email, string visitor)
    {
        if (!Allow("from " + visitor, 10) || Eligible(store.FindUser(email.Trim())) is not { } user) return;
        var recovery = store.RecoveryAddress(user.Id);
        if (recovery.Length == 0 || !Allow("for " + user.Id, 3)) return;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        store.AddReset(user.Id, Hash(token), DateTime.UtcNow.AddMinutes(30));
        var port = options.Http.HttpsPort is 443 or <= 0 ? "" : ":" + options.Http.HttpsPort;
        var domain = Delivery.DomainOf(user.Email);
        using var mail = new MimeMessage { Subject = "Reset your password" };
        mail.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{domain}"));
        mail.To.Add(MailboxAddress.Parse(recovery));
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        mail.Body = new TextPart("plain")
        {
            Text = $"Someone asked to reset the password of {user.Email}. If it was you, open this link within 30 minutes:\r\n\r\n" +
                   $"https://{options.Hostname}{port}/reset/{token}\r\n\r\nIf it was not you, do nothing.\r\n"
        };
        using var raw = new MemoryStream();
        mail.WriteCrlf(raw);
        delivery.Route($"postmaster@{domain}", [recovery], raw.ToArray(), fromServer: true);
        log.LogInformation("A password reset link was sent for {User}", user.Email);
    }

    /// <summary>Whose link this is, if it still works.</summary>
    public User? Owner(string token) => store.ResetOwner(Hash(token)) is { } id ? Eligible(store.GetUser(id)) : null;

    /// <summary>Changes the password. Returns what is wrong, or null when it is done.</summary>
    public string? Change(string token, string password)
    {
        if (Owner(token) is not { } user) return "That link no longer works.";
        if (store.PasswordRules().Problem(password) is { } problem) return problem;
        if (!store.UseReset(Hash(token))) return "That link no longer works.";
        store.SetPassword(user.Id, Passwords.Hash(password));
        store.SetMustChangePassword(user.Id, false);
        store.DeleteAppSession(user.Id, null);
        store.DeletePush(user.Id);
        log.LogWarning("The password of {User} was reset through the recovery address", user.Email);
        return null;
    }
}

/// <summary>The public pages of a password reset.</summary>
internal static class PasswordResetSite
{
    public static void Map(WebApplication app)
    {
        // Each site decides for itself whether people may reset their own passwords.
        var group = app.MapGroup("");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var options = http.RequestServices.GetRequiredService<ServerOptions>();
            if (!options.Security.PasswordReset) return Results.NotFound();
            // A way back into webmail, so it is limited to the same networks and countries.
            var rules = new SignInRules(options.Security.WebmailNetworks, options.Security.WebmailCountries, options.CountryDatabase, options.Security.WebmailBlockedCountries);
            return rules.Allows(http.Connection.RemoteIpAddress ?? IPAddress.None)
                ? await next(context)
                : Results.Text("This page cannot be used from where you are.", statusCode: 403);
        });
        static IResult Form(HttpContext http, string body, int status = 200) => PublicPage.Show(http, "Reset your password", body, status);
        static async Task<IFormCollection?> Read(HttpContext http) =>
            http.Request.HasFormContentType && http.Request.ContentLength is <= 4096 ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        static string Choose(string? problem) => (problem is null ? "" : $"<p><strong>{PublicPage.E(problem)}</strong></p>") +
            "<form method=\"post\"><label>New password<br><input type=\"password\" name=\"password\" required autocomplete=\"new-password\"></label>" +
            "<label>Again<br><input type=\"password\" name=\"again\" required autocomplete=\"new-password\"></label><button>Change password</button></form>";
        const string Gone = "<p>That link no longer works. <a href=\"/reset\">Ask for another</a>.</p>";

        group.MapGet("/reset", (HttpContext http) => Form(http,
            "<form method=\"post\"><label>Your email address<br><input type=\"email\" name=\"email\" required></label><button>Send a link</button></form>"));

        group.MapPost("/reset", async (HttpContext http, PasswordResets resets) =>
        {
            if (await Read(http) is { } form)
                resets.Ask(form["email"].ToString(), http.Connection.RemoteIpAddress?.ToString() ?? "");
            // The same answer whatever was typed, so that it tells nobody which addresses exist.
            return Form(http, "<p>If that mailbox has a recovery address, a link has been sent to it.</p>");
        });

        group.MapGet("/reset/{token}", (string token, HttpContext http, PasswordResets resets) =>
            resets.Owner(token) is null ? Form(http, Gone, 404) : Form(http, Choose(null)));

        group.MapPost("/reset/{token}", async (string token, HttpContext http, PasswordResets resets) =>
        {
            if (resets.Owner(token) is null || await Read(http) is not { } form) return Form(http, Gone, 404);
            var password = form["password"].ToString();
            var problem = password != form["again"].ToString() ? "The two passwords differ." : resets.Change(token, password);
            return problem is null ? Form(http, "<p>Your password is changed. Phones and mail programs need the new one.</p>")
                : Form(http, Choose(problem));
        });
    }
}
