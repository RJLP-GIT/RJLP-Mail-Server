using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed class DavTests : IAsyncLifetime
{
    private static readonly XNamespace D = "DAV:", C = "urn:ietf:params:xml:ns:caldav";
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private HttpClient Client(string user = "alice", string password = TestServer.Password) =>
        new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, AllowAutoRedirect = false })
        {
            BaseAddress = _server.Https,
            DefaultRequestHeaders =
            {
                Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}@example.test:{password}")))
            }
        };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? body = null,
        params (string, string)[] headers)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null) request.Content = new StringContent(body);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await client.SendAsync(request);
    }

    private static async Task<XElement> XmlAsync(HttpClient client, string method, string path, string body, string depth = "1")
    {
        var response = await SendAsync(client, method, path, body, ("Depth", depth));
        Assert.Equal((HttpStatusCode)207, response.StatusCode);
        return XElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string Sync(string token) =>
        $"<d:sync-collection xmlns:d=\"DAV:\"><d:sync-token>{token}</d:sync-token><d:prop><d:getetag/></d:prop></d:sync-collection>";

    private string Calendar(string user = "alice") => $"/dav/calendars/{user}@example.test/{_server.Folder(user, FolderType.Calendar)}/";

    private static string Event(string uid, string summary) => string.Join("\r\n", "BEGIN:VCALENDAR", "VERSION:2.0", "BEGIN:VEVENT",
        "UID:" + uid, "DTSTART:20270301T090000Z", "DTEND:20270301T100000Z", "SUMMARY:" + summary, "X-CUSTOM:kept",
        "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-PT30M", "END:VALARM", "END:VEVENT", "END:VCALENDAR", "");

    [Fact]
    public async Task ClientsFindTheirCollections()
    {
        using var client = Client();
        var redirect = await SendAsync(client, "PROPFIND", "/.well-known/caldav");
        Assert.Equal("/dav/", redirect.Headers.Location!.OriginalString);
        var root = await XmlAsync(client, "PROPFIND", "/dav/",
            "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:current-user-principal/></d:prop></d:propfind>", "0");
        Assert.Contains("/dav/principals/alice%40example.test/", root.Value);
        var home = await XmlAsync(client, "PROPFIND", "/dav/calendars/alice@example.test/",
            "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:displayname/><d:resourcetype/></d:prop></d:propfind>");
        var names = home.Descendants(D + "displayname").Select(e => e.Value).ToList();
        Assert.Contains("Calendar", names);
        Assert.Contains("Tasks", names);
        Assert.DoesNotContain("Contacts", names);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "PROPFIND", "/dav/calendars/bob@example.test/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Client(password: "wrong password"), "PROPFIND", "/dav/")).StatusCode);
    }

    [Fact]
    public async Task EventsTravelBothWaysAndSynchronise()
    {
        using var client = Client();
        var folder = _server.Folder("alice", FolderType.Calendar);
        var alice = _server.User("alice").Id;
        var first = (await XmlAsync(client, "REPORT", Calendar(), Sync(""))).Element(D + "sync-token")!.Value;

        var put = await SendAsync(client, "PUT", Calendar() + "one.ics", Event("uid-1", "Standup"), ("If-None-Match", "*"));
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        var stored = PimData.Parse(_server.Store.Items(alice, folder).Single().Data);
        Assert.Equal("Standup", stored.Single(f => f.Name == "Calendar:Subject").Value);
        Assert.Equal("30", stored.Single(f => f.Name == "Calendar:Reminder").Value);
        Assert.Contains("X-CUSTOM:kept", await client.GetStringAsync(Calendar() + "one.ics"));
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, "PUT", Calendar() + "two.ics", Event("uid-1", "Copy"))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed,
            (await SendAsync(client, "PUT", Calendar() + "one.ics", Event("uid-1", "Late"), ("If-Match", "\"0-0\""))).StatusCode);

        var second = await XmlAsync(client, "REPORT", Calendar(), Sync(first));
        Assert.EndsWith("one.ics", second.Descendants(D + "href").Single().Value);

        // A change made elsewhere (a phone, say) replaces the stored text.
        var item = _server.Store.Items(alice, folder).Single();
        var changed = PimForms.WriteEvent(new EventForm("Moved", "Room 2", new DateTime(2027, 3, 2, 9, 0, 0, DateTimeKind.Utc),
            new DateTime(2027, 3, 2, 10, 0, 0, DateTimeKind.Utc), false, "UTC", null, "none", null), PimData.Parse(item.Data));
        _server.Store.UpdateItem(alice, item.Id, PimData.Serialize(changed));
        var text = await client.GetStringAsync(Calendar() + "one.ics");
        Assert.Contains("SUMMARY:Moved", text);
        Assert.Contains("UID:uid-1", text);

        var query = "<c:calendar-query xmlns:c=\"urn:ietf:params:xml:ns:caldav\" xmlns:d=\"DAV:\"><d:prop><c:calendar-data/></d:prop>" +
                    "<c:filter><c:comp-filter name=\"VCALENDAR\"><c:comp-filter name=\"VEVENT\">" +
                    "<c:time-range start=\"20270401T000000Z\" end=\"20270501T000000Z\"/></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>";
        Assert.Empty((await XmlAsync(client, "REPORT", Calendar(), query)).Elements(D + "response"));

        var third = (await XmlAsync(client, "REPORT", Calendar(), Sync(first))).Element(D + "sync-token")!.Value;
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, "DELETE", Calendar() + "one.ics")).StatusCode);
        var gone = await XmlAsync(client, "REPORT", Calendar(), Sync(third));
        Assert.Contains("404", gone.Descendants(D + "status").Single().Value);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "REPORT", Calendar(), Sync("urn:activesync:sync:999999"))).StatusCode);
    }

    [Fact]
    public async Task ContactsAndTasksAreConverted()
    {
        using var client = Client();
        var alice = _server.User("alice").Id;
        var contacts = _server.Folder("alice", FolderType.Contacts);
        var path = $"/dav/addressbooks/alice@example.test/{contacts}/";
        var card = string.Join("\r\n", "BEGIN:VCARD", "VERSION:3.0", "UID:c1", "N:Lovelace;Ada;;;", "FN:Ada Lovelace",
            "ORG:Engines;Maths", "item1.EMAIL;TYPE=INTERNET:ada@remote.test", "TEL;TYPE=CELL:+1 555 0100",
            "ADR;TYPE=HOME:;;1 Long Street;Town;;AB1;UK", "BDAY:1815-12-10", "NICKNAME:Countess", "NOTE:First\\, last", "END:VCARD", "");
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, "PUT", path + "ada.vcf", card)).StatusCode);
        var item = _server.Store.Items(alice, contacts).Single();
        var form = PimForms.ReadContact(PimData.Parse(item.Data));
        Assert.Equal(("Ada", "Lovelace", "ada@remote.test", "+1 555 0100"), (form.FirstName, form.LastName, form.Email, form.Mobile));
        Assert.Equal(("Town", "1815-12-10", "First, last"), (form.City, form.Birthday, form.Notes));
        var written = DavConvert.WriteContact(PimData.Parse(item.Data), "c1");
        var again = DavConvert.ReadContact(VObject.Parse(written)!, []);
        Assert.Equal(PimData.Parse(item.Data).Select(f => f.Name).Order(), again.Select(f => f.Name).Order());

        var tasks = _server.Folder("alice", FolderType.Tasks);
        var todo = "BEGIN:VCALENDAR\r\nBEGIN:VTODO\r\nUID:t1\r\nSUMMARY:File taxes\r\nDUE;VALUE=DATE:20270415\r\n" +
                   "PRIORITY:1\r\nSTATUS:COMPLETED\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        Assert.Equal(HttpStatusCode.Created,
            (await SendAsync(client, "PUT", $"/dav/calendars/alice@example.test/{tasks}/t1.ics", todo)).StatusCode);
        var task = PimForms.ReadTask(PimData.Parse(_server.Store.Items(alice, tasks).Single().Data));
        Assert.Equal(("File taxes", "2027-04-15", 2, true), (task.Subject, task.DueDate, task.Importance, task.Complete));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "PUT", path + "bad.vcf", "nonsense")).StatusCode);
    }

    [Fact]
    public async Task RepeatingEventsKeepTheirZoneAndExceptions()
    {
        var text = string.Join("\r\n", "BEGIN:VCALENDAR", "BEGIN:VEVENT", "UID:r1", "DTSTART;TZID=Europe/Berlin:20270104T090000",
            "DTEND;TZID=Europe/Berlin:20270104T100000", "SUMMARY:Weekly", "RRULE:FREQ=WEEKLY;BYDAY=MO;COUNT=8",
            "EXDATE;TZID=Europe/Berlin:20270111T090000", "END:VEVENT", "BEGIN:VEVENT", "UID:r1",
            "RECURRENCE-ID;TZID=Europe/Berlin:20270118T090000", "DTSTART;TZID=Europe/Berlin:20270118T140000",
            "DTEND;TZID=Europe/Berlin:20270118T150000", "SUMMARY:Later", "END:VEVENT", "END:VCALENDAR", "");
        var owner = _server.User("alice");
        var fields = DavConvert.ReadEvent(VObject.Parse(text)!, owner, []);
        var written = DavConvert.WriteEvent(fields, "r1");
        Assert.Contains("BEGIN:VTIMEZONE", written);
        Assert.Contains("T090000", written);
        var again = DavConvert.ReadEvent(VObject.Parse(written)!, owner, []);
        string Comparable(IEnumerable<RJLP.MailServer.Wbxml.WbxmlNode> nodes) => string.Join('|', nodes
            .Where(n => n.Name is "Calendar:StartTime" or "Calendar:EndTime" or "Calendar:Recurrence" or "Calendar:Exceptions")
            .SelectMany(Flatten));
        Assert.Equal(Comparable(fields), Comparable(again));
        await Task.CompletedTask;
    }

    private static IEnumerable<string> Flatten(RJLP.MailServer.Wbxml.WbxmlNode node) =>
        node.Children.Count == 0 ? [node.Name + "=" + node.Value] : node.Children.SelectMany(Flatten);

    [Fact]
    public async Task SharingAndAccessSwitchesApply()
    {
        var (alice, bob) = (_server.User("alice").Id, _server.User("bob").Id);
        _server.Store.SaveShare(bob, alice, null, Access.None, Access.Read, Access.None, false);
        using var client = Client();
        var shared = $"/dav/calendars/alice@example.test/{_server.Folder("bob", FolderType.Calendar)}/";
        await XmlAsync(client, "PROPFIND", shared, "<d:propfind xmlns:d=\"DAV:\"><d:allprop/></d:propfind>");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, "PUT", shared + "x.ics", Event("x", "No"))).StatusCode);
        var tasks = $"/dav/calendars/alice@example.test/{_server.Folder("bob", FolderType.Tasks)}/";
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, "PROPFIND", tasks)).StatusCode);

        var appPassword = _server.Store.CreateAppPassword(alice, "calendar app");
        using var app = Client(password: appPassword);
        Assert.Equal((HttpStatusCode)207, (await SendAsync(app, "PROPFIND", "/dav/")).StatusCode);
        _server.Store.SetAccess(alice, Protocol.Dav, false);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(app, "PROPFIND", "/dav/")).StatusCode);
    }
}
