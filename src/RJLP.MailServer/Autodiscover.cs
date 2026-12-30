using System.Xml;
using System.Xml.Linq;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer;

/// <summary>MobileSync Autodiscover, so phones need only an address and password.</summary>
public static class Autodiscover
{
    private static readonly XNamespace Outer = "http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006";
    private static readonly XNamespace Mobile = "http://schemas.microsoft.com/exchange/autodiscover/mobilesync/responseschema/2006";

    /// <summary>What Exchange also answers to a request it cannot act on.</summary>
    public const string Invalid = """
        <?xml version="1.0" encoding="utf-8"?>
        <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006">
          <Response>
            <Error>
              <ErrorCode>600</ErrorCode>
              <Message>Invalid Request. Autodiscover is working: mail programs send it a POST request.</Message>
              <DebugData />
            </Error>
          </Response>
        </Autodiscover>
        """;

    /// <summary>Answers POST /autodiscover/autodiscover.xml for a signed-in user.</summary>
    public static async Task HandleAsync(HttpContext http, ServerOptions options, Authenticator auth)
    {
        // What is asked for decides which switch of the mailbox applies, so the request is read first.
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0 && ms.Length < 64 * 1024)
            ms.Write(buffer, 0, read);
        ms.Position = 0;
        XDocument? request = null;
        try
        {
            // DTDs are prohibited by the default reader settings, preventing entity expansion attacks.
            using var reader = XmlReader.Create(ms, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            request = XDocument.Load(reader);
        }
        catch (XmlException) { }

        var outlook = request?.Descendants().Any(e => e.Name.LocalName == "AcceptableResponseSchema" &&
                                                      e.Value.Trim() == ClientSetup.OutlookSchema) == true;
        // Recorded at Information: these are rare, and they are where setting up a mail program first goes wrong.
        var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Autodiscover");
        var asked = ServerHost.Printable(request?.Descendants().FirstOrDefault(e => e.Name.LocalName == "EMailAddress")?.Value);
        var wanted = outlook ? "Outlook (IMAP)" : "ActiveSync";
        var client = ServerHost.Printable(http.Request.Headers.UserAgent);
        void Note(LogLevel level, string outcome) => log.Log(level, "Autodiscover for {Email} from {Address} ({Agent}), {Wanted} settings: {Outcome}",
            asked, http.Connection.RemoteIpAddress, client, wanted, outcome);

        if (await EasEndpoint.AuthenticateAsync(http, options, auth, outlook ? Protocol.Imap : Protocol.ActiveSync,
                outlook ? "Outlook autodiscover" : null) is not { } user)
        {
            Note(LogLevel.Information, http.Request.Headers.Authorization.Count == 0
                ? $"asked to sign in ({http.Response.StatusCode})" : $"sign-in refused ({http.Response.StatusCode})");
            return;
        }
        if (request is null)
        {
            Note(LogLevel.Warning, "the request was not XML");
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var port = http.Request.Host.Port is { } p && p != 443 ? $":{p}" : "";
        // Outlook 2013 SP1 and later say which version of MAPI over HTTP they speak.
        var mapi = outlook && options.Mapi.Enabled &&
                   int.TryParse(http.Request.Headers["X-MapiHttpCapability"], out var capability) && capability > 0;
        if (mapi)
        {
            // Outlook also asks about each shared mailbox, signed in as the person it is shared with.
            var store = http.RequestServices.GetRequiredService<MailStore>();
            var shared = store.AccessTo(user.Id)
                .Where(a => a.Value.SeesSomething)
                .Select(a => store.GetUser(a.Key)).OfType<User>().Where(u => u.Enabled).OrderBy(u => u.Email).ToList();
            var wantedAddress = request.Descendants().FirstOrDefault(e => e.Name.LocalName == "EMailAddress")?.Value.Trim();
            var about = shared.FirstOrDefault(u => u.Email.Equals(wantedAddress, StringComparison.OrdinalIgnoreCase)) ?? user;
            Note(LogLevel.Information, $"sent Exchange (MAPI over HTTP) settings for {about.Email}");
            http.Response.ContentType = "text/xml; charset=utf-8";
            await http.Response.WriteAsync("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                ClientSetup.Mapi(about, $"https://{options.Hostname}{port}", about.Id == user.Id ? shared : null,
                    options.Mapi.OfflineAddressBook ? RJLP.MailServer.Mapi.OfflineAddressBook.Id(store) : null), http.RequestAborted);
            return;
        }
        if (outlook)
        {
            if (ClientSetup.Outlook(options, user) is not { } answer)
            {
                Note(LogLevel.Warning, "none sent, because IMAP or the submission port is switched off");
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            Note(LogLevel.Information, $"sent for {user.Email}");
            http.Response.ContentType = "text/xml; charset=utf-8";
            await http.Response.WriteAsync("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + answer, http.RequestAborted);
            return;
        }

        var url = $"https://{options.Hostname}{port}/Microsoft-Server-ActiveSync";
        Note(LogLevel.Information, $"sent {url}");
        var document = new XDocument(
            new XElement(Outer + "Autodiscover",
                new XElement(Mobile + "Response",
                    new XElement(Mobile + "Culture", "en:us"),
                    new XElement(Mobile + "User",
                        new XElement(Mobile + "DisplayName", user.DisplayName),
                        new XElement(Mobile + "EMailAddress", user.Email)),
                    new XElement(Mobile + "Action",
                        new XElement(Mobile + "Settings",
                            new XElement(Mobile + "Server",
                                new XElement(Mobile + "Type", "MobileSync"),
                                new XElement(Mobile + "Url", url),
                                new XElement(Mobile + "Name", url)))))));
        http.Response.ContentType = "text/xml; charset=utf-8";
        await http.Response.WriteAsync("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + document, http.RequestAborted);
    }
}
