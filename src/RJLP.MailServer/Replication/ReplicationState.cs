using System.Security.Cryptography;
using System.Text.Json;

namespace RJLP.MailServer.Replication;

/// <summary>
/// What this computer is in a pair of servers. Kept in replication.json in the data folder, which is never copied
/// to the other server, so that each keeps its own.
/// </summary>
public sealed class ReplicationState
{
    /// <summary>"" when there is no second server, "primary" or "standby".</summary>
    public string Role { get; set; } = "";
    /// <summary>Counts takeovers, so that a server which was replaced can tell.</summary>
    public int Epoch { get; set; } = 1;
    /// <summary>The shared secret of the pair.</summary>
    public string Token { get; set; } = "";
    /// <summary>The standby's port.</summary>
    public int Port { get; set; } = 8460;

    // The main server's side.
    /// <summary>The standby's name or address.</summary>
    public string Address { get; set; } = "";
    /// <summary>SHA-256 of the standby's certificate; no other is accepted.</summary>
    public string Fingerprint { get; set; } = "";
    /// <summary>Set once the standby has had a complete copy. From then on mail waits for it.</summary>
    public bool EverInSync { get; set; }
    /// <summary>The administrator chose to carry on without the standby until it is back.</summary>
    public bool Alone { get; set; }
    /// <summary>The standby has taken over: this server must not accept or send mail.</summary>
    public bool Replaced { get; set; }

    // The standby's side.
    /// <summary>Hash of the password that allows taking over.</summary>
    public string Password { get; set; } = "";
    /// <summary>Databases of which a complete copy is held.</summary>
    public List<string> Complete { get; set; } = [];
    /// <summary>When the main server last confirmed everything was copied.</summary>
    public DateTime? LastSync { get; set; }
    /// <summary>This server took over from another, and still tells that one so.</summary>
    public bool TookOver { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Where the state of a server with these settings is kept.</summary>
    public static string FileOf(ServerOptions options) => Path.Combine(options.DataDirectory, "replication.json");

    /// <summary>The state, which is empty if there is no second server.</summary>
    public static ReplicationState Load(ServerOptions options) => File.Exists(FileOf(options))
        ? JsonSerializer.Deserialize<ReplicationState>(File.ReadAllText(FileOf(options)), Json)! : new ReplicationState();

    /// <summary>Writes the state.</summary>
    public void Save(ServerOptions options) => PrivateFile.Write(FileOf(options), JsonSerializer.SerializeToUtf8Bytes(this, Json));

    /// <summary>What is typed into the main server to join it to a standby.</summary>
    public string PairingCode(string fingerprint) => $"{Port}.{Token}.{fingerprint}";

    /// <summary>The parts of a pairing code.</summary>
    public static (int Port, string Token, string Fingerprint) ReadCode(string code)
    {
        var parts = new string(code.Where(c => !char.IsWhiteSpace(c)).ToArray()).Split('.');
        return parts.Length == 3 && int.TryParse(parts[0], out var port) && port is > 0 and < 65536 && parts[1].Length >= 32 && parts[2].Length == 64
            ? (port, parts[1], parts[2].ToUpperInvariant())
            : throw new ArgumentException("That is not a pairing code. Copy the whole of it from the standby server.");
    }

    /// <summary>A new shared secret.</summary>
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
