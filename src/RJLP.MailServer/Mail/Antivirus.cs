using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace RJLP.MailServer.Mail;

/// <summary>A message was not accepted; the text is for the person who sent it.</summary>
public class MailRefusedException(string message) : ArgumentException(message);

/// <summary>The virus scanner recognised something in a message.</summary>
public sealed class VirusFoundException(string virus) : MailRefusedException($"The message was not sent: a virus was found ({virus}).")
{
    /// <summary>The scanner's name for what it found.</summary>
    public string Virus { get; } = virus;
}

/// <summary>A message could not be checked for viruses, and unchecked mail is not accepted.</summary>
public sealed class NotScannedException(bool tooLarge) : MailRefusedException(tooLarge
    ? "The message is too large to be checked for viruses."
    : "The virus scanner is not available. Try again later.")
{
    /// <summary>True if trying again cannot help.</summary>
    public bool TooLarge { get; } = tooLarge;
}

/// <summary>What the scanner said about some bytes.</summary>
public enum ScanOutcome { Clean, Found, TooLarge, Unavailable }

/// <summary>The outcome, and the virus name or what went wrong.</summary>
public sealed record ScanResult(ScanOutcome Outcome, string Detail = "");

/// <summary>
/// Asks a ClamAV daemon (clamd) over TCP to check messages. The whole message is streamed to it, and clamd
/// takes the MIME parts and archives apart itself.
/// </summary>
public sealed class Antivirus(ServerOptions options)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Whether messages are checked.</summary>
    public bool Enabled => options.Antivirus.Enabled;

    /// <summary>Checks some bytes.</summary>
    public ScanResult Scan(byte[] data) => Scan(new MemoryStream(data, writable: false));

    /// <summary>Checks a file without holding all of it in memory.</summary>
    public ScanResult Scan(Stream data)
    {
        try
        {
            using var client = Connect();
            var stream = client.GetStream();
            stream.Write("zINSTREAM\0"u8);
            var length = new byte[4];
            try
            {
                var chunk = new byte[65536];
                int size;
                while ((size = data.Read(chunk)) > 0)
                {
                    BinaryPrimitives.WriteInt32BigEndian(length, size);
                    stream.Write(length);
                    stream.Write(chunk, 0, size);
                }
                stream.Write(new byte[4]);
            }
            // clamd says why and hangs up when the stream is over its limit; the answer is still there to read.
            catch (IOException) { }
            var reply = Read(stream);
            if (reply.Contains("size limit exceeded", StringComparison.OrdinalIgnoreCase)) return new ScanResult(ScanOutcome.TooLarge);
            if (reply.EndsWith(" FOUND", StringComparison.Ordinal))
                return new ScanResult(ScanOutcome.Found, reply[(reply.IndexOf(':') + 1)..^6].Trim());
            return reply.EndsWith(" OK", StringComparison.Ordinal) ? new ScanResult(ScanOutcome.Clean)
                : new ScanResult(ScanOutcome.Unavailable, reply.Length > 0 ? reply : "no answer");
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
        {
            return new ScanResult(ScanOutcome.Unavailable, ex.Message);
        }
    }

    /// <summary>The scanner's version and signature date, or null if it cannot be reached.</summary>
    public string? Version() => Command("VERSION");

    /// <summary>Sends one of clamd's commands and returns its answer, or null if there is none.</summary>
    public string? Command(string command)
    {
        try
        {
            using var client = Connect();
            client.GetStream().Write(Encoding.ASCII.GetBytes($"z{command}\0"));
            return Read(client.GetStream(), 65536) is { Length: > 0 } answer ? answer : null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException) { return null; }
    }

    private TcpClient Connect()
    {
        var client = new TcpClient { SendTimeout = (int)Patience.TotalMilliseconds, ReceiveTimeout = (int)Patience.TotalMilliseconds };
        try
        {
            if (!client.ConnectAsync(options.Antivirus.Host, options.Antivirus.Port).Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The virus scanner did not answer.");
            return client;
        }
        catch (AggregateException ex) when (ex.InnerException is SocketException inner) { client.Dispose(); throw inner; }
        catch { client.Dispose(); throw; }
    }

    // One reply, ended by a zero byte.
    private static string Read(Stream stream, int most = 4096)
    {
        var reply = new MemoryStream();
        for (int b; (b = stream.ReadByte()) > 0 && reply.Length < most;) reply.WriteByte((byte)b);
        return Encoding.UTF8.GetString(reply.ToArray()).Trim();
    }

    /// <summary>
    /// The harmless test file every scanner reports. It is put together here so that this program and its source
    /// are not themselves reported.
    /// </summary>
    public static byte[] TestFile() => Encoding.ASCII.GetBytes(string.Concat(
        new[] { @"X5O!P%@AP[4\PZX54(P^)7CC)7}$", "EICAR-STANDARD-", "ANTIVIRUS-TEST-FILE!$H+H*" }));
}
