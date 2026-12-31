using System.Buffers.Binary;
using System.Net.Sockets;

namespace RJLP.MailServer;

/// <summary>The last comparison of this computer's clock with a time server.</summary>
/// <param name="Time">When it was made, by this computer's clock.</param>
/// <param name="Server">The time server asked.</param>
/// <param name="OffsetSeconds">What has to be added to this clock to be right; null when there was no answer.</param>
/// <param name="Error">Why there was no answer.</param>
public sealed record ClockResult(DateTime Time, string Server, double? OffsetSeconds, string? Error);

/// <summary>
/// Compares the clock with a time server (SNTP) when the server starts and every hour after. A clock that is out
/// makes authenticator codes fail, and puts wrong times on mail and appointments. Nothing is changed: the clock
/// belongs to the operating system.
/// </summary>
public sealed class ClockCheck(ServerOptions options, ILogger<ClockCheck> log) : BackgroundService
{
    /// <summary>How far out the clock may be before it is a problem: one step of an authenticator code.</summary>
    public const int AllowedSeconds = 30;

    private static readonly DateTime NtpEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The last comparison, if one has been made.</summary>
    public ClockResult? Last { get; private set; }

    /// <summary>What to tell an administrator, or null when the clock is right or could not be compared.</summary>
    public string? Problem => Last is { OffsetSeconds: { } offset } last && Math.Abs(offset) > AllowedSeconds
        ? $"The server's clock is {Math.Abs(offset):0} seconds {(offset > 0 ? "behind" : "ahead of")} {last.Server}. " +
          "Authenticator codes fail and mail carries the wrong time until it is corrected."
        : null;

    /// <summary>Asks the time server now. Returns null when checking is switched off.</summary>
    public async Task<ClockResult?> CheckAsync(CancellationToken ct)
    {
        var server = options.Time.Server.Trim();
        if (server.Length == 0) return Last = null;
        try
        {
            return Last = new ClockResult(DateTime.UtcNow, server, (await OffsetAsync(server, ct)).TotalSeconds, null);
        }
        catch (Exception ex) when (ex is SocketException or InvalidDataException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            var error = ex is OperationCanceledException ? "It did not answer." : ex.Message;
            return Last = new ClockResult(DateTime.UtcNow, server, null, error);
        }
    }

    // "server" is a name or address, with ":port" when it is not the usual 123.
    private static async Task<TimeSpan> OffsetAsync(string server, CancellationToken ct)
    {
        var parts = server.Split(':');
        var (host, port) = parts.Length == 2 && int.TryParse(parts[1], out var given) ? (parts[0], given) : (server, 123);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        using var udp = new UdpClient();
        udp.Connect(host, port);

        var request = new byte[48];
        request[0] = 0x23; // version 4, client
        var sent = DateTime.UtcNow;
        Write(request.AsSpan(40), sent);
        await udp.SendAsync(request, limit.Token);
        var answer = (await udp.ReceiveAsync(limit.Token)).Buffer;
        var received = DateTime.UtcNow;

        // It must be a server's answer to this very question, from a server that knows the time.
        if (answer.Length < 48 || (answer[0] & 7) != 4 || answer[1] is 0 or > 15 || !answer.AsSpan(24, 8).SequenceEqual(request.AsSpan(40, 8)))
            throw new InvalidDataException("It did not give a usable answer.");
        return ((Read(answer.AsSpan(32)) - sent) + (Read(answer.AsSpan(40)) - received)) / 2;
    }

    private static void Write(Span<byte> to, DateTime time)
    {
        var ticks = (time - NtpEpoch).Ticks;
        BinaryPrimitives.WriteUInt32BigEndian(to, unchecked((uint)(ticks / TimeSpan.TicksPerSecond)));
        BinaryPrimitives.WriteUInt32BigEndian(to[4..], (uint)((ticks % TimeSpan.TicksPerSecond << 32) / TimeSpan.TicksPerSecond));
    }

    private static DateTime Read(ReadOnlySpan<byte> from)
    {
        long seconds = BinaryPrimitives.ReadUInt32BigEndian(from);
        if (seconds < 0x80000000L) seconds += 0x100000000L; // the count starts again in 2036
        var fraction = (long)BinaryPrimitives.ReadUInt32BigEndian(from[4..]);
        return NtpEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + (fraction * TimeSpan.TicksPerSecond >> 32));
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            do
            {
                await CheckAsync(stoppingToken);
                if (Problem is { } problem) log.LogWarning("{Problem}", problem);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }
}
