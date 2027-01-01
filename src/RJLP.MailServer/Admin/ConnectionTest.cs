using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RJLP.MailServer.Imap;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Smtp;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace RJLP.MailServer.Admin;

/// <summary>One thing checked. Status is "ok", "warn", "fail", or "off" for something not in use.</summary>
public sealed record Check(string Area, string Name, string Status, string Detail);

/// <summary>
/// The health page: what a phone or mail program depends on to reach this server (DNS records, the certificate and
/// the listening ports), whether other mail servers will trust its mail, and disk space, backups and scanners. It runs on the server itself, so it cannot tell whether a firewall or router in front lets
/// connections in.
/// </summary>
public sealed class ConnectionTest(ServerOptions options, CertificateProvider certificates, DnsLookup dns, ImapServer imap,
    SmtpServer smtp, IServer web, Backup.BackupService backups, Antivirus antivirus, ClockCheck clock,
    Storage.MailStore store)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    // Who can reach the administration pages, and whether someone has said they know it is more than this computer.
    private void AdministrationPage(List<Check> checks)
    {
        if (options.IsSite) return;
        if (!FirewallRequest.Exposed(options))
        {
            checks.Add(new Check("Server", "Administration page", "ok", "Only this computer can reach it."));
            return;
        }
        var ack = AdminApi.ExposureAcknowledged(options, store);
        var detail = $"Reachable from outside, on {options.Admin.Address} port {options.Admin.Port}. " +
            (ack is null ? "Nobody has acknowledged this yet."
                : $"Acknowledged by {ack.By} on {store.LocalTime(0, ack.At):d MMMM yyyy, HH:mm}.") +
            (!OperatingSystem.IsWindows() ? " Open the port in this computer's firewall if others cannot connect."
                : FirewallRequest.Opened() == options.Admin.Port ? " The port is open in the Windows Firewall."
                : " The Windows Firewall has not been opened for it; that takes up to a minute, or run the install script again.") +
            (options.Security.AdminNetworks.Count + options.Security.AdminCountries.Count == 0
                ? " Any address may try to sign in: limit this under Settings, Security or Country filtering." : "") +
            (store.Admins().Any(a => store.Security(a).Secret.Length == 0) ? " Not every administrator has two-factor sign-in." : "");
        checks.Add(new Check("Server", "Administration page", ack is null ? "warn" : "ok", detail));
    }

    private async Task ClockAsync(List<Check> checks, CancellationToken ct)
    {
        var result = await clock.CheckAsync(ct);
        var (status, detail) = result switch
        {
            null => ("off", "The clock is not compared with a time server."),
            { OffsetSeconds: null } => ("warn", $"Could not ask {result.Server}: {result.Error}"),
            _ when clock.Problem is { } problem => ("fail", problem),
            _ => ("ok", $"Within {Math.Max(1, Math.Ceiling(Math.Abs(result.OffsetSeconds!.Value))):0} second(s) of {result.Server}.")
        };
        checks.Add(new Check("Server", "Clock", status, detail));
    }

    /// <summary>Runs every check.</summary>
    public async Task<List<Check>> RunAsync(CancellationToken ct)
    {
        var checks = new List<Check>();
        AdministrationPage(checks);
        await NamesAsync(checks, ct);
        await MailRecordsAsync(checks, ct);
        Certificate(checks);
        await ListenersAsync(checks, ct);
        Outlook(checks);
        Storage(checks);
        await ClockAsync(checks, ct);
        await ScannersAsync(checks, ct);
        return checks;
    }

    private List<string> AutodiscoverNames() => options.Domains.Select(d => "autodiscover." + d).ToList();

    private async Task<List<IPAddress>?> ResolveAsync(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            return [.. await dns.AddressesAsync(name, AddressFamily.InterNetwork, limit.Token),
                    .. await dns.AddressesAsync(name, AddressFamily.InterNetworkV6, limit.Token)];
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool Private(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
            b.Length == 4 && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 169 && b[1] == 254);
    }

    private async Task NamesAsync(List<Check> checks, CancellationToken ct)
    {
        void Add(string name, string status, string detail) => checks.Add(new Check("DNS", name, status, detail));
        var host = options.Hostname;
        if (!host.Contains('.'))
            Add(host, "fail", "The server name is not a public name. Set it under Settings to something like mail.example.com.");
        if (options.Domains.Count == 0) Add("Domains", "fail", "No mail domain is set under Settings.");

        List<IPAddress> mine = [];
        foreach (var name in new[] { host }.Concat(AutodiscoverNames()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var found = await ResolveAsync(name, ct);
            if (found is null) Add(name, "warn", "The DNS server did not answer.");
            else if (found.Count == 0)
                Add(name, "fail", name == host ? "No address record. Add an A record for this name." : $"No record. Add a CNAME to {host}.");
            else
            {
                if (name == host) mine = found;
                var addresses = string.Join(", ", found);
                if (name != host && mine.Count > 0 && !found.Intersect(mine).Any())
                    Add(name, "warn", $"Points to {addresses}, which is not where {host} points.");
                else if (found.All(Private))
                    Add(name, "warn", $"Points to {addresses}, an address that only works inside your own network.");
                else Add(name, "ok", $"Points to {addresses}.");
            }
        }

        foreach (var domain in options.Domains)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            try
            {
                var hosts = await dns.MxAsync(domain, limit.Token);
                if (hosts.Contains(host, StringComparer.OrdinalIgnoreCase)) Add($"MX for {domain}", "ok", $"Mail is delivered to {host}.");
                else Add($"MX for {domain}", "warn", hosts.Count == 0 ? $"No MX record. Add one pointing to {host}."
                    : $"Mail goes to {string.Join(", ", hosts)}, not {host}.");
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                Add($"MX for {domain}", "warn", "Could not be looked up.");
            }
        }
    }

    // SPF, DKIM and DMARC: without them other servers are likely to treat mail from here as junk.
    private async Task MailRecordsAsync(List<Check> checks, CancellationToken ct)
    {
        void Add(string name, string status, string detail) => checks.Add(new Check("Mail records", name, status, detail));
        var publicKey = DkimPublicKey();
        foreach (var domain in options.Domains)
        {
            async Task<List<string>?> TxtAsync(string name)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Patience);
                try { return await dns.TxtAsync(name, limit.Token); }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException or ArgumentException)
                {
                    ct.ThrowIfCancellationRequested();
                    return null;
                }
            }
            void Policy(string label, List<string>? records, string prefix, string advice)
            {
                if (records is null) Add(label, "warn", "The DNS server did not answer.");
                else if (records.Count(r => r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) is var count && count == 1)
                    Add(label, "ok", "Published.");
                else Add(label, count == 0 ? "warn" : "fail", count == 0 ? advice : "Published more than once, which counts as not at all.");
            }
            Policy($"SPF for {domain}", await TxtAsync(domain), "v=spf1", "No record. The DNS page shows what to add.");
            Policy($"DMARC for {domain}", await TxtAsync("_dmarc." + domain), "v=DMARC1", "No record. The DNS page shows what to add.");
            if (publicKey is null)
            {
                Add($"DKIM for {domain}", "warn", "Mail is not signed. Create a key on the DNS page.");
                continue;
            }
            var signing = await TxtAsync($"{options.Outbound.DkimSelector}._domainkey.{domain}");
            if (signing is null) Add($"DKIM for {domain}", "warn", "The DNS server did not answer.");
            else if (signing.Any(r => r.Replace(" ", "").Contains("p=" + publicKey, StringComparison.Ordinal)))
                Add($"DKIM for {domain}", "ok", "Published, and matches the key in use.");
            else Add($"DKIM for {domain}", "fail", signing.Count == 0 ? "The key is not published. The DNS page shows the record."
                : "The published key is not the one in use, so signatures will fail.");
        }
    }

    private string? DkimPublicKey()
    {
        if (options.Outbound.DkimKeyFile.Length == 0 || options.Outbound.DkimSelector.Length == 0) return null;
        try
        {
            using var key = System.Security.Cryptography.RSA.Create();
            key.ImportFromPem(File.ReadAllText(options.Outbound.DkimKeyFile));
            return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private void Storage(List<Check> checks)
    {
        void Add(string name, string status, string detail) => checks.Add(new Check("Storage and backups", name, status, detail));
        try
        {
            var free = new DriveInfo(Path.GetFullPath(options.DataDirectory)).AvailableFreeSpace / (1024.0 * 1024 * 1024);
            Add("Disk space", free < 1 ? "fail" : free < 5 ? "warn" : "ok", $"{free:0.0} GB free where mail is stored.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Add("Disk space", "warn", "Could not be read.");
        }

        try
        {
            var latest = backups.List().OrderByDescending(f => f.Created).FirstOrDefault();
            if (backups.LastResult is { Ok: false } failed) Add("Last backup", "fail", $"Failed: {failed.Message}");
            else if (latest is null) Add("Last backup", "warn", "There is none. Set a schedule under Backups.");
            else
            {
                var days = (DateTime.UtcNow - latest.Created.ToUniversalTime()).TotalDays;
                Add("Last backup", days > 8 ? "warn" : "ok", $"{latest.Created.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" +
                    (days > 8 ? $", {(int)days} days ago." : "."));
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Add("Last backup", "warn", $"The backup folder could not be read: {ex.Message}");
        }
    }

    private async Task ScannersAsync(List<Check> checks, CancellationToken ct)
    {
        void Add(string name, string status, string detail) => checks.Add(new Check("Scanners", name, status, detail));
        if (!options.Antivirus.Enabled) Add("ClamAV", "off", "Mail is not checked for viruses.");
        else if (await Task.Run(antivirus.Version, ct) is { } version) Add("ClamAV", "ok", version);
        else Add("ClamAV", "fail", $"No answer from {options.Antivirus.Host}:{options.Antivirus.Port}.");

        if (options.Filtering.RspamdUrl is { Length: > 0 })
            Add("rspamd", "warn", "rspamd is no longer used. Install the Spam Scanner module instead.");
        if (options.Filtering.SpamScannerUrl.Length == 0)
        {
            Add("Spam Scanner", "off", "Spam Scanner is not set up.");
            return;
        }
        try
        {
            using var client = new HttpClient { Timeout = Patience };
            using var answer = await client.GetAsync(options.Filtering.SpamScannerUrl.TrimEnd('/') + "/health", ct);
            Add("Spam Scanner", answer.IsSuccessStatusCode ? "ok" : "fail",
                answer.IsSuccessStatusCode ? "Answering." : $"Answered with {(int)answer.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            ct.ThrowIfCancellationRequested();
            Add("Spam Scanner", "fail", $"Not answering: {ex.Message}");
        }
    }

    private void Certificate(List<Check> checks)
    {
        void Add(string name, string status, string detail) => checks.Add(new Check("Certificate", name, status, detail));
        var leaf = certificates.Leaf;
        var policyNames = Mail.MtaSts.Policy(options) is null ? [] : options.Domains.Select(d => "mta-sts." + d);
        var missing = new[] { options.Hostname }.Concat(AutodiscoverNames()).Concat(policyNames)
            .Where(n => !leaf.MatchesHostname(n, allowWildcards: true, allowCommonName: false)).ToList();
        Add("Names", missing.Count == 0 ? "ok" : "fail", missing.Count == 0 ? "Covers the server and autodiscover names."
            : $"Does not cover {string.Join(", ", missing)}. Programs will refuse to connect to those names.");

        var days = (int)Math.Floor((leaf.NotAfter - DateTime.Now).TotalDays);
        Add("Expiry", days < 0 ? "fail" : days < 14 ? "warn" : "ok", days < 0 ? "Has expired." : $"Valid until {leaf.NotAfter:yyyy-MM-dd} ({days} days).");

        if (leaf.SubjectName.RawData.SequenceEqual(leaf.IssuerName.RawData))
            Add("Trust", "fail", "Self-signed. Outlook and most phones refuse it. Use Let's Encrypt or install a certificate from an authority.");
        else
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            Add("Trust", chain.Build(leaf) ? "ok" : "warn", chain.ChainStatus.Length == 0 ? "Issued by an authority this server trusts."
                : "This server cannot verify it: a private authority, or a missing intermediate certificate.");
        }
    }

    // Port numbers below zero mean "any free port", which only tests use; the server knows which it got.
    private int WebPort(string scheme)
    {
        var configured = scheme == "https" ? options.Http.HttpsPort : options.Http.HttpPort;
        if (configured >= 0) return configured;
        var urls = web.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        return urls.Where(u => u.StartsWith(scheme + ":", StringComparison.Ordinal)).Select(u => new Uri(u).Port).FirstOrDefault();
    }

    private static IPAddress Local(string listen) => IPAddress.TryParse(listen, out var address)
        ? address.Equals(IPAddress.Any) ? IPAddress.Loopback : address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : address
        : IPAddress.Loopback;

    private async Task ListenersAsync(List<Check> checks, CancellationToken ct)
    {
        var listeners = new (string Name, string Address, int Port, string Needed, Func<NetworkStream, CancellationToken, Task<string?>>? Speak)[]
        {
            ("HTTPS (phones and Autodiscover)", options.Http.Address, WebPort("https"), "fail", HttpsAsync),
            ("SMTP (mail from other servers)", options.Smtp.Address, smtp.Port, "warn", SmtpAsync),
            ("SMTP submission (sending)", options.Smtp.Address, smtp.SubmissionPort, "fail", SubmissionAsync),
            ("IMAP", options.Imap.Address, imap.Port, "warn", null),
            ("IMAP over TLS", options.Imap.Address, imap.TlsPort, "fail", ImapAsync)
        };
        foreach (var (name, address, port, needed, speak) in listeners)
        {
            if (port <= 0)
            {
                checks.Add(new Check("Ports", name, needed, "Switched off."));
                continue;
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            try
            {
                using var client = new TcpClient(Local(address).AddressFamily);
                await client.ConnectAsync(Local(address), port, limit.Token);
                var problem = speak is null ? null : await speak(client.GetStream(), limit.Token);
                checks.Add(new Check("Ports", $"{name}, port {port}", problem is null ? "ok" : "fail", problem ?? "Answering."));
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                ct.ThrowIfCancellationRequested();
                checks.Add(new Check("Ports", $"{name}, port {port}", "fail", $"Not answering: {ex.InnerException?.Message ?? ex.Message}"));
            }
        }
        checks.Add(new Check("Ports", "Firewall and router", "warn",
            "Cannot be checked from here. Make sure these ports are open to the server from outside."));
    }

    private async Task<SslStream> SecureAsync(NetworkStream stream, CancellationToken ct)
    {
        // The certificate is judged separately; here only whether the service answers matters.
        var tls = new SslStream(stream, true, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = options.Hostname }, ct);
        return tls;
    }

    private async Task<string?> HttpsAsync(NetworkStream stream, CancellationToken ct)
    {
        await using var tls = await SecureAsync(stream, ct);
        await tls.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /autodiscover/autodiscover.xml HTTP/1.1\r\nHost: {options.Hostname}\r\nConnection: close\r\n\r\n"), ct);
        using var reader = new StreamReader(tls, Encoding.UTF8);
        return (await reader.ReadToEndAsync(ct)).Contains("<ErrorCode>600</ErrorCode>") ? null : "Autodiscover did not answer as expected.";
    }

    private async Task<string?> ImapAsync(NetworkStream stream, CancellationToken ct)
    {
        await using var tls = await SecureAsync(stream, ct);
        using var reader = new StreamReader(tls, Encoding.ASCII);
        return (await reader.ReadLineAsync(ct))?.StartsWith("* OK", StringComparison.Ordinal) == true ? null : "No IMAP greeting.";
    }

    private static async Task<string?> SmtpAsync(NetworkStream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        return (await reader.ReadLineAsync(ct))?.StartsWith("220", StringComparison.Ordinal) == true ? null : "No SMTP greeting.";
    }

    private static async Task<string?> SubmissionAsync(NetworkStream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        if ((await reader.ReadLineAsync(ct))?.StartsWith("220", StringComparison.Ordinal) != true) return "No SMTP greeting.";
        await stream.WriteAsync("EHLO localhost\r\n"u8.ToArray(), ct);
        var offered = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            offered |= line.EndsWith("STARTTLS", StringComparison.Ordinal);
            if (line.Length < 4 || line[3] == ' ') break;
        }
        return offered ? null : "STARTTLS is not offered.";
    }

    private void Outlook(List<Check> checks)
    {
        var ready = imap.TlsPort + imap.Port > 0 && smtp.SubmissionPort > 0;
        if (options.Mapi.Enabled)
        {
            checks.Add(new Check("Outlook", "Automatic setup", "ok", "Outlook is offered an Exchange account (MAPI over HTTP). In Outlook, select Exchange 2013 or earlier."));
            return;
        }
        checks.Add(new Check("Outlook", "Automatic setup", ready ? "ok" : "fail", ready
            ? $"Outlook is told to use IMAP on {options.Hostname} port {(imap.TlsPort > 0 ? imap.TlsPort : imap.Port)} and SMTP on port {smtp.SubmissionPort}."
            : "Outlook needs IMAP and SMTP submission switched on."));
    }
}
