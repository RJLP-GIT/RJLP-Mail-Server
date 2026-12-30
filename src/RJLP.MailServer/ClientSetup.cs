using System.Xml.Linq;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer;

/// <summary>Settings that mail programs fetch for themselves: Thunderbird's autoconfig and Outlook's Autodiscover.</summary>
public static class ClientSetup
{
    private static readonly XNamespace Outer = "http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006";

    /// <summary>The namespace Outlook asks for when it wants IMAP and SMTP settings.</summary>
    public const string OutlookSchema = "http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a";

    private static (int Port, bool Implicit)? ImapPort(ServerOptions o) =>
        o.Imap.TlsPort > 0 ? (o.Imap.TlsPort, true) : o.Imap.Port > 0 ? (o.Imap.Port, false) : null;

    /// <summary>Thunderbird's configuration file, or null if IMAP or sending is switched off.</summary>
    public static string? Thunderbird(ServerOptions options)
    {
        if (ImapPort(options) is not { } imap || options.Smtp.SubmissionPort <= 0) return null;
        XElement Server(string element, string type, int port, string security) => new(element, new XAttribute("type", type),
            new XElement("hostname", options.Hostname), new XElement("port", port), new XElement("socketType", security),
            new XElement("authentication", "password-cleartext"), new XElement("username", "%EMAILADDRESS%"));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + new XDocument(new XElement("clientConfig", new XAttribute("version", "1.1"),
            new XElement("emailProvider", new XAttribute("id", options.Hostname),
                options.Domains.Select(d => new XElement("domain", d)),
                new XElement("displayName", options.Hostname),
                Server("incomingServer", "imap", imap.Port, imap.Implicit ? "SSL" : "STARTTLS"),
                Server("outgoingServer", "smtp", options.Smtp.SubmissionPort, "STARTTLS"))));
    }

    /// <summary>Outlook's answer for an IMAP account, or null if IMAP or sending is switched off.</summary>
    public static XDocument? Outlook(ServerOptions options, User user)
    {
        if (ImapPort(options) is not { } imap || options.Smtp.SubmissionPort <= 0) return null;
        XNamespace ns = OutlookSchema;
        XElement Protocol(string type, int port, string encryption) => new(ns + "Protocol",
            new XElement(ns + "Type", type), new XElement(ns + "Server", options.Hostname), new XElement(ns + "Port", port),
            new XElement(ns + "LoginName", user.Email), new XElement(ns + "DomainRequired", "off"), new XElement(ns + "SPA", "off"),
            new XElement(ns + "SSL", "on"), new XElement(ns + "Encryption", encryption), new XElement(ns + "AuthRequired", "on"));
        return new XDocument(new XElement(Outer + "Autodiscover", new XElement(ns + "Response",
            new XElement(ns + "User", new XElement(ns + "DisplayName", user.DisplayName)),
            new XElement(ns + "Account", new XElement(ns + "AccountType", "email"), new XElement(ns + "Action", "settings"),
                Protocol("IMAP", imap.Port, imap.Implicit ? "SSL" : "TLS"), Protocol("SMTP", options.Smtp.SubmissionPort, "TLS")))));
    }

    /// <summary>
    /// What tells Outlook to treat this as an Exchange server and use MAPI over HTTP (MS-OXDSCLI). Sent only to
    /// an Outlook that says it can, and only when MAPI is switched on.
    /// </summary>
    /// <param name="origin">The https address the request came to, without a path.</param>
    /// <param name="shared">Other mailboxes to open alongside, because their owners share something.</param>
    public static XDocument Mapi(User user, string origin, IEnumerable<User>? shared = null, Guid? addressBook = null)
    {
        XNamespace ns = OutlookSchema;
        XElement Urls(string name, string path)
        {
            var url = $"{origin}{path}/?MailboxId={user.Id}";
            return new(ns + name, new XElement(ns + "InternalUrl", url), new XElement(ns + "ExternalUrl", url));
        }
        // Where free/busy and out-of-office are asked for.
        XElement Web(string name) => new(ns + name, new XElement(ns + "Protocol", new XElement(ns + "Type", "EXCH"),
            new XElement(ns + "ASUrl", origin + RJLP.MailServer.Mapi.ExchangeWebServices.Path),
            new XElement(ns + "EwsUrl", origin + RJLP.MailServer.Mapi.ExchangeWebServices.Path),
            new XElement(ns + "OOFUrl", origin + RJLP.MailServer.Mapi.ExchangeWebServices.Path),
            addressBook is { } book ? new XElement(ns + "OABUrl", $"{origin}/OAB/{book}/") : null));
        return new XDocument(new XElement(Outer + "Autodiscover", new XElement(ns + "Response",
            new XElement(ns + "User",
                new XElement(ns + "DisplayName", user.DisplayName),
                new XElement(ns + "LegacyDN", RJLP.MailServer.Mapi.MapiMailbox.DnOf(user.Email)),
                new XElement(ns + "AutoDiscoverSMTPAddress", user.Email)),
            new XElement(ns + "Account",
                new XElement(ns + "AccountType", "email"),
                new XElement(ns + "Action", "settings"),
                new XElement(ns + "Protocol", new XAttribute("Type", "mapiHttp"), new XAttribute("Version", "1"),
                    Urls("MailStore", RJLP.MailServer.Mapi.MapiEndpoint.MailboxPath),
                    Urls("AddressBook", RJLP.MailServer.Mapi.MapiEndpoint.AddressBookPath)),
                new XElement(ns + "Protocol", new XElement(ns + "Type", "WEB"), Web("Internal"), Web("External")),
                (shared ?? []).Select(other => new XElement(ns + "AlternativeMailbox",
                    new XElement(ns + "Type", "Delegate"),
                    new XElement(ns + "DisplayName", other.DisplayName),
                    new XElement(ns + "SmtpAddress", other.Email)))))));
    }

}
