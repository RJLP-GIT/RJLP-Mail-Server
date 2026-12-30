using System.Text;
using System.Xml;
using System.Xml.Linq;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Dav;

/// <summary>
/// CalDAV (RFC 4791) and CardDAV (RFC 6352) over the same contacts, events and tasks that ActiveSync serves.
/// Addresses: /dav/principals/{email}/, /dav/calendars/{email}/{folder}/{name}.ics and
/// /dav/addressbooks/{email}/{folder}/{name}.vcf.
/// </summary>
public sealed class DavEndpoint(MailStore store, ServerOptions options, Authenticator auth)
{
    private static readonly XNamespace D = "DAV:", C = "urn:ietf:params:xml:ns:caldav", A = "urn:ietf:params:xml:ns:carddav",
        S = "http://calendarserver.org/ns/";

    private const string TokenPrefix = "urn:activesync:sync:";
    private const int MaxResource = 1_000_000;

    /// <summary>Methods the endpoint answers.</summary>
    public static readonly string[] Methods = ["OPTIONS", "PROPFIND", "PROPPATCH", "REPORT", "GET", "HEAD", "PUT", "DELETE", "MKCALENDAR", "MKCOL"];

    private sealed record Target(string Area, FolderView? Folder, string? Name);

    /// <summary>Handles every request under /dav.</summary>
    public async Task HandleAsync(HttpContext http)
    {
        if (await EasEndpoint.AuthenticateAsync(http, options, auth, Protocol.Dav) is not { } user) return;
        var response = http.Response;
        response.Headers["DAV"] = "1, 3, access-control, calendar-access, addressbook";
        var method = http.Request.Method;
        http.RequestServices.GetRequiredService<ILogger<DavEndpoint>>()
            .LogDebug("{User} DAV {Method} {Path}", user.Email, method, http.Request.Path.Value);
        if (method == "OPTIONS")
        {
            response.Headers.Allow = string.Join(", ", Methods);
            return;
        }

        var parts = (http.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        if (Resolve(user, parts) is not { } target)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        try
        {
            switch (method)
            {
                case "PROPFIND": await PropfindAsync(http, user, target); break;
                case "REPORT" when target is { Folder: not null, Name: null }: await ReportAsync(http, user, target.Folder); break;
                case "PROPPATCH": await ProppatchAsync(http); break;
                case "GET" or "HEAD" when target.Name is not null: await GetAsync(http, target.Folder!, target.Name); break;
                case "PUT" when target.Name is not null: await PutAsync(http, user, target.Folder!, target.Name); break;
                case "DELETE" when target.Name is not null: Delete(http, target.Folder!, target.Name); break;
                default: response.StatusCode = StatusCodes.Status403Forbidden; break;
            }
        }
        catch (XmlException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
        }
    }

    private Target? Resolve(User user, string[] parts)
    {
        if (parts.Length == 0) return new Target("root", null, null);
        var area = parts[0];
        if (area is not ("principals" or "calendars" or "addressbooks") || parts.Length < 2 || parts.Length > 4 ||
            !parts[1].Equals(user.Email, StringComparison.OrdinalIgnoreCase) || area == "principals" && parts.Length > 2)
            return null;
        if (parts.Length == 2) return new Target(area, null, null);
        if (!long.TryParse(parts[2], out var id) || Collections(user, area).FirstOrDefault(f => f.Id == id) is not { } folder) return null;
        return new Target(area, folder, parts.Length == 4 ? parts[3] : null);
    }

    private IEnumerable<FolderView> Collections(User user, string area) => store.VisibleFolders(user.Id).Where(f =>
        area == "calendars" ? f.Kind is FolderKind.Calendar or FolderKind.Tasks : f.Kind == FolderKind.Contacts);

    private static string Extension(FolderView folder) => folder.Kind == FolderKind.Contacts ? ".vcf" : ".ics";

    private static string ContentType(FolderView folder) =>
        folder.Kind == FolderKind.Contacts ? "text/vcard; charset=utf-8" : "text/calendar; charset=utf-8";

    private static string Area(FolderView folder) => folder.Kind == FolderKind.Contacts ? "addressbooks" : "calendars";

    private static string Home(User user, string area) => $"/dav/{area}/{Uri.EscapeDataString(user.Email)}/";

    private static string Href(User user, FolderView folder, string? name = null) =>
        Home(user, Area(folder)) + folder.Id + "/" + (name is null ? "" : Uri.EscapeDataString(name));

    private static string ETag(DavItem item) => $"\"{item.Id}-{item.Version}\"";

    private List<DavItem> Items(FolderView folder) => store.DavItems(folder.OwnerId, folder.Id, Extension(folder));

    // ---- properties ----

    private static XElement Link(XName name, string href) => new(name, new XElement(D + "href", href));

    private static List<XElement> Common(User user) =>
    [
        Link(D + "current-user-principal", Home(user, "principals")),
        Link(D + "principal-URL", Home(user, "principals")),
        Link(C + "calendar-home-set", Home(user, "calendars")),
        Link(A + "addressbook-home-set", Home(user, "addressbooks"))
    ];

    private static XElement Privileges(bool write)
    {
        string[] names = write ? ["read", "write", "write-content", "bind", "unbind", "read-current-user-privilege-set"]
            : ["read", "read-current-user-privilege-set"];
        return new XElement(D + "current-user-privilege-set", names.Select(n => new XElement(D + "privilege", new XElement(D + n))));
    }

    private List<XElement> Collection(User user, FolderView folder, List<DavItem> items)
    {
        var calendar = folder.Kind != FolderKind.Contacts;
        var point = SyncPoint(folder, items);
        var reports = new[] { D + "sync-collection", calendar ? C + "calendar-multiget" : A + "addressbook-multiget",
            calendar ? C + "calendar-query" : A + "addressbook-query" };
        var result = Common(user);
        result.AddRange(
        [
            new XElement(D + "resourcetype", new XElement(D + "collection"),
                calendar ? new XElement(C + "calendar") : new XElement(A + "addressbook")),
            new XElement(D + "displayname", folder.Name),
            Link(D + "owner", Home(user, "principals")),
            new XElement(S + "getctag", point),
            new XElement(D + "sync-token", TokenPrefix + point),
            new XElement(D + "supported-report-set", reports.Select(r =>
                new XElement(D + "supported-report", new XElement(D + "report", new XElement(r))))),
            Privileges(folder.CanWrite)
        ]);
        result.Add(calendar
            ? new XElement(C + "supported-calendar-component-set",
                new XElement(C + "comp", new XAttribute("name", folder.Kind == FolderKind.Tasks ? "VTODO" : "VEVENT")))
            : new XElement(A + "supported-address-data", new XElement(A + "address-data-type",
                new XAttribute("content-type", "text/vcard"), new XAttribute("version", "3.0"))));
        return result;
    }

    private static List<XElement> Resource(FolderView folder, DavItem item, bool data)
    {
        var result = new List<XElement>
        {
            new(D + "getetag", ETag(item)),
            new(D + "getcontenttype", ContentType(folder)),
            new(D + "resourcetype"),
            Privileges(folder.CanWrite)
        };
        if (!data) return result;
        var bytes = DavConvert.Write(item, folder.Folder.Type);
        result.Add(new XElement(D + "getcontentlength", bytes.Length));
        // XML cannot carry most control characters.
        var text = new string(Encoding.UTF8.GetString(bytes).Where(c => c is '\t' or '\n' or '\r' || c >= ' ').ToArray());
        result.Add(new XElement(folder.Kind == FolderKind.Contacts ? A + "address-data" : C + "calendar-data", text));
        return result;
    }

    /// <summary>A response listing the properties asked for that exist, and those that do not.</summary>
    private static XElement Response(string href, List<XElement> properties, List<XName>? wanted)
    {
        var found = wanted is null ? properties : properties.Where(p => wanted.Contains(p.Name)).ToList();
        var missing = wanted?.Where(w => properties.All(p => p.Name != w)).ToList() ?? [];
        var response = new XElement(D + "response", new XElement(D + "href", href));
        if (found.Count > 0 || missing.Count == 0)
            response.Add(new XElement(D + "propstat", new XElement(D + "prop", found), new XElement(D + "status", "HTTP/1.1 200 OK")));
        if (missing.Count > 0)
            response.Add(new XElement(D + "propstat", new XElement(D + "prop", missing.Select(m => new XElement(m))),
                new XElement(D + "status", "HTTP/1.1 404 Not Found")));
        return response;
    }

    private static async Task<XElement?> ReadXmlAsync(HttpContext http)
    {
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            if (body.Length + read > MaxResource) throw new XmlException("Too large.");
            body.Write(buffer, 0, read);
        }
        if (body.Length == 0) return null;
        body.Position = 0;
        // Document type declarations are refused, which rules out entity expansion.
        using var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader).Root;
    }

    private static List<XName>? Wanted(XElement? request) =>
        request?.Element(D + "prop")?.Elements().Select(e => e.Name).ToList();

    private static async Task MultiStatusAsync(HttpContext http, IEnumerable<object> content)
    {
        var root = new XElement(D + "multistatus", new XAttribute(XNamespace.Xmlns + "d", D.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "c", C.NamespaceName), new XAttribute(XNamespace.Xmlns + "card", A.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "cs", S.NamespaceName), content);
        http.Response.StatusCode = StatusCodes.Status207MultiStatus;
        http.Response.ContentType = "application/xml; charset=utf-8";
        await http.Response.WriteAsync("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root.ToString(SaveOptions.DisableFormatting),
            http.RequestAborted);
    }

    private async Task PropfindAsync(HttpContext http, User user, Target target)
    {
        var wanted = Wanted(await ReadXmlAsync(http));
        var deeper = http.Request.Headers["Depth"].ToString() != "0";
        var responses = new List<XElement>();
        if (target.Name is not null)
        {
            var item = Items(target.Folder!).FirstOrDefault(i => i.Name == target.Name);
            if (item is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            responses.Add(Response(Href(user, target.Folder!, item.Name), Resource(target.Folder!, item, data: true), wanted));
        }
        else if (target.Folder is { } folder)
        {
            var items = Items(folder);
            responses.Add(Response(Href(user, folder), Collection(user, folder, items), wanted));
            if (deeper)
            {
                var data = wanted?.Any(w => w.LocalName is "calendar-data" or "address-data" or "getcontentlength") == true;
                responses.AddRange(items.Select(i => Response(Href(user, folder, i.Name), Resource(folder, i, data), wanted)));
            }
        }
        else
        {
            var properties = Common(user);
            var principal = target.Area == "principals";
            properties.Add(new XElement(D + "resourcetype", new XElement(D + "collection"),
                principal ? new XElement(D + "principal") : null));
            properties.Add(new XElement(D + "displayname", user.DisplayName));
            if (principal) properties.Add(Link(C + "calendar-user-address-set", "mailto:" + user.Email));
            var path = target.Area == "root" ? "/dav/" : Home(user, target.Area);
            responses.Add(Response(path, properties, wanted));
            if (deeper && target.Area is "calendars" or "addressbooks")
                responses.AddRange(Collections(user, target.Area).Select(f =>
                    Response(Href(user, f), Collection(user, f, Items(f)), wanted)));
        }
        await MultiStatusAsync(http, responses);
    }

    // Names and colours are the client's own business; say politely that they are not stored here.
    private static async Task ProppatchAsync(HttpContext http)
    {
        var request = await ReadXmlAsync(http);
        var names = request?.Descendants(D + "prop").Elements().Select(e => new XElement(e.Name)).ToList() ?? [];
        await MultiStatusAsync(http, [new XElement(D + "response", new XElement(D + "href", http.Request.Path.Value),
            new XElement(D + "propstat", new XElement(D + "prop", names), new XElement(D + "status", "HTTP/1.1 403 Forbidden")))]);
    }

    // ---- reports ----

    private long SyncPoint(FolderView folder, List<DavItem> items) =>
        store.DavSyncPoint(folder.Id, string.Join('\n', items.Select(i => $"{i.Id} {i.Version} {i.Name}")));

    private async Task ReportAsync(HttpContext http, User user, FolderView folder)
    {
        if (await ReadXmlAsync(http) is not { } request)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var wanted = Wanted(request);
        var items = Items(folder);
        XElement Found(DavItem i) => Response(Href(user, folder, i.Name), Resource(folder, i, data: true), wanted);
        XElement Gone(string href) => new(D + "response", new XElement(D + "href", href), new XElement(D + "status", "HTTP/1.1 404 Not Found"));

        if (request.Name == C + "calendar-multiget" || request.Name == A + "addressbook-multiget")
        {
            var byName = items.ToDictionary(i => i.Name, StringComparer.Ordinal);
            await MultiStatusAsync(http, request.Elements(D + "href").Take(1000).Select(h =>
            {
                var name = Uri.UnescapeDataString(h.Value.Trim().Split('/')[^1]);
                return byName.TryGetValue(name, out var item) ? Found(item) : Gone(h.Value);
            }).ToList());
        }
        else if (request.Name == C + "calendar-query")
        {
            var kind = folder.Kind == FolderKind.Tasks ? "VTODO" : "VEVENT";
            var component = request.Element(C + "filter")?.Element(C + "comp-filter")?.Element(C + "comp-filter");
            var matches = component is null || (string?)component.Attribute("name") == kind ? items : [];
            if (kind == "VEVENT" && component?.Element(C + "time-range") is { } range)
            {
                DateTime Bound(string name, DateTime otherwise) =>
                    VObject.Time(new VProperty("X", (string?)range.Attribute(name) ?? "", [])) ?? otherwise;
                var from = Bound("start", DateTime.MinValue);
                var to = Bound("end", DateTime.UtcNow.AddYears(20));
                matches = matches.Where(i => Recurrence.Occurrences(PimData.Parse(i.Data), from, to).Any()).ToList();
            }
            await MultiStatusAsync(http, matches.Select(Found).ToList());
        }
        else if (request.Name == A + "addressbook-query")
        {
            // Every contact is returned; clients apply their own search to what they receive.
            await MultiStatusAsync(http, items.Select(Found).ToList());
        }
        else if (request.Name == D + "sync-collection")
        {
            var token = request.Element(D + "sync-token")?.Value.Trim() ?? "";
            var known = new Dictionary<long, (int Version, string Name)>();
            if (token.Length > 0)
            {
                var state = token.StartsWith(TokenPrefix, StringComparison.Ordinal) && long.TryParse(token[TokenPrefix.Length..], out var point)
                    ? store.DavState(folder.Id, point) : null;
                if (state is null)
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    http.Response.ContentType = "application/xml; charset=utf-8";
                    await http.Response.WriteAsync(new XElement(D + "error", new XElement(D + "valid-sync-token")).ToString());
                    return;
                }
                foreach (var line in state.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var fields = line.Split(' ', 3);
                    known[long.Parse(fields[0])] = (int.Parse(fields[1]), fields[2]);
                }
            }
            var content = new List<XElement>();
            content.AddRange(items.Where(i => !known.TryGetValue(i.Id, out var was) || was != (i.Version, i.Name)).Select(Found));
            var names = items.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
            content.AddRange(known.Values.Where(k => !names.Contains(k.Name)).Select(k => Gone(Href(user, folder, k.Name))));
            content.Add(new XElement(D + "sync-token", TokenPrefix + SyncPoint(folder, items)));
            await MultiStatusAsync(http, content);
        }
        else http.Response.StatusCode = StatusCodes.Status403Forbidden;
    }

    // ---- resources ----

    private async Task GetAsync(HttpContext http, FolderView folder, string name)
    {
        if (Items(folder).FirstOrDefault(i => i.Name == name) is not { } item)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var bytes = DavConvert.Write(item, folder.Folder.Type);
        http.Response.ContentType = ContentType(folder);
        http.Response.Headers.ETag = ETag(item);
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.ContentLength = bytes.Length;
        if (http.Request.Method == "GET") await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }

    /// <summary>True if the request's If-Match and If-None-Match headers allow a change.</summary>
    private static bool Allowed(HttpRequest request, DavItem? item)
    {
        var match = request.Headers.IfMatch.ToString();
        if (match.Length > 0 && (item is null || match != "*" && match != ETag(item))) return false;
        return request.Headers.IfNoneMatch.ToString() != "*" || item is null;
    }

    private async Task PutAsync(HttpContext http, User user, FolderView folder, string name)
    {
        var response = http.Response;
        if (!folder.CanWrite) { response.StatusCode = StatusCodes.Status403Forbidden; return; }
        if (name.Length > 200 || name.Any(char.IsControl)) { response.StatusCode = StatusCodes.Status400BadRequest; return; }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            if (body.Length + read > MaxResource) { response.StatusCode = StatusCodes.Status413PayloadTooLarge; return; }
            body.Write(buffer, 0, read);
        }
        var raw = body.ToArray();

        var items = Items(folder);
        var item = items.FirstOrDefault(i => i.Name == name);
        if (!Allowed(http.Request, item)) { response.StatusCode = StatusCodes.Status412PreconditionFailed; return; }
        var owner = store.GetUser(folder.OwnerId)!;
        if (store.IsOverQuota(owner)) { response.StatusCode = StatusCodes.Status507InsufficientStorage; return; }

        var existing = item is null ? [] : PimData.Parse(item.Data);
        List<WbxmlNode> fields;
        string? uid;
        byte[] data;
        try
        {
            var document = VObject.Parse(Encoding.UTF8.GetString(raw)) ?? throw new ArgumentException("Not a calendar or contact.");
            (fields, uid) = folder.Kind switch
            {
                FolderKind.Contacts => (DavConvert.ReadContact(document, existing), document.Text("UID")),
                FolderKind.Tasks => (DavConvert.ReadTask(document, existing),
                    document.Children.FirstOrDefault(c => c.Name == "VTODO")?.Text("UID")),
                _ => (DavConvert.ReadEvent(document, owner, existing),
                    document.Children.FirstOrDefault(c => c.Name == "VEVENT")?.Text("UID"))
            };
            data = PimData.Serialize(fields);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or WbxmlException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsync(ex.Message);
            return;
        }

        // One event, one entry: a second copy under another name would appear twice on every device.
        if (item is null && !string.IsNullOrEmpty(uid) && items.FirstOrDefault(i => UidOf(folder, i) == uid) is { } twin)
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            response.ContentType = "application/xml; charset=utf-8";
            var space = folder.Kind == FolderKind.Contacts ? A : C;
            await response.WriteAsync(new XElement(D + "error", new XElement(space + "no-uid-conflict",
                new XElement(D + "href", Href(user, folder, twin.Name)))).ToString());
            return;
        }

        long id;
        if (item is null) id = store.AddItem(folder.OwnerId, folder.Id, data);
        else
        {
            id = item.Id;
            store.UpdateItem(folder.OwnerId, id, data);
        }
        store.SetDav(id, name, uid, raw);
        response.StatusCode = item is null ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
        response.Headers.ETag = ETag(Items(folder).First(i => i.Id == id));
    }

    private static string? UidOf(FolderView folder, DavItem item) => folder.Kind == FolderKind.Calendar
        ? PimData.Parse(item.Data).FirstOrDefault(f => f.Name == "Calendar:UID")?.Value
        : item.Uid;

    private void Delete(HttpContext http, FolderView folder, string name)
    {
        if (!folder.CanWrite) { http.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        var item = Items(folder).FirstOrDefault(i => i.Name == name);
        if (item is null) { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        if (!Allowed(http.Request, item)) { http.Response.StatusCode = StatusCodes.Status412PreconditionFailed; return; }
        store.DeleteItem(folder.OwnerId, item.Id);
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }
}
