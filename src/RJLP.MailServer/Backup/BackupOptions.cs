namespace RJLP.MailServer;

/// <summary>What is backed up, where to, and when.</summary>
public sealed class BackupOptions
{
    /// <summary>Folder that receives backups. Empty means "backups" inside the data directory.</summary>
    public string Directory { get; set; } = "";
    /// <summary>Include the configuration file.</summary>
    public bool Configuration { get; set; } = true;
    /// <summary>Include the database: mailboxes, contacts, calendars, accounts, groups and sharing.</summary>
    public bool Mailboxes { get; set; } = true;
    /// <summary>Include certificates and keys (server certificate, DKIM, Let's Encrypt account).</summary>
    public bool System { get; set; } = true;
    /// <summary>Encrypts backups when set. Keep a copy elsewhere: without it they cannot be restored.</summary>
    public string Passphrase { get; set; } = "";
    /// <summary>Schedule of full backups.</summary>
    public BackupSchedule Full { get; set; } = new() { Days = [DayOfWeek.Sunday] };
    /// <summary>Schedule of differential backups: everything changed since the last full one.</summary>
    public BackupSchedule Differential { get; set; } = new()
    {
        Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday]
    };
    /// <summary>Full backups kept. Older ones are deleted together with their differentials.</summary>
    public int KeepFull { get; set; } = 4;
    /// <summary>A second folder, such as a network share, that each backup is also copied to.</summary>
    public string CopyTo { get; set; } = "";
    /// <summary>Signs in to <see cref="CopyTo"/> when it is a Windows network share. Empty uses the service account.</summary>
    public string CopyUser { get; set; } = "";
    /// <summary>The password for <see cref="CopyUser"/>.</summary>
    public string CopyPassword { get; set; } = "";
    /// <summary>An FTP server that each backup is also uploaded to.</summary>
    public FtpOptions Ftp { get; set; } = new();
    /// <summary>Cloud storage that each backup is also uploaded to.</summary>
    public S3Options S3 { get; set; } = new();
}

/// <summary>An FTP or SFTP server.</summary>
public sealed class FtpOptions
{
    /// <summary>The server's name or address. Empty switches uploading off.</summary>
    public string Host { get; set; } = "";
    /// <summary>Usually 21, or 990 for implicit TLS.</summary>
    public int Port { get; set; } = 21;
    /// <summary>"explicit" (TLS asked for after connecting), "implicit" (TLS from the start), "none", or "sftp" (over SSH).</summary>
    public string Security { get; set; } = "explicit";
    /// <summary>The account to sign in as.</summary>
    public string User { get; set; } = "";
    /// <summary>Its password.</summary>
    public string Password { get; set; } = "";
    /// <summary>A folder on the server; made if it is not there.</summary>
    public string Folder { get; set; } = "";
    /// <summary>
    /// SHA-256 of a certificate to accept although no authority vouches for it, as on many NAS boxes. For SFTP,
    /// the fingerprint of the server's host key, which is always needed.
    /// </summary>
    public string Fingerprint { get; set; } = "";
}

/// <summary>Storage that speaks the S3 protocol.</summary>
public sealed class S3Options
{
    /// <summary>The service address, such as https://s3.eu-west-1.amazonaws.com. Empty switches uploading off.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>The region the service expects.</summary>
    public string Region { get; set; } = "us-east-1";
    /// <summary>The bucket to upload to.</summary>
    public string Bucket { get; set; } = "";
    /// <summary>A folder inside the bucket.</summary>
    public string Prefix { get; set; } = "";
    /// <summary>The access key.</summary>
    public string AccessKey { get; set; } = "";
    /// <summary>The secret key.</summary>
    public string SecretKey { get; set; } = "";
}

/// <summary>Days of the week and a local time.</summary>
public sealed class BackupSchedule
{
    /// <summary>Run automatically.</summary>
    public bool Enabled { get; set; }
    /// <summary>Days on which to run.</summary>
    [global::System.Text.Json.Serialization.JsonConverter(typeof(DayListConverter))]
    public List<DayOfWeek> Days { get; set; } = [];
    /// <summary>Server local time, HH:mm.</summary>
    public string Time { get; set; } = "02:00";
}

/// <summary>Writes days of the week as their names.</summary>
public sealed class DayListConverter : global::System.Text.Json.Serialization.JsonConverter<List<DayOfWeek>>
{
    /// <inheritdoc/>
    public override List<DayOfWeek> Read(ref global::System.Text.Json.Utf8JsonReader reader, Type type,
        global::System.Text.Json.JsonSerializerOptions options) =>
        global::System.Text.Json.JsonSerializer.Deserialize<List<string>>(ref reader)!
            .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) && Enum.IsDefined(day)
                ? day : throw new global::System.Text.Json.JsonException($"Not a day of the week: {d}")).ToList();

    /// <inheritdoc/>
    public override void Write(global::System.Text.Json.Utf8JsonWriter writer, List<DayOfWeek> value,
        global::System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var day in value) writer.WriteStringValue(day.ToString());
        writer.WriteEndArray();
    }
}
