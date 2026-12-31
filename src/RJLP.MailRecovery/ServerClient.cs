using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace RJLP.MailRecovery;

/// <summary>A refusal from the server, worded for the user.</summary>
public sealed class ServerRefused(string message) : Exception(message);

/// <summary>Signs in to the administration interface of an RJLP-Mail Server, as its pages do.</summary>
internal sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;

    /// <summary>The fingerprint of a certificate that was not trusted, so that the user can decide about it.</summary>
    public string? Fingerprint { get; private set; }

    /// <param name="server">The address of the administration page.</param>
    /// <param name="trust">The fingerprint of a certificate to accept although this computer does not trust it.</param>
    public ServerClient(string server, string? trust)
    {
        var text = server.Trim();
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Enter the address of the administration page, such as https://mail.example.com:8443.");
        _http = new HttpClient(new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;
                    var print = certificate is null ? "" : Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
                    if (print.Length > 0 && print.Equals(trust, StringComparison.OrdinalIgnoreCase)) return true;
                    Fingerprint = print;
                    return false;
                }
            }
        })
        { BaseAddress = new Uri(address.GetLeftPart(UriPartial.Authority)), Timeout = TimeSpan.FromMinutes(30) };
        _http.DefaultRequestHeaders.Add("X-Admin-Request", "1");
    }

    public Task<JsonElement> Get(string path, CancellationToken cancel) => Send(new HttpRequestMessage(HttpMethod.Get, path), cancel);

    public Task<JsonElement> Post(string path, object body, CancellationToken cancel) =>
        Send(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) }, cancel);

    public Task<JsonElement> Upload(string path, Stream body, CancellationToken cancel) =>
        Send(new HttpRequestMessage(HttpMethod.Post, path) { Content = new StreamContent(body) }, cancel);

    private async Task<JsonElement> Send(HttpRequestMessage request, CancellationToken cancel)
    {
        using var _ = request;
        using var response = await _http.SendAsync(request, cancel);
        var text = await response.Content.ReadAsStringAsync(cancel);
        JsonElement body = default;
        try
        {
            if (text.Length > 0) body = JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException) { }
        if (response.IsSuccessStatusCode) return body;
        var said = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) ? error.GetString() : null;
        throw new ServerRefused(said ?? $"The server answered {(int)response.StatusCode} ({response.ReasonPhrase}).");
    }

    public void Dispose() => _http.Dispose();
}
