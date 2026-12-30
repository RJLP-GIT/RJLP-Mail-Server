using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Storage;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer;

/// <summary>Figures for monitoring tools, in the Prometheus text format, behind a token.</summary>
internal static class MetricsSite
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/metrics", (HttpContext http, ServerOptions options, MailStore store, CertificateProvider certificates) =>
        {
            var token = options.Monitoring.Token;
            if (token.Length == 0) return Results.NotFound();
            var given = http.Request.Headers.Authorization.ToString();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes("Bearer " + token)))
                return Results.StatusCode(StatusCodes.Status401Unauthorized);

            var text = new StringBuilder();
            void Gauge(string name, string help, double value) => text.Append(CultureInfo.InvariantCulture,
                $"# HELP activesync_{name} {help}\n# TYPE activesync_{name} gauge\nactivesync_{name} {value}\n");
            var users = store.Users();
            var devices = users.SelectMany(u => store.Devices(u.Id)).ToList();
            var oldest = store.OldestQueued();
            Gauge("mailboxes", "Mailboxes.", users.Count);
            Gauge("devices", "Phones and other ActiveSync devices.", devices.Count);
            Gauge("devices_waiting", "Devices waiting to be allowed.", devices.Count(d => !d.Approved));
            Gauge("queue_messages", "Messages waiting to be sent.", store.QueueSummary().Count);
            Gauge("queue_oldest_seconds", "Age of the oldest waiting message.",
                oldest is { } since ? Math.Max(0, Math.Round((DateTime.UtcNow - since).TotalSeconds)) : 0);
            Gauge("disk_free_bytes", "Free space where the data is.",
                new DriveInfo(Path.GetFullPath(options.DataDirectory)).AvailableFreeSpace);
            Gauge("certificate_days_left", "Days until the certificate expires.",
                Math.Floor((certificates.Leaf.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays));
            return Results.Text(text.ToString(), "text/plain; version=0.0.4; charset=utf-8");
        });
    }
}
