using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace RJLP.MailServer.Acme;

/// <summary>The certificate authority refused a request or a validation failed.</summary>
public sealed class AcmeException(string message) : Exception(message);

/// <summary>
/// The parts of ACME (RFC 8555) needed to obtain a certificate with the HTTP-01 challenge. Every request
/// after the directory is a JSON Web Signature made with the account key (ECDSA P-256, "ES256").
/// </summary>
public sealed class AcmeClient(HttpClient http, ECDsa accountKey)
{
    private JsonElement _directory;
    private string? _nonce, _account;

    /// <summary>Base64 without padding, with the URL-safe alphabet, as JOSE requires.</summary>
    public static string Base64Url(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private (string X, string Y) PublicKey()
    {
        var p = accountKey.ExportParameters(false);
        return (Base64Url(p.Q.X), Base64Url(p.Q.Y));
    }

    /// <summary>SHA-256 thumbprint of the account key (RFC 7638): member order and spacing are significant.</summary>
    public string Thumbprint()
    {
        var (x, y) = PublicKey();
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes($"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}")));
    }

    /// <summary>
    /// Obtains a certificate for <paramref name="names"/>. <paramref name="publish"/> is given each challenge
    /// token and the response the authority expects at /.well-known/acme-challenge/{token}.
    /// Returns the certificate chain as PEM, server certificate first.
    /// </summary>
    public async Task<string> OrderAsync(string directoryUrl, string email, IReadOnlyList<string> names, RSA certificateKey,
        Action<string, string> publish, CancellationToken ct)
    {
        _directory = await GetJsonAsync(directoryUrl, ct);

        // Creating an account that already exists simply returns it.
        var contact = email.Length > 0 ? new[] { "mailto:" + email } : [];
        var (created, _) = await PostAsync(Endpoint("newAccount"), new { termsOfServiceAgreed = true, contact }, ct);
        _account = created.Headers.Location?.ToString() ?? throw new AcmeException("The authority returned no account address.");

        var (orderResponse, order) = await PostAsync(Endpoint("newOrder"),
            new { identifiers = names.Select(n => new { type = "dns", value = n }) }, ct);
        var orderUrl = orderResponse.Headers.Location!.ToString();

        foreach (var url in order.GetProperty("authorizations").EnumerateArray().Select(a => a.GetString()!))
        {
            var (_, authorization) = await PostAsync(url, null, ct);
            if (authorization.GetProperty("status").GetString() == "valid") continue;
            var name = authorization.GetProperty("identifier").GetProperty("value").GetString();
            var challenge = authorization.GetProperty("challenges").EnumerateArray()
                .FirstOrDefault(c => c.GetProperty("type").GetString() == "http-01");
            if (challenge.ValueKind == JsonValueKind.Undefined) throw new AcmeException($"No HTTP challenge offered for {name}.");
            var token = challenge.GetProperty("token").GetString()!;
            publish(token, $"{token}.{Thumbprint()}");
            await PostAsync(challenge.GetProperty("url").GetString()!, new { }, ct); // "ready, come and check"
            await WaitAsync(url, "valid", $"Validation of {name} failed", ct);
        }

        var request = CertificateProvider.Request(certificateKey, names).CreateSigningRequest();
        await PostAsync(order.GetProperty("finalize").GetString()!, new { csr = Base64Url(request) }, ct);
        var finished = await WaitAsync(orderUrl, "valid", "The certificate was not issued", ct);
        var (download, _) = await PostAsync(finished.GetProperty("certificate").GetString()!, null, ct);
        return await download.Content.ReadAsStringAsync(ct);
    }

    private string Endpoint(string name) => _directory.GetProperty(name).GetString()!;

    private async Task<JsonElement> WaitAsync(string url, string wanted, string failure, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var (_, body) = await PostAsync(url, null, ct);
            var status = body.GetProperty("status").GetString();
            if (status == wanted) return body;
            if (status == "invalid") throw new AcmeException($"{failure}: {Problem(body)}");
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(1 + attempt / 5, 5)), ct);
        }
        throw new AcmeException($"{failure}: timed out.");
    }

    /// <summary>Finds the human-readable reason inside an error, order or authorization object.</summary>
    private static string Problem(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return "no reason given";
        if (body.TryGetProperty("detail", out var detail)) return detail.GetString()!;
        if (body.TryGetProperty("error", out var error)) return Problem(error);
        if (body.TryGetProperty("challenges", out var challenges))
            foreach (var c in challenges.EnumerateArray())
                if (c.TryGetProperty("error", out var e)) return Problem(e);
        return "no reason given";
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement.Clone();
    }

    /// <summary>Signs and sends a request. A null payload is a "POST-as-GET" read.</summary>
    private async Task<(HttpResponseMessage, JsonElement)> PostAsync(string url, object? payload, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (_nonce is null)
            {
                using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, Endpoint("newNonce")), ct);
                _nonce = head.Headers.GetValues("Replay-Nonce").First();
            }

            // Requests are identified by the account address once it exists, and by the bare key before that.
            var header = new Dictionary<string, object> { ["alg"] = "ES256", ["nonce"] = _nonce, ["url"] = url };
            if (_account is null)
            {
                var (x, y) = PublicKey();
                header["jwk"] = new { crv = "P-256", kty = "EC", x, y };
            }
            else header["kid"] = _account;
            _nonce = null; // a nonce is good for one request

            var head64 = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header));
            var body64 = payload is null ? "" : Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
            var signature = accountKey.SignData(Encoding.ASCII.GetBytes($"{head64}.{body64}"), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string>
                { ["protected"] = head64, ["payload"] = body64, ["signature"] = Base64Url(signature) }));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/jose+json");

            var response = await http.PostAsync(url, content, ct);
            if (response.Headers.TryGetValues("Replay-Nonce", out var next)) _nonce = next.First();

            var text = await response.Content.ReadAsStringAsync(ct);
            var json = response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.Ordinal) == true
                ? JsonDocument.Parse(text).RootElement.Clone() : default;
            if (response.IsSuccessStatusCode) return (response, json);
            // The authority may reject a nonce at any time; it supplies a fresh one to retry with.
            if (attempt < 20 && text.Contains("badNonce", StringComparison.Ordinal)) continue;
            throw new AcmeException($"The certificate authority answered {(int)response.StatusCode}: {Problem(json)}");
        }
    }
}
