using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>Saving drafts, the log files and the connection test.</summary>
public sealed class DraftsAndDiagnosticsTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync(o => o.Outbound.DnsServer = "127.0.0.1");
        var address = new Uri(_server.App.Urls.Last(u => u.StartsWith("https", StringComparison.Ordinal)));
        _admin = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = address };
        _admin.DefaultRequestHeaders.Add("X-Admin-Request", "1");
        var token = File.ReadAllText(Path.Combine(_server.Options.DataDirectory, "admin-setup-token.txt"));
        (await _admin.PostAsJsonAsync("/api/setup", new { name = "admin", password = "administrator pass", token })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        var response = await _admin.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private MimeMessage Raw(string user, long id) => MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(_server.User(user).Id, id)!));

    [Fact]
    public async Task KeepsOneDraftWithItsFilesAndRemovesItWhenSent()
    {
        var alice = _server.User("alice").Id;
        var drafts = _server.Folder("alice", FolderType.Drafts);
        var draft = $"/api/users/{alice}/mail/draft";
        var file = new { name = "notes.txt", data = Convert.ToBase64String("kept"u8.ToArray()) };
        var picture = "<img src=\"data:image/png;base64,iVBORw0KGgo=\">";

        var first = await PostAsync(draft, new { to = "bo", bcc = "\"unfinished", subject = "Half", html = picture, attachments = new[] { file } });
        var firstId = first.GetProperty("id").GetInt64();
        var shown = await _admin.GetFromJsonAsync<JsonElement>($"/api/users/{alice}/mail/messages/{firstId}");
        Assert.True(shown.GetProperty("draft").GetBoolean());
        // Unfinished addresses come back as they were typed.
        Assert.Equal("\"unfinished", shown.GetProperty("bcc").GetString());

        // Saving again, with the picture still in the text, keeps one copy of each.
        var second = await PostAsync(draft, new { to = "bob@example.test", subject = "Whole", html = picture, draft = firstId });
        var secondId = second.GetProperty("id").GetInt64();
        Assert.Equal(secondId, Assert.Single(_server.Store.Messages(alice, drafts)).Id);
        using (var saved = Raw("alice", secondId))
            Assert.Equal(2, saved.BodyParts.OfType<MimePart>().Count(p => p is not TextPart || p.IsAttachment));

        await PostAsync($"/api/users/{alice}/mail/send", new { to = "bob@example.test", subject = "Whole", text = "Done", draft = secondId });
        Assert.Empty(_server.Store.Messages(alice, drafts));
        var received = Assert.Single(_server.Store.Messages(_server.User("bob").Id, _server.Folder("bob", FolderType.Inbox)));
        using var mime = Raw("bob", received.Id);
        Assert.Equal("notes.txt", Assert.Single(mime.Attachments.OfType<MimePart>()).FileName);
    }

    [Fact]
    public async Task NeverReplacesAMessageThatIsNotADraft()
    {
        var alice = _server.User("alice").Id;
        _server.Deliver("alice", TestServer.Message("Keep me"));
        var kept = _server.Store.Messages(alice, _server.Folder("alice", FolderType.Inbox)).Single().Id;
        await PostAsync($"/api/users/{alice}/mail/draft", new { subject = "Other", draft = kept });
        Assert.NotNull(_server.Store.GetMessage(alice, kept));
    }

    [Fact]
    public async Task WritesDailyLogFilesAndKeepsOnlyTheDaysAskedFor()
    {
        var folder = Path.Combine(_server.Options.DataDirectory, "logs");
        var old = Path.Combine(folder, "server-2001-01-01.log");
        var log = _server.App.Services.GetRequiredService<LogBuffer>();
        var today = Assert.Single(log.Files());

        File.WriteAllText(old, "old");
        File.WriteAllText(Path.Combine(folder, "unrelated.txt"), "not ours");
        // Old files go when a new one is started, as happens after midnight or a restart.
        var next = new LogBuffer { Folder = folder, KeepDays = 7 };
        ((Microsoft.Extensions.Logging.ILoggerProvider)next).CreateLogger("Test").Log(Microsoft.Extensions.Logging.LogLevel.Warning,
            0, "for the file", null, (s, _) => s);
        next.CloseFile();
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(folder, "unrelated.txt")));

        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
            _server.App.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Test"), "written by the server");
        var text = await _admin.GetStringAsync($"/api/logs/files/{today.Name}");
        Assert.Contains("written by the server", text);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/api/logs/files/unrelated.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/api/logs/files/..%5Cactivesync.json")).StatusCode);

        await PostAsync("/api/logs/level", new { level = "Information", keepDays = 3 });
        Assert.Equal(3, log.KeepDays);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/logs/level", new { level = "Information", keepDays = 999 })).StatusCode);
    }

    [Fact]
    public async Task TestsNamesCertificateAndPorts()
    {
        var checks = (await _admin.GetFromJsonAsync<JsonElement>("/api/connection-test")).EnumerateArray()
            .Select(c => (Area: c.GetProperty("area").GetString()!, Name: c.GetProperty("name").GetString()!,
                Status: c.GetProperty("status").GetString()!, Detail: c.GetProperty("detail").GetString()!)).ToList();
        // The test server has a self-signed certificate and a name that is not public.
        Assert.Contains(checks, c => c is { Area: "Certificate", Name: "Trust", Status: "fail" });
        Assert.Contains(checks, c => c is { Area: "DNS", Name: "localhost", Status: "fail" });
        foreach (var service in new[] { "HTTPS", "SMTP submission", "IMAP over TLS" })
        {
            var check = checks.Single(c => c.Area == "Ports" && c.Name.StartsWith(service, StringComparison.Ordinal));
            Assert.True(check.Status == "ok", $"{check.Name}: {check.Detail}");
        }
    }
}
