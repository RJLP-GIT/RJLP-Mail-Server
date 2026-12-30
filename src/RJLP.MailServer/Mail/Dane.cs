using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RJLP.MailServer.Mail;

/// <summary>
/// DANE for SMTP (RFC 7672): a domain publishes in signed DNS which certificate its mail server has, and mail is
/// then only handed to a server showing it.
/// </summary>
public static class Dane
{
    /// <summary>A record this server can act on: usage 2 (an authority) or 3 (the certificate itself).</summary>
    public static bool Usable(byte[] r) => r.Length > 3 && r[0] is 2 or 3 && r[1] is 0 or 1 && r[2] is 0 or 1 or 2;

    private static bool Matches(byte[] record, X509Certificate2 certificate)
    {
        var data = record[1] == 0 ? certificate.RawData : certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var expected = record[2] switch { 1 => SHA256.HashData(data), 2 => SHA512.HashData(data), _ => data };
        return record.AsSpan(3).SequenceEqual(expected);
    }

    /// <summary>Whether the server's certificate is one the records allow.</summary>
    public static bool Allows(IReadOnlyList<byte[]> records, X509Certificate2 leaf, IReadOnlyList<X509Certificate2> sent,
        SslPolicyErrors errors)
    {
        foreach (var record in records.Where(Usable))
        {
            // The certificate itself: its name and dates are not looked at, as the record vouches for it.
            if (record[0] == 3)
            {
                if (Matches(record, leaf)) return true;
                continue;
            }
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) continue;
            foreach (var authority in sent.Where(c => Matches(record, c)))
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(authority);
                chain.ChainPolicy.ExtraStore.AddRange(sent.ToArray());
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                if (chain.Build(leaf)) return true;
            }
        }
        return false;
    }
}
