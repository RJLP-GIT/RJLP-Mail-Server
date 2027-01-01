using System.Text.Json;
using RJLP.MailServer.Admin;

namespace RJLP.MailServer.Sites;

/// <summary>An additional site as listed in sites.json. Only the super administrator changes these.</summary>
public sealed record SiteEntry(string Id, string Name, string Domain, string Hostname);

/// <summary>One site: a whole server's worth of services over its own folder, database, certificate and settings.</summary>
public sealed class Site(string id, ServerOptions options, IServiceProvider services)
{
    public string Id { get; } = id;
    public ServerOptions Options { get; } = options;
    public IServiceProvider Services { get; } = services;
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
}

/// <summary>
/// The sites of this server. The first is the server's own settings and data; each further one has a folder under
/// sites/. Only the first opens network ports: what arrives there is handed to the site it is for.
/// </summary>
public sealed class SiteHost(ServerOptions main, Func<ServerOptions, IServiceProvider> build) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly SemaphoreSlim _changing = new(1);
    private volatile Site[] _sites = [];
    private Site? _first;

    /// <summary>The first site.</summary>
    public Site Main => _first ?? throw new InvalidOperationException("The sites are not ready.");
    /// <summary>The additional sites.</summary>
    public IReadOnlyList<Site> Others => _sites;

    private static string ConfigFolder(ServerOptions options) =>
        options.ConfigFile.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(options.ConfigFile))! : options.DataDirectory;

    /// <summary>The list of additional sites, beside the server's settings.</summary>
    public static string RegistryFile(ServerOptions options) => Path.Combine(ConfigFolder(options), "sites.json");

    public static List<SiteEntry> Registry(ServerOptions options) => File.Exists(RegistryFile(options))
        ? JsonSerializer.Deserialize<List<SiteEntry>>(File.ReadAllText(RegistryFile(options))) ?? [] : [];

    private void Save(List<SiteEntry> entries) => PrivateFile.Write(RegistryFile(main), JsonSerializer.SerializeToUtf8Bytes(entries, Json));

    /// <summary>The folder of an additional site.</summary>
    public static string FolderOf(ServerOptions main, string id) => Path.Combine(main.DataDirectory, "sites", id);

    /// <summary>
    /// A site's settings: its own file, with what belongs to the whole server taken from the first site. Nothing a
    /// site's administrator saves can point it at another site's files or change which names it answers to.
    /// </summary>
    public static ServerOptions LoadOptions(ServerOptions main, SiteEntry entry)
    {
        var folder = FolderOf(main, entry.Id);
        var options = ConfigFile.Load(Path.Combine(folder, "site.json"));
        options.SiteId = entry.Id;
        options.KeyOptions = main;
        options.DataDirectory = folder;
        options.Hostname = entry.Hostname;
        options.Domains = [entry.Domain];

        // Listeners are the server's.
        options.Http = main.Http;
        options.Admin = main.Admin;
        options.Smtp.Address = main.Smtp.Address;
        options.Smtp.Port = main.Smtp.Port;
        options.Smtp.SubmissionPort = main.Smtp.SubmissionPort;
        options.Imap.Address = main.Imap.Address;
        options.Imap.Port = main.Imap.Port;
        options.Imap.TlsPort = main.Imap.TlsPort;
        options.Imap.Pop3Port = main.Imap.Pop3Port;
        options.Imap.Pop3TlsPort = main.Imap.Pop3TlsPort;
        options.Sieve.Port = main.Sieve.Port;
        options.Antivirus = main.Antivirus;
        options.Updates = main.Updates;
        // How long a sign-in may be kept is the server's to say.
        options.Security.MaxStayAdminMinutes = main.Security.MaxStayAdminMinutes;
        options.Security.MaxStayWebmailMinutes = main.Security.MaxStayWebmailMinutes;
        // One country database serves every site.
        options.Security.CountryFile = options.Security.CountryFile.Length > 0 && Inside(folder, options.Security.CountryFile)
            ? options.Security.CountryFile : main.CountryDatabase;
        // The server's spam scanner serves every site. What one site's users report does not teach it for the others.
        if (options.Filtering.SpamScannerUrl.Length == 0 && main.Filtering.SpamScannerUrl.Length > 0)
        {
            options.Filtering.SpamScannerUrl = main.Filtering.SpamScannerUrl;
            options.Filtering.IgnoreJunkReports = true;
        }

        string Own(string path) => path.Length > 0 && Inside(folder, path) ? path : "";
        options.Tls.CertificateFile = Own(options.Tls.CertificateFile);
        options.Tls.KeyFile = Own(options.Tls.KeyFile);
        options.Outbound.DkimKeyFile = Own(options.Outbound.DkimKeyFile);
        options.Acme.TrustedRootFile = "";
        return options;
    }

    /// <summary>
    /// The settings to restore a site's backup into, listing the site again if this server does not have it, such as
    /// on a new computer. Everything taken from the backup is checked first.
    /// </summary>
    public static ServerOptions ForRestore(ServerOptions main, SiteEntry from)
    {
        var entries = Registry(main);
        var entry = entries.FirstOrDefault(e => e.Domain.Equals(from.Domain, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            static bool Dns(string value) => value.Length is > 0 and <= 253 && value.Contains('.') && Uri.CheckHostName(value) == UriHostNameType.Dns;
            if (!Dns(from.Domain) || !Dns(from.Hostname) || from.Id.Length == 0 || from.Id == SiteDatabase.FirstSite ||
                !from.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '~') || entries.Any(e => e.Id == from.Id))
                throw new InvalidDataException("The site this backup describes cannot be added here.");
            if (main.Domains.Contains(from.Domain, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"{from.Domain} belongs to the first site of this server.");
            entry = from;
            PrivateFile.Write(RegistryFile(main), JsonSerializer.SerializeToUtf8Bytes(entries.Append(entry).ToList(), Json));
        }
        var settings = Path.Combine(FolderOf(main, entry.Id), "site.json");
        if (!File.Exists(settings))
        {
            Directory.CreateDirectory(FolderOf(main, entry.Id));
            ConfigFile.Save(settings, new ServerOptions { Hostname = entry.Hostname, Domains = [entry.Domain], DataDirectory = "." });
        }
        return LoadOptions(main, entry);
    }

    private static bool Inside(string folder, string path) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Takes the first site's services and builds the rest. Nothing runs until <see cref="StartAsync"/>.</summary>
    public void Load(IServiceProvider first, ILogger log)
    {
        _first = new Site("", main, first);
        var sites = new List<Site>();
        foreach (var entry in Registry(main))
        {
            // One site that cannot be opened must not stop the others' mail.
            try { sites.Add(Open(entry, log)); }
            catch (Exception ex) { log.LogError(ex, "The site {Site} could not be opened and is not being served", entry.Domain); }
        }
        _sites = [.. sites];
    }

    private Site Open(SiteEntry entry, ILogger log)
    {
        var options = LoadOptions(main, entry);
        if (Backup.Restore.IsPending(options))
        {
            SiteDatabase.Protect(options, convert: false);
            log.LogWarning("Restored {What} for {Site}", string.Join(", ", Backup.Restore.Apply(options)), entry.Domain);
            options = LoadOptions(main, entry);
        }
        SiteDatabase.Protect(options, convert: true);
        var services = build(options);
        _ = services.GetRequiredService<Storage.MailStore>(); // fail now rather than on the first request
        return new Site(entry.Id, options, services);
    }

    public async Task StartAsync(CancellationToken stop)
    {
        foreach (var site in _sites) await StartAsync(site, stop);
    }

    private static async Task StartAsync(Site site, CancellationToken stop)
    {
        foreach (var service in site.Services.GetServices<IHostedService>()) await service.StartAsync(stop);
    }

    private static async Task StopAsync(Site site, CancellationToken stop)
    {
        foreach (var service in site.Services.GetServices<IHostedService>().Reverse())
        {
            try { await service.StopAsync(stop); }
            catch (OperationCanceledException) { }
        }
        var logs = site.Services.GetRequiredService<LogBuffer>();
        if (site.Services is IAsyncDisposable disposable) await disposable.DisposeAsync();
        logs.CloseFile(); // otherwise the folder cannot be moved
    }

    public async ValueTask DisposeAsync()
    {
        var sites = _sites;
        _sites = [];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var site in sites) await StopAsync(site, limit.Token);
    }

    // ---- finding the site something is for ----

    /// <summary>The site that receives mail for a domain.</summary>
    public Site ForDomain(string domain) =>
        _sites.FirstOrDefault(s => s.Options.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase)) ?? Main;

    /// <summary>The site of an email address or user name.</summary>
    public Site ForAddress(string address) => address.LastIndexOf('@') is var at and >= 0 ? ForDomain(address[(at + 1)..]) : Main;

    /// <summary>The additional site a host name belongs to, or null.</summary>
    public Site? ForHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return null;
        host = host.TrimEnd('.');
        var sites = _sites;
        var found = sites.FirstOrDefault(s => s.Options.Hostname.Equals(host, StringComparison.OrdinalIgnoreCase));
        return found ?? sites.FirstOrDefault(s => s.Options.Domains.Any(d =>
            host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.Equals("autodiscover." + d, StringComparison.OrdinalIgnoreCase) ||
            host.Equals("mta-sts." + d, StringComparison.OrdinalIgnoreCase)));
    }

    public Site? Find(string? id) => _sites.FirstOrDefault(s => s.Id == id);

    /// <summary>The certificate for the name a program asks for, falling back to the given one.</summary>
    public System.Net.Security.SslStreamCertificateContext Certificate(string? host, CertificateProvider otherwise) =>
        (ForHost(host)?.Get<CertificateProvider>() ?? otherwise).Context;

    // ---- adding and removing ----

    /// <summary>Why a site cannot be made with these names, or null.</summary>
    public string? Problem(string name, string domain, string hostname)
    {
        static bool Dns(string value) => value.Length <= 253 && value.Contains('.') && Uri.CheckHostName(value) == UriHostNameType.Dns;
        if (name.Length is 0 or > 60 || name.Any(char.IsControl)) return "Enter a name for the site.";
        if (!Dns(domain)) return "Enter the mail domain, such as example.com.";
        if (!Dns(hostname)) return "Enter the server name of the site, such as mail.example.com.";
        var all = _sites.Prepend(Main).ToList();
        if (all.Any(s => s.Options.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase)) ||
            Main.Get<Storage.MailStore>().Users().Any(u => u.Email.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase)))
            return "That domain is already in use.";
        if (all.Any(s => s.Options.Hostname.Equals(hostname, StringComparison.OrdinalIgnoreCase)))
            return "Another site already has that server name.";
        return null;
    }

    /// <summary>Makes a site and starts serving it. <paramref name="prepare"/> fills the new database first.</summary>
    public async Task<Site> CreateAsync(string name, string domain, string hostname, Action<Site> prepare, ILogger log)
    {
        await _changing.WaitAsync();
        try
        {
            domain = domain.ToLowerInvariant();
            hostname = hostname.ToLowerInvariant();
            if (Problem(name, domain, hostname) is { } problem) throw new ArgumentException(problem);
            var id = new string(domain.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
            var taken = Registry(main).Select(e => e.Id).ToHashSet();
            for (var n = 2; taken.Contains(id) || Directory.Exists(FolderOf(main, id)) || id == SiteDatabase.FirstSite; n++)
                id = $"{id.Split('~')[0]}~{n}";

            var folder = FolderOf(main, id);
            Directory.CreateDirectory(folder);
            var settings = new ServerOptions { Hostname = hostname, Domains = [domain], DataDirectory = "." };
            ConfigFile.Save(Path.Combine(folder, "site.json"), settings);
            var entry = new SiteEntry(id, name, domain, hostname);
            Site? site = null;
            try
            {
                site = Open(entry, log);
                prepare(site);
                await StartAsync(site, CancellationToken.None);
                Save([.. Registry(main), entry]);
            }
            catch
            {
                // Only what was made just now: a half-built site is not left behind.
                if (site is not null) await StopAsync(site, CancellationToken.None);
                Directory.Delete(folder, recursive: true);
                File.Delete(Path.Combine(SiteKeys.Folder(main), id + ".key"));
                throw;
            }
            _sites = [.. _sites, site];
            return site;
        }
        finally { _changing.Release(); }
    }

    /// <summary>The name shown for the first site; empty until one is given.</summary>
    public string FirstName => Main.Get<Storage.MailStore>().GetMeta("site.name") ?? "";

    /// <summary>Gives a site another name. Only the label changes; "main" is the first site.</summary>
    public async Task RenameAsync(string id, string name)
    {
        await _changing.WaitAsync();
        try
        {
            var first = id == SiteDatabase.FirstSite;
            var entries = Registry(main);
            if (!first && entries.All(e => e.Id != id)) throw new ArgumentException("No such site.");
            if (name.Length is 0 or > 60 || name.Any(char.IsControl)) throw new ArgumentException("Enter a name of up to 60 characters.");
            var others = entries.Where(e => e.Id != id).Select(e => e.Name).Append(first ? "" : FirstName);
            if (others.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Another site already has that name.");
            if (first) Main.Get<Storage.MailStore>().SetMeta("site.name", name);
            else Save(entries.Select(e => e.Id == id ? e with { Name = name } : e).ToList());
        }
        finally { _changing.Release(); }
    }

    /// <summary>Stops serving a site and sets its folder and key aside. Nothing is erased.</summary>
    public async Task<string> RemoveAsync(string id)
    {
        await _changing.WaitAsync();
        try
        {
            var site = Find(id);
            var entries = Registry(main);
            if (entries.All(e => e.Id != id)) throw new ArgumentException("No such site.");
            _sites = _sites.Where(s => s.Id != id).ToArray();
            Save(entries.Where(e => e.Id != id).ToList());
            if (site is not null) await StopAsync(site, CancellationToken.None);
            var removed = Path.Combine(main.DataDirectory, "removed-sites", $"{id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(Path.GetDirectoryName(removed)!);
            // Something may still be letting go of a file for a moment.
            for (var attempt = 1; Directory.Exists(FolderOf(main, id)); attempt++)
            {
                try { Directory.Move(FolderOf(main, id), removed); }
                catch (IOException) when (attempt < 20) { await Task.Delay(250); }
                catch (IOException ex)
                {
                    throw new IOException($"The site is no longer served, but its folder {FolderOf(main, id)} is still in use " +
                                          $"and was left where it is: {ex.Message}");
                }
            }
            // The key goes with the data, so that a new site of the same name starts with its own.
            var key = Path.Combine(SiteKeys.Folder(main), id + ".key");
            if (File.Exists(key)) File.Move(key, Path.Combine(SiteKeys.Folder(main), Path.GetFileName(removed) + ".key"));
            return removed;
        }
        finally { _changing.Release(); }
    }

    public List<SiteEntry> Entries() => Registry(main);
}
