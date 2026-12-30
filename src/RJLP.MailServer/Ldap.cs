using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RJLP.MailServer;

/// <summary>
/// Checks a password against Active Directory or another LDAP server with a simple bind (RFC 4511), which is
/// all sign-in needs; no directory library is required on Windows or Linux.
/// </summary>
public static class Ldap
{
    /// <summary>The name to bind as, from the configured template.</summary>
    public static string BindName(string template, string email)
    {
        var at = email.IndexOf('@');
        var (user, domain) = (email[..at], email[(at + 1)..]);
        // Inside a distinguished name the values must not be able to add parts of their own.
        if (template.Contains('=')) (email, user, domain) = (Escape(email), Escape(user), Escape(domain));
        return template.Replace("{email}", email).Replace("{user}", user).Replace("{domain}", domain);
    }

    private static string Escape(string value)
    {
        var result = new StringBuilder();
        foreach (var c in value)
        {
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' or '#') result.Append('\\');
            result.Append(c);
        }
        return result.ToString();
    }

    private static byte[] Element(byte tag, params byte[][] parts)
    {
        var content = parts.SelectMany(p => p).ToArray();
        byte[] length = content.Length < 128 ? [(byte)content.Length]
            : content.Length < 256 ? [0x81, (byte)content.Length] : [0x82, (byte)(content.Length >> 8), (byte)content.Length];
        return [tag, .. length, .. content];
    }

    /// <summary>True only if the server accepts the name and password. Any failure is a refusal.</summary>
    public static bool Check(LdapOptions options, string email, string password, ILogger? log = null)
    {
        // A bind with an empty password "succeeds" as anonymous, so it must never be sent.
        if (!options.Enabled || options.Server.Length == 0 || password.Length is 0 or > 1024) return false;
        try
        {
            using var tcp = new TcpClient { ReceiveTimeout = 8000, SendTimeout = 8000 };
            if (!tcp.ConnectAsync(options.Server, options.Port).Wait(TimeSpan.FromSeconds(8))) return false;
            Stream stream = tcp.GetStream();
            if (options.Tls)
            {
                var tls = new SslStream(stream, false, (_, certificate, _, errors) =>
                    errors == SslPolicyErrors.None || Pinned(options, certificate));
                tls.AuthenticateAsClient(options.Server);
                stream = tls;
            }
            var request = Element(0x30, Element(0x02, [1]), Element(0x60, Element(0x02, [3]),
                Element(0x04, Encoding.UTF8.GetBytes(BindName(options.BindName, email))),
                Element(0x80, Encoding.UTF8.GetBytes(password))));
            stream.Write(request);
            stream.Flush();
            return ResultCode(stream) == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or AggregateException or EndOfStreamException
                                       or System.Security.Authentication.AuthenticationException)
        {
            log?.LogWarning("Directory sign-in could not be checked: {Error}", ex.Message);
            return false;
        }
    }

    // A directory with its own certificate authority: trust exactly the certificate named in the settings.
    private static bool Pinned(LdapOptions options, X509Certificate? certificate) =>
        options.CertificateFile.Length > 0 && certificate is not null && File.Exists(options.CertificateFile) &&
        X509CertificateLoader.LoadCertificateFromFile(options.CertificateFile).GetRawCertData().AsSpan()
            .SequenceEqual(certificate.GetRawCertData());

    private static int ResultCode(Stream stream)
    {
        (byte Tag, int Length) Header()
        {
            var tag = stream.ReadByte();
            var length = stream.ReadByte();
            if (tag < 0 || length < 0) throw new EndOfStreamException();
            if ((length & 0x80) == 0) return ((byte)tag, length);
            var count = length & 0x7F;
            if (count is 0 or > 3) throw new IOException("Unexpected reply.");
            length = 0;
            for (var i = 0; i < count; i++) length = length << 8 | stream.ReadByte();
            return ((byte)tag, length);
        }
        void Skip(int n) => stream.ReadExactly(new byte[n]);

        if (Header().Tag != 0x30) return -1;
        var id = Header();
        Skip(id.Length);
        if (Header().Tag != 0x61) return -1; // BindResponse
        var code = Header();
        return code is { Tag: 0x0A, Length: 1 } ? stream.ReadByte() : -1;
    }
}
