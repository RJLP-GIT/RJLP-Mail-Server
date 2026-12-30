using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;

namespace RJLP.MailServer;

/// <summary>
/// What someone needs to add their mailbox to a phone or program: a public page of instructions and a
/// configuration profile for iPhone and iPad. Neither holds a password or says whether a mailbox exists.
/// </summary>
public static class DeviceSetup
{
    /// <summary>The address as given, if it is one in a mail domain of this server; otherwise null.</summary>
    public static string? Address(ServerOptions options, string? email)
    {
        var text = email?.Trim() ?? "";
        var at = text.IndexOf('@');
        return at > 0 && text.Length <= 254 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '-' or '_' or '+' or '\'') &&
               options.Domains.Contains(text[(at + 1)..], StringComparer.OrdinalIgnoreCase) ? text : null;
    }

    private static int HttpsPort(ServerOptions o) => o.Http.HttpsPort > 0 ? o.Http.HttpsPort : 443;

    /// <summary>The server's address as a browser would write it.</summary>
    public static string BaseUrl(ServerOptions o) => $"https://{o.Hostname}{(HttpsPort(o) == 443 ? "" : ":" + HttpsPort(o))}";

    /// <summary>An unsigned configuration profile adding an Exchange ActiveSync account. The phone asks for the password.</summary>
    public static byte[] AppleProfile(ServerOptions options, string email)
    {
        // The same address gives the same identifiers, so installing again replaces the account rather than adding one.
        static string Id(string seed) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16)).ToString().ToUpperInvariant();
        var reversed = string.Join('.', options.Hostname.Split('.').Reverse());
        static object[] Pair(string key, object value) => [new XElement("key", key), value switch
        {
            bool flag => new XElement(flag ? "true" : "false"),
            int number => new XElement("integer", number),
            XElement element => element,
            _ => new XElement("string", value)
        }];
        var host = HttpsPort(options) == 443 ? options.Hostname : $"{options.Hostname}:{HttpsPort(options)}";
        var account = new XElement("dict",
            Pair("PayloadType", "com.apple.eas.account"), Pair("PayloadVersion", 1),
            Pair("PayloadIdentifier", $"{reversed}.eas.{email}"), Pair("PayloadUUID", Id("account " + email)),
            Pair("PayloadDisplayName", "Mail, contacts and calendar"), Pair("EmailAddress", email),
            Pair("Host", host), Pair("UserName", email), Pair("SSL", true));
        var profile = new XElement("plist", new XAttribute("version", "1.0"), new XElement("dict",
            Pair("PayloadContent", new XElement("array", account)),
            Pair("PayloadDisplayName", email), Pair("PayloadDescription", $"Adds {email} on {options.Hostname}."),
            Pair("PayloadIdentifier", $"{reversed}.profile.{email}"), Pair("PayloadType", "Configuration"),
            Pair("PayloadUUID", Id("profile " + email)), Pair("PayloadVersion", 1)));
        return Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" + profile);
    }

    // Signed with the server's certificate, iPhone shows the profile as verified. Unsigned it still installs.
    private static byte[] Sign(byte[] profile, X509Certificate2 certificate, ILogger log)
    {
        foreach (var chain in new[] { X509IncludeOption.WholeChain, X509IncludeOption.EndCertOnly })
            try
            {
                var signed = new SignedCms(new ContentInfo(profile));
                signed.ComputeSignature(new CmsSigner(certificate) { IncludeOption = chain }, silent: true);
                return signed.Encode();
            }
            catch (CryptographicException ex) { log.LogDebug("Profile not signed with {Chain}: {Error}", chain, ex.Message); }
        return profile;
    }

    /// <summary>GET /setup/iphone.mobileconfig?email=</summary>
    public static IResult Profile(string? email, ServerOptions options, CertificateProvider certificates, ILoggerFactory logs) =>
        Address(options, email) is not { } address
            ? Results.Text("Give an address of this server, as in /setup?email=you@example.com", "text/plain", statusCode: 400)
            : Results.File(Sign(AppleProfile(options, address), certificates.Leaf, logs.CreateLogger("Setup")),
                "application/x-apple-aspen-config", "mail.mobileconfig");

    /// <summary>GET /setup?email=</summary>
    public static IResult Page(HttpContext http, string? email, ServerOptions options)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var address = Address(options, email);
        var shown = E(address ?? "your full email address");
        var server = E(options.Hostname + (HttpsPort(options) == 443 ? "" : ":" + HttpsPort(options)));
        var imap = options.Imap.TlsPort > 0 ? $"<li>Incoming: IMAP, server {E(options.Hostname)}, port {options.Imap.TlsPort}, SSL/TLS</li>" : "";
        var smtp = options.Smtp.SubmissionPort > 0 ? $"<li>Outgoing: SMTP, server {E(options.Hostname)}, port {options.Smtp.SubmissionPort}, STARTTLS</li>" : "";
        var apple = address is null
            ? "<form method=\"get\" action=\"/setup\"><label>Your email address <input type=\"email\" name=\"email\" required></label> <button>Continue</button></form>"
            : $"""
              <p><a class="button" href="/setup/iphone.mobileconfig?email={E(Uri.EscapeDataString(address))}">Set up this iPhone or iPad</a></p>
              <ol><li>Open this page in <b>Safari</b> and tap the button, then <b>Allow</b>.</li>
              <li>Open <b>Settings</b>, tap <b>Profile Downloaded</b>, then <b>Install</b>.</li>
              <li>Enter your password when asked.</li></ol>
              """;
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Set up your mail</title>
            <style>body{font:16px/1.5 system-ui,sans-serif;max-width:34rem;margin:2rem auto;padding:0 1rem}
            .button{display:inline-block;background:#1f4e9a;color:#fff;padding:.7rem 1.2rem;border-radius:.4rem;text-decoration:none}
            input,button{font:inherit;padding:.4rem}</style></head><body>
            <h1>Set up your mail</h1><p>Account: <b>{{shown}}</b></p>
            <h2>iPhone and iPad</h2>{{apple}}
            <p>By hand: Settings, Mail, Accounts, Add Account, <b>Microsoft Exchange</b>. Enter the address, choose
            to configure manually, then server <b>{{server}}</b>, username <b>{{shown}}</b> and your password.</p>
            <h2>Android</h2><p>In the mail app add an <b>Exchange</b> (ActiveSync) account. Server <b>{{server}}</b>,
            username <b>{{shown}}</b>, security SSL/TLS.</p>
            <h2>Computers</h2><ul>{{imap}}{{smtp}}<li>Username: {{shown}}</li></ul>
            </body></html>
            """, "text/html; charset=utf-8");
    }
}
