using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RJLP.MailServer;

/// <summary>
/// The server certificate and its chain, shared by HTTPS and SMTP. Replaced without a restart when the
/// administration interface installs a new one or the files change on disk (e.g. an ACME renewal).
/// </summary>
public sealed class CertificateProvider
{
    private readonly ServerOptions _options;
    private readonly Lock _gate = new();
    private SslStreamCertificateContext _context = null!;
    private X509Certificate2 _leaf = null!;
    private DateTime _stamp, _nextCheck;

    /// <summary>Loads the configured certificate, creating a self-signed one if none is configured.</summary>
    public CertificateProvider(ServerOptions options)
    {
        _options = options;
        Reload();
    }

    /// <summary>The server's own certificate.</summary>
    public X509Certificate2 Leaf { get { _ = Context; return _leaf; } }

    /// <summary>Certificate and intermediates for TLS handshakes; reloads if the files on disk changed.</summary>
    public SslStreamCertificateContext Context
    {
        get
        {
            lock (_gate)
            {
                if (DateTime.UtcNow >= _nextCheck)
                {
                    _nextCheck = DateTime.UtcNow.AddMinutes(1);
                    if (Stamp() != _stamp)
                    {
                        // A renewal tool may be half way through writing; keep the old one and try again.
                        try { Reload(); }
                        catch (Exception ex) when (ex is CryptographicException or IOException) { }
                    }
                }
                return _context;
            }
        }
    }

    /// <summary>Where the generated self-signed certificate is kept.</summary>
    public string SelfSignedFile => Path.Combine(_options.DataDirectory, "selfsigned.pfx");
    private string CurrentFile => _options.Tls.CertificateFile.Length > 0 ? _options.Tls.CertificateFile : SelfSignedFile;

    private DateTime Stamp() => new[] { CurrentFile, _options.Tls.KeyFile }
        .Where(f => f.Length > 0 && File.Exists(f)).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();

    /// <summary>Reads the configured files again. Throws if they are unusable, keeping the previous certificate.</summary>
    public void Reload()
    {
        lock (_gate)
        {
            var tls = _options.Tls;
            if (tls.CertificateFile.Length == 0 && !File.Exists(SelfSignedFile)) CreateSelfSigned();
            var certificates = tls.KeyFile.Length > 0
                ? FromPem(File.ReadAllText(CurrentFile), File.ReadAllText(tls.KeyFile))
                : X509CertificateLoader.LoadPkcs12CollectionFromFile(CurrentFile, tls.CertificateFile.Length > 0 ? tls.Password : null);
            var leaf = certificates.FirstOrDefault(c => c.HasPrivateKey)
                       ?? throw new CryptographicException("The certificate file has no private key.");
            var chain = new X509Certificate2Collection(certificates.Where(c => c != leaf).ToArray());
            _context = SslStreamCertificateContext.Create(leaf, chain, offline: true);
            _leaf = leaf;
            _stamp = Stamp();
        }
    }

    /// <summary>Combines a PEM certificate chain (server certificate first) with its private key.</summary>
    public static X509Certificate2Collection FromPem(string certificatePem, string keyPem)
    {
        var all = new X509Certificate2Collection();
        all.ImportFromPem(certificatePem);
        if (all.Count == 0) throw new CryptographicException("No certificate found in the PEM text.");
        using var keyed = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        // Windows cannot use an ephemeral PEM key for TLS; round-trip through PKCS#12.
        var result = new X509Certificate2Collection(X509CertificateLoader.LoadPkcs12(keyed.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.Exportable));
        result.AddRange(all.Skip(1).ToArray());
        return result;
    }

    /// <summary>Saves a new certificate, records it in the configuration file and starts using it at once.</summary>
    public void Install(X509Certificate2Collection certificates)
    {
        var path = Path.Combine(_options.DataDirectory, "server-certificate.pfx");
        PrivateFile.Write(path, certificates.Export(X509ContentType.Pkcs12)!);
        Use(path);
    }

    /// <summary>Switches to another certificate file; an empty path means the self-signed one.</summary>
    public void Use(string path)
    {
        if (_options.ConfigFile.Length > 0)
        {
            var saved = Admin.ConfigFile.ReadRaw(_options);
            saved.Tls = new TlsOptions { CertificateFile = path };
            Admin.ConfigFile.Save(_options.ConfigFile, saved);
        }
        lock (_gate)
        {
            _options.Tls = new TlsOptions { CertificateFile = path };
            Reload();
        }
    }

    /// <summary>The DNS names a certificate for this server should cover.</summary>
    public List<string> Names()
    {
        var names = new List<string> { _options.Hostname };
        names.AddRange(_options.Domains.Select(d => "autodiscover." + d));
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A server-certificate request for these names, used for self-signed, CSR and ACME certificates.</summary>
    public static CertificateRequest Request(RSA key, IReadOnlyList<string> names)
    {
        var request = new CertificateRequest($"CN={names[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternatives = new SubjectAlternativeNameBuilder();
        foreach (var name in names) alternatives.AddDnsName(name);
        request.CertificateExtensions.Add(alternatives.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return request;
    }

    /// <summary>Writes a new self-signed certificate, valid for just over a year.</summary>
    public void CreateSelfSigned()
    {
        using var key = RSA.Create(2048);
        using var certificate = Request(key, Names()).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(397));
        PrivateFile.Write(SelfSignedFile, certificate.Export(X509ContentType.Pkcs12));
    }
}

/// <summary>Writes files that hold keys or passwords.</summary>
public static class PrivateFile
{
    /// <summary>Writes atomically, readable only by the service account (and its group) on Unix.</summary>
    public static void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        using (var stream = new FileStream(temporary, options)) stream.Write(data);
        File.Move(temporary, path, overwrite: true);
    }
}
