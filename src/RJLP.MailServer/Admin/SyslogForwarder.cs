using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace RJLP.MailServer.Admin;

/// <summary>
/// Sends what the log records to a syslog collector (RFC 5424), over UDP, TCP or TLS. Sending never holds up the
/// server: lines wait in a queue of limited length, and the oldest are dropped when the collector cannot keep up.
/// </summary>
public sealed class SyslogForwarder : IDisposable
{
    private const int Waiting = 5000, MaxDatagram = 2048;
    private readonly Channel<LogBuffer.Entry> _queue = Channel.CreateBounded<LogBuffer.Entry>(
        new BoundedChannelOptions(Waiting) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private volatile SyslogOptions _options = new();
    private string _hostname = "-";
    private Task? _sending;

    /// <summary>Why the last line could not be sent, or empty.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>When a line was last sent.</summary>
    public DateTime? LastSent { get; private set; }

    /// <summary>Takes up new settings. An empty host sends nothing.</summary>
    public void Configure(SyslogOptions options, string hostname)
    {
        _options = new SyslogOptions { Host = options.Host.Trim(), Port = options.Port, Transport = options.Transport };
        _hostname = hostname.Length > 0 ? hostname : "-";
        Problem = "";
        if (_options.Host.Length > 0) _sending ??= Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>Takes a line to send.</summary>
    public void Send(LogBuffer.Entry entry)
    {
        if (_options.Host.Length > 0) _queue.Writer.TryWrite(entry);
    }

    /// <summary>One line as RFC 5424 writes it.</summary>
    internal static string Format(LogBuffer.Entry entry, string hostname)
    {
        var severity = entry.Level switch { "Error" or "Critical" => 3, "Warning" => 4, "Information" => 6, _ => 7 };
        var text = entry.Mailbox is null ? entry.Message : $"[{entry.Mailbox}] {entry.Message}";
        return string.Create(CultureInfo.InvariantCulture,
            $"<{16 * 8 + severity}>1 {entry.Time:yyyy-MM-ddTHH:mm:ss.fffZ} {hostname} rjlp-mail {Environment.ProcessId} {entry.Source} - {text}");
    }

    private async Task RunAsync(CancellationToken stop)
    {
        Socket? udp = null;
        TcpClient? tcp = null;
        Stream? stream = null;
        var connected = "";
        try
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync(stop))
            {
                var to = _options;
                if (to.Host.Length == 0) continue;
                try
                {
                    var target = $"{to.Transport}:{to.Host}:{to.Port}";
                    if (target != connected)
                    {
                        udp?.Dispose();
                        stream?.Dispose();
                        tcp?.Dispose();
                        (udp, tcp, stream, connected) = (null, null, null, "");
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        limit.CancelAfter(TimeSpan.FromSeconds(10));
                        if (to.Transport == "udp")
                        {
                            udp = new Socket(SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                            await udp.ConnectAsync(to.Host, to.Port, limit.Token);
                        }
                        else
                        {
                            tcp = new TcpClient();
                            await tcp.ConnectAsync(to.Host, to.Port, limit.Token);
                            stream = tcp.GetStream();
                            if (to.Transport == "tls")
                            {
                                var secure = new SslStream(stream);
                                stream = secure;
                                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = to.Host }, limit.Token);
                            }
                        }
                        connected = target;
                    }
                    var line = Encoding.UTF8.GetBytes(Format(entry, _hostname));
                    if (udp is not null) await udp.SendAsync(line.AsMemory(0, Math.Min(line.Length, MaxDatagram)), stop);
                    else
                    {
                        // Each line is preceded by its length (RFC 6587), so that none can pretend to be two.
                        await stream!.WriteAsync(Encoding.ASCII.GetBytes($"{line.Length} "), stop);
                        await stream.WriteAsync(line, stop);
                        await stream.FlushAsync(stop);
                    }
                    LastSent = DateTime.UtcNow;
                    Problem = "";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    // Not logged: a line about failing to send lines would only join the queue.
                    Problem = ex.Message;
                    connected = "";
                    await Task.Delay(TimeSpan.FromSeconds(5), stop);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            udp?.Dispose();
            stream?.Dispose();
            tcp?.Dispose();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _stop.Cancel();
}
