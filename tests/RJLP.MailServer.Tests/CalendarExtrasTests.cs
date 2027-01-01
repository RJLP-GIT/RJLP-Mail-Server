using System.Net;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

public sealed class CalendarExtrasTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private static string Ics(params string[] titles) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Concat(titles.Select((t, i) =>
        $"BEGIN:VEVENT\r\nUID:{t}\r\nDTSTAMP:20260101T000000Z\r\nDTSTART:2027030{i + 1}T100000Z\r\nDTEND:2027030{i + 1}T110000Z\r\nSUMMARY:{t}\r\n" +
        "END:VEVENT\r\n")) + "END:VCALENDAR\r\n";

    private HttpClient Client() => new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { BaseAddress = _server.Https };

    private T Service<T>() where T : notnull => _server.App.Services.GetRequiredService<T>();

    [Fact]
    public async Task AFollowedCalendarKeepsUpWithItsSource()
    {
        var feeds = Service<CalendarFeeds>();
        var store = Service<MailStore>();
        var alice = _server.User("alice");
        var text = Ics("Easter", "Harvest");
        feeds.Fetch = (_, _) => Task.FromResult(text);

        var made = await feeds.SubscribeAsync(alice, "Holidays", "webcal://calendar.example.net/a.ics", default);
        Assert.Equal("", made.Error);
        Assert.StartsWith("https://", made.Url);
        var first = store.Items(alice.Id, made.FolderId);
        Assert.Equal(2, first.Count);

        // Nothing changed, so nothing is rewritten; then one goes away.
        await feeds.RefreshAsync(made, default);
        Assert.Equal(first.Select(i => (i.Id, i.Version)), store.Items(alice.Id, made.FolderId).Select(i => (i.Id, i.Version)));
        text = Ics("Easter");
        await feeds.RefreshAsync(made, default);
        Assert.Single(store.Items(alice.Id, made.FolderId));

        // A failure leaves what is there.
        text = "not a calendar";
        await feeds.RefreshAsync(made, default);
        Assert.NotEqual("", store.Subscriptions(alice.Id).Single().Error);
        Assert.Single(store.Items(alice.Id, made.FolderId));
    }

    [Theory]
    [InlineData("127.0.0.1", false), InlineData("10.1.2.3", false), InlineData("192.168.0.5", false), InlineData("169.254.169.254", false)]
    [InlineData("::1", false), InlineData("fd00::1", false), InlineData("93.184.216.34", true)]
    public void OnlyPublicAddressesAreRead(string address, bool allowed) => Assert.Equal(allowed, CalendarFeeds.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task ASharedLinkCanHideWhatTheTimeIsFor()
    {
        var store = Service<MailStore>();
        var alice = _server.User("alice");
        var calendar = _server.Folder("alice", FolderType.Calendar);
        var start = DateTime.UtcNow.AddDays(3);
        store.AddItem(alice.Id, calendar, PimData.Serialize(PimForms.WriteEvent(
            new EventForm("Dentist", "High Street", start, start.AddHours(1), false, "UTC", 15, "none", "secret"), [])));
        store.Publish(alice.Id, calendar, "abc123", busyOnly: false);
        using var client = Client();
        Assert.Contains("Dentist", await client.GetStringAsync("/calendars/abc123.ics"));

        store.Publish(alice.Id, calendar, "def456", busyOnly: true);
        var hidden = await client.GetStringAsync("/calendars/def456.ics");
        Assert.Contains("SUMMARY:Busy", hidden);
        Assert.DoesNotContain("Dentist", hidden);
        Assert.DoesNotContain("High Street", hidden);
        // The old link stopped working when the new one was made.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/calendars/abc123.ics")).StatusCode);
    }

    [Fact]
    public async Task AVisitorBooksAFreeTimeOnce()
    {
        var store = Service<MailStore>();
        var alice = _server.User("alice");
        store.SaveBooking(alice.Id, new BookingPage(true, "alice", "Chat", 127, 0, 1440, 60, 3, "UTC"));
        var bookings = Service<Bookings>();
        var page = bookings.Find("alice")!.Value.Page;
        var free = bookings.Free(alice, page)[0].Utc;

        using var client = Client();
        Assert.Contains("Chat with", await client.GetStringAsync("/book/alice"));
        var reply = await client.PostAsync("/book/alice", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["start"] = free.Ticks.ToString(), ["name"] = "Pat", ["email"] = "pat@outside.example", ["note"] = "about the roof"
        }));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Contains("An invitation is on its way", await reply.Content.ReadAsStringAsync());

        Assert.DoesNotContain(bookings.Free(alice, page), f => f.Utc == free);
        Assert.Contains("taken", bookings.Book(alice, page, free, "Sam", "sam@outside.example", null, "x"));
        var item = Assert.Single(store.Items(alice.Id, _server.Folder("alice", FolderType.Calendar)));
        Assert.Contains(PimData.Parse(item.Data), f => f.Value == "Chat: Pat");
        Assert.Single(store.Messages(alice.Id, _server.Folder("alice", FolderType.Inbox)));
        // What the visitor typed is not in the mail sent to the address they gave.
        var sent = Assert.Single(store.DueQueue(50), q => q.Recipient == "pat@outside.example");
        var mail = System.Text.Encoding.UTF8.GetString(sent.Raw);
        Assert.DoesNotContain("roof", mail);
        Assert.DoesNotContain("Pat\r\n", mail);
    }
}
