using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;
using QRCoder;
using MailStore = RJLP.MailServer.Storage.MailStore;

namespace RJLP.MailServer.Admin;

/// <summary>Where to send a mailbox's setup instructions.</summary>
public sealed record SetupMail(string? To);

/// <summary>The setup sheet of a mailbox: its settings and a QR code for its phone.</summary>
public static partial class AdminApi
{
    private static void MapSetup(RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:long}/setup", (long id, MailStore store, ServerOptions options) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var url = $"{DeviceSetup.BaseUrl(options)}/setup?email={Uri.EscapeDataString(user.Email)}";
            using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            return Results.Json(new
            {
                user.Email, user.DisplayName, url, qr = "data:image/png;base64," + Convert.ToBase64String(png.GetGraphic(5)),
                server = new Uri(DeviceSetup.BaseUrl(options)).Authority, host = options.Hostname,
                imapPort = options.Imap.TlsPort > 0 ? options.Imap.TlsPort : 0,
                smtpPort = options.Smtp.SubmissionPort > 0 ? options.Smtp.SubmissionPort : 0,
                webmail = options.Webmail.Enabled ? DeviceSetup.BaseUrl(options) + "/mail" : null,
                // A profile can only be made for an address in a mail domain of this server.
                iphone = DeviceSetup.Address(options, user.Email) is not null,
                activeSync = user.Allows(Protocol.ActiveSync)
            });
        });

        api.MapPost("/users/{id:long}/setup/send", (long id, SetupMail mail, HttpContext http, MailStore store, ServerOptions options,
            Delivery delivery) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            var to = mail.To?.Trim() ?? "";
            if (!MailboxAddress.TryParse(to, out var recipient) || !to.Contains('@')) return Fail("Enter a valid address.");
            var domain = options.Domains.FirstOrDefault() ?? options.Hostname;
            using var message = new MimeMessage();
            message.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{domain}"));
            message.To.Add(recipient);
            message.Subject = $"Set up {user.Email} on your phone";
            message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(domain);
            message.Body = new TextPart("plain")
            {
                Text = $"Open this address on your phone for the steps to add {user.Email}:\r\n\r\n" +
                       $"{DeviceSetup.BaseUrl(options)}/setup?email={Uri.EscapeDataString(user.Email)}\r\n\r\n" +
                       "Your password is not in this message. Whoever set up your mailbox will tell you it.\r\n"
            };
            using var ms = new MemoryStream();
            message.WriteCrlf(ms);
            delivery.Route($"postmaster@{domain}", [recipient.Address], ms.ToArray(), fromServer: true);
            Audit(http, $"sent setup instructions for {user.Email} to {recipient.Address}");
            return Results.Json(Done);
        });
    }
}
