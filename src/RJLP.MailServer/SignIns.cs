using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer;

/// <summary>Records where people sign in from, and tells them when it is somewhere new.</summary>
public sealed class SignInLog(MailStore store, ServerOptions options, IServiceProvider services, ILogger<SignInLog> log)
{
    // Phones send their password with every request; once in a while is often enough to note it.
    private readonly ConcurrentDictionary<(string, string, string), DateTime> _noted = new();

    /// <summary>The name administrators are recorded under, apart from mailboxes.</summary>
    public static string Admin(string name) => "admin:" + name.Trim().ToLowerInvariant();

    /// <summary>The neighbourhood of an address: the same home or office usually stays within it.</summary>
    public static string Network(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        var keep = address.AddressFamily == AddressFamily.InterNetwork ? 3 : 6;
        Array.Clear(bytes, keep, bytes.Length - keep);
        return new IPAddress(bytes).ToString();
    }

    /// <summary>Notes a successful sign-in.</summary>
    /// <param name="who">A mailbox address, or <see cref="Admin"/> of an administrator.</param>
    /// <param name="address">Where from.</param>
    /// <param name="program">What was used.</param>
    /// <param name="web">A sign-in to web pages, where a new place is worth telling about.</param>
    public void Record(string who, IPAddress address, string program, bool web)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var key = (who, address.ToString(), program);
        if (!web && _noted.TryGetValue(key, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(10)) return;
        if (_noted.Count > 10_000) _noted.Clear();
        _noted[key] = DateTime.UtcNow;
        var unfamiliar = store.AddSignIn(who, address.ToString(), Network(address), program);
        if (!unfamiliar) return;
        log.LogWarning("New sign-in for {Who} from {Address} with {Program}", who, address, program);
        var wanted = options.Security.SignInAlerts;
        if (wanted == "off" || wanted != "all" && !web) return;
        Tell(who, address, program);
    }

    private void Tell(string who, IPAddress address, string program)
    {
        var alerts = services.GetRequiredService<AlertService>();
        var administrator = who.StartsWith("admin:", StringComparison.Ordinal);
        var name = administrator ? $"the administrator {who["admin:".Length..]}" : who;
        var text = $"{(administrator ? "Administrator " + who["admin:".Length..] : who)} signed in with {program} from " +
                   $"{address}, a place not seen before, at {store.LocalTime(administrator ? 0 : store.FindUser(who)?.Id ?? 0, DateTime.UtcNow)}.";
        try
        {
            if (!administrator)
                alerts.Send(who, "New sign-in to your mailbox",
                    text + "\r\n\r\nIf this was you, there is nothing to do. If not, change your password now and tell your administrator.");
            alerts.Raise(new Alert($"signin.{who}.{Network(address)}", $"New sign-in by {name}", text));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or MimeKit.ParseException or SqliteException)
        {
            log.LogError("Could not send the notice of a new sign-in by {Who}: {Error}", who, ex.Message);
        }
    }
}
