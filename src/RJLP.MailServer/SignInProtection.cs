using System.Collections.Concurrent;
using System.Net;

namespace RJLP.MailServer;

/// <summary>The choices of "Stay logged in for" on the sign-in pages.</summary>
public static class StaySignedIn
{
    /// <summary>The lengths offered, in minutes: 30 minutes to 30 days.</summary>
    public static readonly int[] Choices = [30, 60, 240, 480, 1440, 10080, 20160, 43200];

    /// <summary>
    /// How long a sign-in is to be kept from now, or null for the usual one, which ends after 30 minutes without
    /// use. Anything that is not one of the choices counts as the usual one.
    /// </summary>
    public static TimeSpan? Length(int? minutes) =>
        minutes is { } m && m > Choices[0] && Choices.Contains(m) ? TimeSpan.FromMinutes(m) : null;

    /// <summary>A chosen length held to the server's longest; null again if that leaves only the usual sign-in.</summary>
    public static TimeSpan? Capped(TimeSpan? chosen, int maxMinutes) => chosen is not { } length ? null
        : maxMinutes <= Choices[0] ? null : length.TotalMinutes > maxMinutes ? TimeSpan.FromMinutes(maxMinutes) : length;
}

/// <summary>Limits how fast one address may try the sign-in calls, whether or not what it sends is right.</summary>
public sealed class SignInThrottle(int perMinute)
{
    private readonly ConcurrentDictionary<IPAddress, (long Minute, int Count)> _tries = new();

    /// <summary>Counts a try; false once there have been too many this minute. This computer is not limited.</summary>
    public bool Allow(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var minute = Environment.TickCount64 / 60_000;
        if (_tries.Count > 50_000) _tries.Clear();
        return _tries.AddOrUpdate(address, (minute, 1), (_, t) => t.Minute == minute ? (minute, t.Count + 1) : (minute, 1)).Count <= perMinute;
    }
}
