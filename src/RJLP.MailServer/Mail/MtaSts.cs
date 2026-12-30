using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer.Mail;

/// <summary>
/// MTA-STS: a policy, published over HTTPS and announced in DNS, that asks other servers to deliver here only
/// over TLS with a certificate they can verify.
/// </summary>
public static class MtaSts
{
    /// <summary>Where senders look for the policy.</summary>
    public const string Path = "/.well-known/mta-sts.txt";

    /// <summary>The policy in effect, or null if none is published.</summary>
    public static string? Policy(ServerOptions options) => options.Smtp.MtaSts is "testing" or "enforce"
        ? $"version: STSv1\r\nmode: {options.Smtp.MtaSts}\r\nmx: {options.Hostname}\r\nmax_age: {(options.Smtp.MtaSts == "enforce" ? 604800 : 86400)}\r\n"
        : null;

    /// <summary>Changes whenever the policy does, which is how senders know to fetch it again.</summary>
    public static string Id(string policy) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(policy)))[..20];
}
