using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RJLP.MailServer;
using RJLP.MailServer.Smtp;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace MailServerTests;

/// <summary>A complete server on free loopback ports with its own data directory.</summary>
public sealed class TestServer : IAsyncDisposable
{
    public const string Password = "correct horse battery";
    public ServerOptions Options { get; }
    public WebApplication App { get; }
    public MailStore Store => App.Services.GetRequiredService<MailStore>();
    public SmtpServer Smtp => App.Services.GetRequiredService<SmtpServer>();
    public Uri Https => new(App.Urls.First(u => u.StartsWith("https", StringComparison.Ordinal)));

    private TestServer(ServerOptions options, WebApplication app) => (Options, App) = (options, app);

    public static async Task<TestServer> StartAsync(Action<ServerOptions>? configure = null)
    {
        var options = new ServerOptions
        {
            Hostname = "localhost",
            Domains = ["example.test"],
            DataDirectory = Directory.CreateTempSubdirectory("eas-test-").FullName,
            Http = new() { Address = "127.0.0.1", HttpsPort = -1 },
            Smtp = new() { Address = "127.0.0.1", Port = -1, SubmissionPort = -1 },
            Admin = new() { Port = -1 },
            Imap = new() { Address = "127.0.0.1", Port = -1, TlsPort = -1 }
        };
        options.ConfigFile = Path.Combine(options.DataDirectory, "activesync.json");
        configure?.Invoke(options);
        var app = ServerHost.Build(options);
        await app.StartAsync();
        var server = new TestServer(options, app);
        foreach (var name in new[] { "alice", "bob" })
            server.Store.CreateUser($"{name}@example.test", name, Passwords.Hash(Password));
        return server;
    }

    public User User(string name) => Store.FindUser($"{name}@example.test")!;
    public long Folder(string user, int type) => Store.FolderOfType(User(user).Id, type).Id;

    public static byte[] Message(string subject, string body = "Hello", string from = "carol@remote.test",
        string to = "alice@example.test", byte[]? attachment = null)
    {
        using var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        var builder = new BodyBuilder { TextBody = body };
        if (attachment is not null) builder.Attachments.Add("data.bin", attachment, new ContentType("application", "octet-stream"));
        message.Body = builder.ToMessageBody();
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        return ms.ToArray();
    }

    public void Deliver(string user, byte[] raw) => Store.AddMessage(User(user).Id, Folder(user, FolderType.Inbox), raw);

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Directory.Delete(Options.DataDirectory, recursive: true);
    }
}

/// <summary>Cleans up after tests that serve a certificate chain.</summary>
public static class TestCertificates
{
    /// <summary>
    /// Windows keeps intermediates it has served: in the computer's store when the process is elevated (as on
    /// CI runners), otherwise in the user's. The user's view also lists the computer's certificates but
    /// cannot remove them, so both are tried and a refusal is not an error.
    /// </summary>
    public static void RemoveStored(Func<X509Certificate2, bool> match)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
            try
            {
                using var store = new X509Store(StoreName.CertificateAuthority, location);
                store.Open(OpenFlags.ReadWrite);
                foreach (var found in store.Certificates.Where(match)) store.Remove(found);
            }
            catch (CryptographicException) { }
    }
}

/// <summary>Behaves like a phone.</summary>
public sealed class Phone : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _user;
    public string Version { get; set; } = "14.1";
    public string DeviceId { get; }
    public string PolicyKey { get; set; } = "0";

    public Phone(TestServer server, string user = "alice", string password = TestServer.Password, string deviceId = "PHONE1")
    {
        _user = $"{user}@example.test";
        DeviceId = deviceId;
        _http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        {
            BaseAddress = server.Https,
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_user}:{password}")));
    }

    public static WbxmlNode N(string name, params object?[] content) => new(name, content);

    public Task<HttpResponseMessage> RawAsync(string command, HttpContent? content, string extra = "")
    {
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"/Microsoft-Server-ActiveSync?Cmd={command}&User={_user}&DeviceId={DeviceId}&DeviceType=Test{extra}") { Content = content };
        request.Headers.Add("MS-ASProtocolVersion", Version);
        request.Headers.Add("X-MS-PolicyKey", PolicyKey);
        return _http.SendAsync(request);
    }

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _http.SendAsync(request);

    public static HttpContent Wbxml(WbxmlNode node)
    {
        var content = new ByteArrayContent(WbxmlCodec.Encode(node));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.ms-sync.wbxml");
        return content;
    }

    /// <summary>Sends a command and returns the decoded response, or null for an empty one.</summary>
    public async Task<WbxmlNode?> CallAsync(WbxmlNode node, string? command = null)
    {
        var response = await RawAsync(command ?? node.Name.Split(':')[1], Wbxml(node));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return bytes.Length == 0 ? null : WbxmlCodec.Decode(bytes);
    }

    public async Task ProvisionAsync()
    {
        WbxmlNode Policy(params object?[] content) => N("Provision:Provision", N("Provision:Policies", N("Provision:Policy",
            N("Provision:PolicyType", "MS-EAS-Provisioning-WBXML"), content)));
        string Key(WbxmlNode r) => r.Child("Provision:Policies")!.Child("Provision:Policy")!.Str("Provision:PolicyKey")!;

        var temporary = Key((await CallAsync(Policy()))!);
        PolicyKey = temporary;
        var final = (await CallAsync(Policy(N("Provision:PolicyKey", temporary), N("Provision:Status", "1"))))!;
        PolicyKey = Key(final);
    }

    public async Task<WbxmlNode> FolderSyncAsync(string key) => (await CallAsync(
        N("FolderHierarchy:FolderSync", N("FolderHierarchy:SyncKey", key))))!;

    public static WbxmlNode SyncRequest(string key, long folder, WbxmlNode? commands = null, int filter = 0,
        int window = 50, int bodyType = 1, int? truncate = null)
    {
        var collection = N("AirSync:Collection", N("AirSync:SyncKey", key), N("AirSync:CollectionId", folder));
        if (key != "0")
        {
            var preference = N("AirSyncBase:BodyPreference", N("AirSyncBase:Type", bodyType));
            if (truncate is not null) preference.Add(N("AirSyncBase:TruncationSize", truncate));
            collection.Add(N("AirSync:WindowSize", window), N("AirSync:Options", N("AirSync:FilterType", filter), preference), commands);
        }
        return N("AirSync:Sync", N("AirSync:Collections", collection));
    }

    /// <summary>Syncs one folder and returns its Collection element (null if the server had nothing to say).</summary>
    public async Task<WbxmlNode?> SyncAsync(string key, long folder, WbxmlNode? commands = null, int filter = 0,
        int window = 50, int bodyType = 1, int? truncate = null) =>
        (await CallAsync(SyncRequest(key, folder, commands, filter, window, bodyType, truncate)))
        ?.Child("AirSync:Collections")!.Child("AirSync:Collection");

    public static List<WbxmlNode> Commands(WbxmlNode collection, string name) =>
        collection.Child("AirSync:Commands")?.All(name).ToList() ?? [];

    public void Dispose() => _http.Dispose();
}
