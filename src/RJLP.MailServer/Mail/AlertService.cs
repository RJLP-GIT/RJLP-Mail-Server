using System.Text.Json;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Storage;
using MimeKit;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Mail;

/// <summary>Who is told about problems, and when a condition counts as one.</summary>
public sealed record AlertSettings(bool Enabled, string To, int CertificateDays, int DiskFreeMb, int QueueMinutes)
{
    /// <summary>What applies until an administrator saves something else.</summary>
    public static AlertSettings Default => new(false, "", 14, 1024, 60);
}

/// <summary>A condition worth telling an administrator about.</summary>
public sealed record Alert(string Key, string Subject, string Text);

/// <summary>Watches for problems and sends mail about them, at most once a day for each.</summary>
public sealed class AlertService(MailStore store, ServerOptions options, Delivery delivery, Antivirus antivirus, CertificateProvider certificates,
    BackupService backups, ClockCheck clock, VulnerabilityService vulnerabilities, ILogger<AlertService> log) : BackgroundService
{
    /// <summary>The saved settings.</summary>
    public AlertSettings Settings => store.GetMeta("alerts") is { } json
        ? JsonSerializer.Deserialize<AlertSettings>(json) ?? AlertSettings.Default : AlertSettings.Default;

    /// <summary>Saves settings; they apply at once.</summary>
    public void Save(AlertSettings settings) => store.SetMeta("alerts", JsonSerializer.Serialize(settings));

    /// <summary>What is wrong now.</summary>
    public List<Alert> Current()
    {
        var settings = Settings;
        var found = new List<Alert>();

        var expires = certificates.Leaf.NotAfter.ToUniversalTime();
        if (settings.CertificateDays > 0 && expires < DateTime.UtcNow.AddDays(settings.CertificateDays))
            found.Add(new Alert("certificate", "The server certificate is about to expire",
                $"It expires on {store.LocalTime(0, expires)}. Phones and mail programs stop connecting after that."));

        if (backups.LastResult is { Ok: false } failed)
            found.Add(new Alert("backup", "A backup failed", $"{store.LocalTime(0, failed.Time)}: {failed.Message}"));

        if (settings.DiskFreeMb > 0 && FreeMegabytes() is { } free && free < settings.DiskFreeMb)
            found.Add(new Alert("disk", "The server is running out of disk space",
                $"{free} MB are free where mail is stored. Mail cannot be received once it is full."));

        if (settings.QueueMinutes > 0 && store.OldestQueued() is { } oldest && oldest < DateTime.UtcNow.AddMinutes(-settings.QueueMinutes))
            found.Add(new Alert("queue", "Mail is stuck in the outgoing queue",
                $"A message has been waiting since {store.LocalTime(0, oldest)}. See Mail queue in the administration pages."));
        if (options.Antivirus.Enabled && antivirus.Version() is null)
            found.Add(new Alert("antivirus", "The virus scanner cannot be reached",
                $"clamd at {options.Antivirus.Host}:{options.Antivirus.Port} does not answer. " + (options.Antivirus.AcceptUnscanned
                    ? "Mail is being accepted without a virus check." : "Mail is being turned away until it does.")));
        if (clock.Problem is { } wrong) found.Add(new Alert("clock", "The server's clock is wrong", wrong));
        if (vulnerabilities.Warning() is { Count: > 0 } affected)
            found.Add(new Alert("vulnerabilities", "Software in use has known vulnerabilities",
                string.Join(", ", affected.Select(c => $"{c.Name} {c.Version}")) + ". See Server, Vulnerabilities in the administration pages."));
        return found;
    }

    private long? FreeMegabytes()
    {
        try { return new DriveInfo(Path.GetFullPath(options.DataDirectory)).AvailableFreeSpace / (1024 * 1024); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Sends an alert if alerts are on and this one has not gone out today.</summary>
    public bool Raise(Alert alert)
    {
        var settings = Settings;
        if (!settings.Enabled || settings.To.Length == 0) return false;
        var key = "alert.sent." + alert.Key;
        if (store.GetMeta(key) is { } last && long.TryParse(last, out var ticks) && DateTime.UtcNow.Ticks - ticks < TimeSpan.TicksPerDay)
            return false;
        store.SetMeta(key, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Send(settings.To, alert.Subject, alert.Text);
        return true;
    }

    /// <summary>Sends a message from the server itself.</summary>
    public void Send(string to, string subject, string text)
    {
        var domain = options.Domains.Count > 0 ? options.Domains[0] : options.Hostname;
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{domain}"));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = $"[{options.Hostname}] {subject}";
        message.Body = new TextPart("plain") { Text = text + "\r\n" };
        using var ms = new MemoryStream();
        message.WriteCrlf(ms);
        delivery.Route($"postmaster@{domain}", [to], ms.ToArray(), fromServer: true);
        log.LogWarning("Alert sent to {To}: {Subject}", to, subject);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                try
                {
                    store.PruneTrace();
                    foreach (var alert in Current()) Raise(alert);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Checking for alerts failed"); }
        }
        catch (OperationCanceledException) { }
    }
}
