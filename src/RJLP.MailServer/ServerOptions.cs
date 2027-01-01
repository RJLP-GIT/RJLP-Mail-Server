namespace RJLP.MailServer;

/// <summary>Everything read from rjlp-mail-server.json.</summary>
public sealed class ServerOptions
{
    /// <summary>Public DNS name of this server; used in SMTP greetings, Autodiscover and certificates.</summary>
    public string Hostname { get; set; } = "localhost";
    /// <summary>Domains for which mail is delivered locally. Domains of existing users are always local.</summary>
    public List<string> Domains { get; set; } = [];
    /// <summary>Where the database, keys and certificates are kept.</summary>
    public string DataDirectory { get; set; } = "data";
    /// <summary>The key the database is encrypted with, or null when it is not. Never in the settings file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? DatabaseKey { get; set; }
    /// <summary>This server's site identifier: empty for the first site, whose settings are the server's own.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SiteId { get; set; } = "";
    /// <summary>Whether this is an additional site, which opens no network ports of its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSite => SiteId.Length > 0;
    /// <summary>For an additional site, the server's own settings, which say where keys are kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ServerOptions? KeyOptions { get; set; }
    /// <summary>The country database in use: the file named in the settings, or else the downloaded one.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CountryDatabase => Security.CountryFile.Length > 0 ? Security.CountryFile
        : GeoIpService.DatabaseFile((KeyOptions ?? this).DataDirectory);
    /// <summary>Largest message accepted or sent.</summary>
    public int MaxMessageBytes { get; set; } = 25 * 1024 * 1024;

    /// <summary>ActiveSync and Autodiscover listeners.</summary>
    public HttpOptions Http { get; set; } = new();
    /// <summary>SMTP listeners.</summary>
    public SmtpOptions Smtp { get; set; } = new();
    /// <summary>Outgoing mail.</summary>
    public OutboundOptions Outbound { get; set; } = new();
    /// <summary>Sign-in and device policy.</summary>
    public SecurityOptions Security { get; set; } = new();
    /// <summary>The server certificate.</summary>
    public TlsOptions Tls { get; set; } = new();
    /// <summary>The web administration interface.</summary>
    public AdminOptions Admin { get; set; } = new();
    /// <summary>Automatic certificates.</summary>
    public AcmeOptions Acme { get; set; } = new();
    /// <summary>Scheduled backups.</summary>
    public BackupOptions Backup { get; set; } = new();
    /// <summary>ActiveSync protocol choices.</summary>
    public EasOptions Eas { get; set; } = new();
    /// <summary>IMAP access for clients that cannot use ActiveSync.</summary>
    public ImapOptions Imap { get; set; } = new();
    /// <summary>Looking for new releases.</summary>
    public UpdateOptions Updates { get; set; } = new();
    /// <summary>MAPI over HTTP, for Outlook for Windows.</summary>
    public MapiOptions Mapi { get; set; } = new();
    /// <summary>Webmail for mailbox owners.</summary>
    public WebmailOptions Webmail { get; set; } = new();
    /// <summary>Screening of incoming mail, and how long deleted items are kept.</summary>
    public FilteringOptions Filtering { get; set; } = new();
    /// <summary>Large files sent as download links.</summary>
    public LinkOptions Links { get; set; } = new();
    /// <summary>Which addresses reach a mailbox besides its own and its aliases.</summary>
    public AddressOptions Addresses { get; set; } = new();
    /// <summary>Editing of rules from mail programs.</summary>
    public SieveOptions Sieve { get; set; } = new();
    /// <summary>Single sign-on to the web pages.</summary>
    public OidcOptions Oidc { get; set; } = new();
    /// <summary>Journaling of mail.</summary>
    public ComplianceOptions Compliance { get; set; } = new();
    /// <summary>Figures for monitoring tools.</summary>
    public MonitoringOptions Monitoring { get; set; } = new();
    /// <summary>Checking the clock.</summary>
    public TimeOptions Time { get; set; } = new();
    /// <summary>Virus scanning with ClamAV.</summary>
    public AntivirusOptions Antivirus { get; set; } = new();
    /// <summary>Password checks against Active Directory or LDAP.</summary>
    public LdapOptions Ldap { get; set; } = new();

    /// <summary>What the server records in its log.</summary>
    public LoggingOptions Logging { get; set; } = new();

    /// <summary>The configuration file these options came from, where the administration interface saves changes.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ConfigFile { get; set; } = "";
}

/// <summary>Outlook for Windows connecting as to an Exchange server.</summary>
public sealed class MapiOptions
{
    /// <summary>
    /// Answer MAPI over HTTP and tell Outlook about it in Autodiscover. An Outlook being set up is then offered an
    /// Exchange account in place of IMAP.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Offer Outlook an offline address book to download. Off unless switched on, so that an Outlook that
    /// already works is not changed by it.
    /// </summary>
    public bool OfflineAddressBook { get; set; }
}

/// <summary>Single sign-on with an OpenID Connect provider.</summary>
public sealed class OidcOptions
{
    public bool Enabled { get; set; }
    /// <summary>The provider's address, such as https://accounts.google.com.</summary>
    public string Issuer { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>What the button on the sign-in page says.</summary>
    public string ButtonText { get; set; } = "Sign in with your organisation";
    /// <summary>Accept an address the provider does not mark as verified. Only for a provider only you can add people to.</summary>
    public bool TrustUnverifiedEmail { get; set; }
    /// <summary>Who may sign in to the administration pages, as email=administrator.</summary>
    public List<string> Admins { get; set; } = [];
}

/// <summary>ManageSieve.</summary>
public sealed class SieveOptions
{
    /// <summary>The port, normally 4190. 0 is off.</summary>
    public int Port { get; set; }
}

/// <summary>Keeping records of mail.</summary>
public sealed class ComplianceOptions
{
    /// <summary>
    /// A mailbox on this server that is given a copy of every message sent or received, with all its
    /// recipients. Empty turns journaling off.
    /// </summary>
    public string JournalMailbox { get; set; } = "";
}

/// <summary>What the server records in its log.</summary>
public sealed class LoggingOptions
{
    /// <summary>Error, Warning, Information or Debug.</summary>
    public string Level { get; set; } = "Information";
    /// <summary>Days of daily log files kept in the data directory's logs folder. 0 writes no files.</summary>
    public int KeepDays { get; set; } = 14;
    /// <summary>Where else the log is sent.</summary>
    public SyslogOptions Syslog { get; set; } = new();
}

/// <summary>A syslog collector the log is also sent to.</summary>
public sealed class SyslogOptions
{
    /// <summary>Its name or address; empty to send nothing.</summary>
    public string Host { get; set; } = "";
    /// <summary>Its port: usually 514, or 6514 with TLS.</summary>
    public int Port { get; set; } = 514;
    /// <summary>udp, tcp or tls.</summary>
    public string Transport { get; set; } = "udp";
}

/// <summary>Automatic certificates from Let's Encrypt, or another ACME (RFC 8555) authority.</summary>
public sealed class AcmeOptions
{
    /// <summary>Let's Encrypt.</summary>
    public const string Production = "https://acme-v02.api.letsencrypt.org/directory";
    /// <summary>Let's Encrypt's test service: untrusted certificates, generous limits.</summary>
    public const string Staging = "https://acme-staging-v02.api.letsencrypt.org/directory";

    /// <summary>Request and renew the certificate automatically.</summary>
    public bool Enabled { get; set; }
    /// <summary>Set only after reading the authority's terms of service.</summary>
    public bool AgreeToTerms { get; set; }
    /// <summary>Where the authority sends expiry warnings.</summary>
    public string Email { get; set; } = "";
    /// <summary>DNS names to put in the certificate. Empty means the host name and autodiscover names.</summary>
    public List<string> Names { get; set; } = [];
    /// <summary>The ACME directory URL.</summary>
    public string DirectoryUrl { get; set; } = Production;
    /// <summary>Port that answers the HTTP-01 challenge. The authority always connects to public port 80.</summary>
    public int HttpPort { get; set; } = 80;
    /// <summary>PEM file of an extra root to trust for the directory URL (private or test authorities).</summary>
    public string TrustedRootFile { get; set; } = "";
}

/// <summary>The web administration interface. Always HTTPS. A port of 0 disables it.</summary>
public sealed class AdminOptions
{
    /// <summary>Loopback by default: reach it on the server itself or through an SSH tunnel.</summary>
    public string Address { get; set; } = "127.0.0.1";
    /// <summary>HTTPS port; 0 disables the interface.</summary>
    public int Port { get; set; } = 8443;
}

/// <summary>A port of 0 disables that listener.</summary>
public sealed class HttpOptions
{
    /// <summary>IP address to listen on.</summary>
    public string Address { get; set; } = "0.0.0.0";
    /// <summary>HTTPS port; normally 443.</summary>
    public int HttpsPort { get; set; } = 443;
    /// <summary>Plain HTTP port, only for use behind a TLS proxy.</summary>
    public int HttpPort { get; set; }
    /// <summary>Accept credentials over plain HTTP. Only for a TLS-terminating reverse proxy or local testing.</summary>
    public bool AllowInsecureAuth { get; set; }
}

/// <summary>SMTP listeners.</summary>
public sealed class SmtpOptions
{
    /// <summary>IP address to listen on.</summary>
    public string Address { get; set; } = "0.0.0.0";
    /// <summary>Server-to-server port; normally 25.</summary>
    public int Port { get; set; } = 25;
    /// <summary>Authenticated submission port; normally 587.</summary>
    public int SubmissionPort { get; set; } = 587;
    /// <summary>Allow AUTH without STARTTLS (testing only).</summary>
    public bool AllowInsecureAuth { get; set; }
    /// <summary>Simultaneous connections accepted.</summary>
    public int MaxConnections { get; set; } = 100;
    /// <summary>The MTA-STS policy published for senders: "off", "testing" or "enforce".</summary>
    public string MtaSts { get; set; } = "off";
}

/// <summary>Outgoing mail.</summary>
public sealed class OutboundOptions
{
    /// <summary>Text added to the end of mail sent to other servers. Empty adds nothing.</summary>
    public string Disclaimer { get; set; } = "";
    /// <summary>Relay all outgoing mail through this host. Empty means deliver directly using MX records.</summary>
    public string SmartHost { get; set; } = "";
    /// <summary>587 uses STARTTLS; 465 uses TLS from the start.</summary>
    public int SmartHostPort { get; set; } = 587;
    /// <summary>Account at the smart host, if it needs one.</summary>
    public string SmartHostUser { get; set; } = "";
    /// <summary>Password for that account, stored in the configuration file.</summary>
    public string SmartHostPassword { get; set; } = "";
    /// <summary>DNS server for MX lookups. Empty uses the system's resolver.</summary>
    public string DnsServer { get; set; } = "";
    /// <summary>DKIM selector; signing is off while empty.</summary>
    public string DkimSelector { get; set; } = "";
    /// <summary>PEM private key used for DKIM signatures.</summary>
    public string DkimKeyFile { get; set; } = "";
    /// <summary>
    /// Hold to the certificates domains publish in signed DNS (DANE). The resolver in use must check DNSSEC, and
    /// the way to it must be trusted: its word for that is taken.
    /// </summary>
    public bool Dane { get; set; }
    /// <summary>Send domains that ask for them a daily report of how encryption to them went.</summary>
    public bool TlsReports { get; set; }
}

/// <summary>Sign-in and device policy.</summary>
public sealed class SecurityOptions
{
    /// <summary>A phone that has not connected before waits until its owner or an administrator allows it.</summary>
    public bool ApproveDevices { get; set; }
    /// <summary>Let people who gave a recovery address reset a forgotten password by email.</summary>
    public bool PasswordReset { get; set; }
    /// <summary>Require devices to complete ActiveSync provisioning, which also enables remote wipe.</summary>
    public bool RequireProvisioning { get; set; } = true;
    /// <summary>Ask devices to enforce a screen lock.</summary>
    public bool RequireDevicePassword { get; set; }
    /// <summary>Failed sign-ins from one address before it is locked out.</summary>
    public int MaxAuthFailures { get; set; } = 10;
    /// <summary>How long a lockout lasts.</summary>
    public int LockoutMinutes { get; set; } = 15;
    /// <summary>Most recipients one mailbox may send to in an hour; 0 means no limit.</summary>
    public int SendLimitPerHour { get; set; } = 200;
    /// <summary>Most recipients one mailbox may send to in a day; 0 means no limit.</summary>
    public int SendLimitPerDay { get; set; } = 1000;
    /// <summary>Tell people about sign-ins from somewhere new: "web" for the web pages, "all" for programs too, or "off".</summary>
    public string SignInAlerts { get; set; } = "web";
    /// <summary>Networks the administration pages may be used from. With nothing here and no countries, anywhere.</summary>
    public List<string> AdminNetworks { get; set; } = [];
    /// <summary>
    /// Addresses of load balancers that say who is connecting with the PROXY protocol. Every connection from them,
    /// on every port, must start with its header.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];
    /// <summary>A whitelist: if any are named, the administration pages may be used from these countries only.</summary>
    public List<string> AdminCountries { get; set; } = [];
    /// <summary>Countries the administration pages are refused to.</summary>
    public List<string> AdminBlockedCountries { get; set; } = [];
    /// <summary>Networks webmail may be used from. With nothing here and no countries, anywhere.</summary>
    public List<string> WebmailNetworks { get; set; } = [];
    /// <summary>A whitelist: if any are named, webmail may be used from these countries only.</summary>
    public List<string> WebmailCountries { get; set; } = [];
    /// <summary>Countries webmail and password reset are refused to.</summary>
    public List<string> WebmailBlockedCountries { get; set; } = [];
    /// <summary>A list of countries by address: lines of "first,last,code". Needed for the country limits.</summary>
    public string CountryFile { get; set; } = "";
    /// <summary>The longest an administrator may choose to stay signed in, in minutes: one of the choices offered.</summary>
    public int MaxStayAdminMinutes { get; set; } = 43200;
    /// <summary>The same for webmail.</summary>
    public int MaxStayWebmailMinutes { get; set; } = 43200;
    /// <summary>A whitelist: if any are named, phones and mail programs may sign in from these countries only.</summary>
    public List<string> MailCountries { get; set; } = [];
    /// <summary>Countries phones and mail programs may not sign in from.</summary>
    public List<string> MailBlockedCountries { get; set; } = [];
    /// <summary>The account with MaxMind whose free GeoLite2 Country database is downloaded.</summary>
    public string MaxMindAccountId { get; set; } = "";
    /// <summary>Its licence key.</summary>
    public string MaxMindLicenseKey { get; set; } = "";
}

/// <summary>The server certificate.</summary>
public sealed class TlsOptions
{
    /// <summary>PFX file, or PEM certificate chain (then set KeyFile). Empty generates a self-signed certificate.</summary>
    public string CertificateFile { get; set; } = "";
    /// <summary>PEM private key, when CertificateFile is PEM.</summary>
    public string KeyFile { get; set; } = "";
    /// <summary>Password of a PFX file.</summary>
    public string Password { get; set; } = "";
}

/// <summary>ActiveSync protocol choices.</summary>
public sealed class EasOptions
{
    /// <summary>Also offer protocol 16.0 and 16.1.</summary>
    public bool Version16 { get; set; } = true;
}

/// <summary>IMAP listeners. A port of 0 disables one.</summary>
public sealed class ImapOptions
{
    /// <summary>IP address to listen on.</summary>
    public string Address { get; set; } = "0.0.0.0";
    /// <summary>Port with STARTTLS; normally 143.</summary>
    public int Port { get; set; } = 143;
    /// <summary>Port with TLS from the start; normally 993.</summary>
    public int TlsPort { get; set; } = 993;
    /// <summary>POP3 port with STLS; normally 110. Off unless set.</summary>
    public int Pop3Port { get; set; }
    /// <summary>POP3 port with TLS from the start; normally 995. Off unless set.</summary>
    public int Pop3TlsPort { get; set; }
    /// <summary>Accept passwords without TLS (testing only).</summary>
    public bool AllowInsecureAuth { get; set; }
    /// <summary>Simultaneous connections accepted.</summary>
    public int MaxConnections { get; set; } = 200;
}

/// <summary>What to do when sender checks fail.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<SenderCheckMode>))]
public enum SenderCheckMode
{
    /// <summary>No checks.</summary>
    Off,
    /// <summary>Failing mail that the sender's domain asks to be refused or quarantined goes to Junk.</summary>
    Mark,
    /// <summary>Also refuse mail whose domain asks for that.</summary>
    Enforce
}

/// <summary>Looking for new releases.</summary>
public sealed class UpdateOptions
{
    /// <summary>Look for a new release twice a day.</summary>
    public bool Check { get; set; } = true;
    /// <summary>The GitHub repository releases come from, as owner/name.</summary>
    public string Repository { get; set; } = "RJLP-GIT/RJLP-Mail-Server";
    /// <summary>A GitHub access token, needed only when the repository is private. It only needs to read contents.</summary>
    public string Token { get; set; } = "";
}

/// <summary>Screening and housekeeping for mail.</summary>
public sealed class FilteringOptions
{
    /// <summary>Unpack Outlook's winmail.dat into ordinary attachments as mail is delivered.</summary>
    public bool UnpackWinmail { get; set; } = true;
    /// <summary>Two-letter country codes: mail from a server in one of them is filed in Junk Email, never refused.</summary>
    public List<string> JunkCountries { get; set; } = [];
    /// <summary>SPF, DKIM and DMARC checks on mail from other servers.</summary>
    public SenderCheckMode SenderChecks { get; set; } = SenderCheckMode.Mark;
    /// <summary>Address of a Spam Scanner HTTP server, such as http://127.0.0.1:7832. Empty turns it off.</summary>
    public string SpamScannerUrl { get; set; } = "";
    /// <summary>The score at which mail is filed as junk. 0 leaves the decision to Spam Scanner.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public double SpamThreshold { get; set; }
    /// <summary>Senders (address, domain, IP address or range) whose mail is never filed as spam.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SpamAllow { get; set; }
    /// <summary>Senders whose mail is always filed as junk.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SpamBlock { get; set; }
    /// <summary>Two-letter codes of the languages expected; mail in another scores higher. Null accepts all.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SpamLanguages { get; set; }
    /// <summary>Do not teach Spam Scanner when webmail users report junk or not junk.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IgnoreJunkReports { get; set; }
    /// <summary>No longer used. Accepted so that settings written for version 1.0 still load.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RspamdUrl { get; set; }
    /// <summary>Days that permanently deleted items can be recovered. 0 keeps nothing.</summary>
    public int RecoverableDays { get; set; } = 14;
    /// <summary>Warn a mailbox owner when this much of the storage limit is used. 0 turns warnings off.</summary>
    public int QuotaWarningPercent { get; set; } = 90;
    /// <summary>Delete what has been in Deleted Items for this many days. 0 keeps it. A mailbox can have its own.</summary>
    public int EmptyDeletedDays { get; set; }
    /// <summary>Delete what has been in Junk Email for this many days. 0 keeps it.</summary>
    public int EmptyJunkDays { get; set; }
    /// <summary>Delete mail received more than this many days ago, in every folder. 0 keeps it. A mailbox can have its own.</summary>
    public int DeleteMailAfterDays { get; set; }
    /// <summary>DNS blocklists asked about servers that connect, such as zen.spamhaus.org.</summary>
    public List<string> Blocklists { get; set; } = [];
    /// <summary>Ask unknown senders to try again in a few minutes, which much junk never does.</summary>
    public bool Greylisting { get; set; }
    /// <summary>Email each owner once a day what went to Junk Email.</summary>
    public bool JunkDigest { get; set; }
}

/// <summary>Files too big to attach, which webmail stores here and sends as a link.</summary>
public sealed class LinkOptions
{
    /// <summary>Offer links.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Webmail sends a file as a link when it is larger than this.</summary>
    public int OverMb { get; set; } = 15;
    /// <summary>The largest file that may be shared this way.</summary>
    public int MaxMb { get; set; } = 500;
    /// <summary>How long a link works.</summary>
    public int Days { get; set; } = 14;
    /// <summary>The most one mailbox may have shared at a time.</summary>
    public int TotalMb { get; set; } = 2048;
}

/// <summary>Where the ClamAV daemon is, and what to do without it.</summary>
public sealed class AntivirusOptions
{
    /// <summary>Check every message with clamd.</summary>
    public bool Enabled { get; set; }
    /// <summary>The computer clamd runs on. Messages go there unencrypted, so keep it on this one or a private network.</summary>
    public string Host { get; set; } = "127.0.0.1";
    /// <summary>The TCPSocket port of clamd.</summary>
    public int Port { get; set; } = 3310;
    /// <summary>Accept mail that cannot be checked. Otherwise the sender is told to try again.</summary>
    public bool AcceptUnscanned { get; set; }
}

/// <summary>A directory that checks the passwords of mailboxes marked for it.</summary>
public sealed class LdapOptions
{
    /// <summary>Allow mailboxes to sign in with their directory password.</summary>
    public bool Enabled { get; set; }
    /// <summary>Directory server (a domain controller).</summary>
    public string Server { get; set; } = "";
    /// <summary>636 for LDAP over TLS.</summary>
    public int Port { get; set; } = 636;
    /// <summary>Use TLS. Without it passwords cross the network in the clear.</summary>
    public bool Tls { get; set; } = true;
    /// <summary>Name to sign in as: {email}, {user} and {domain} are replaced, e.g. "EXAMPLE\\{user}".</summary>
    public string BindName { get; set; } = "{email}";
    /// <summary>The server's certificate file, when it is not issued by a trusted authority.</summary>
    public string CertificateFile { get; set; } = "";
}

/// <summary>Webmail, served at /mail on the HTTPS port.</summary>
public sealed class WebmailOptions
{
    /// <summary>Offer webmail.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Sign-ins a user may spend without finishing two-factor setup before an administrator must reset it.</summary>
    public int SetupChances { get; set; } = 5;
    /// <summary>Lets the installed web app stay signed in, without the half hour idle limit.</summary>
    public bool AllowAppSignIn { get; set; } = true;
    /// <summary>Lets people be notified while webmail is closed, through their browser maker's push service.</summary>
    public bool AllowPush { get; set; } = true;
}

/// <summary>Which addresses reach a mailbox besides its own and its aliases.</summary>
public sealed class AddressOptions
{
    /// <summary>Mail to name+anything@ reaches name@.</summary>
    public bool PlusAddressing { get; set; } = true;
    /// <summary>"domain mailbox" pairs: mail to unknown addresses of the domain goes to that mailbox.</summary>
    public List<string> CatchAll { get; set; } = [];
}

/// <summary>Where the right time is asked for.</summary>
public sealed class TimeOptions
{
    /// <summary>The time server the clock is compared with, as a name or name:port. Empty turns the comparison off.</summary>
    public string Server { get; set; } = "pool.ntp.org";
}

/// <summary>Figures for monitoring tools.</summary>
public sealed class MonitoringOptions
{
    /// <summary>The bearer token /metrics asks for. Empty turns the page off.</summary>
    public string Token { get; set; } = "";
    /// <summary>Asked for the address the internet sees, shown on the dashboard. Empty asks nobody.</summary>
    public string PublicAddressUrl { get; set; } = "https://api.ipify.org";
}
