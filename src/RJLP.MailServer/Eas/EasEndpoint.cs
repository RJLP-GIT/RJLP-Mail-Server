using RJLP.MailServer.Mail;
using System.Net;
using System.Text;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>The /Microsoft-Server-ActiveSync endpoint: authentication, provisioning checks and dispatch.</summary>
public sealed class EasEndpoint(
    ServerOptions options, MailStore store, Authenticator auth, SyncHandler sync, FolderHandler folders,
    ItemHandler items, ComposeHandler compose, PingHandler ping, ProvisionHandler provision, CollaborationHandler collaboration,
    ILogger<EasEndpoint> log)
{
    /// <summary>Protocol versions offered to devices.</summary>
    public string Versions => options.Eas.Version16 ? "12.1,14.0,14.1,16.0,16.1" : "12.1,14.0,14.1";
    private string ServerVersion => options.Eas.Version16 ? "16.1" : "14.1";
    /// <summary>Commands offered to devices; must match the dispatcher below.</summary>
    public const string Commands =
        "Sync,SendMail,SmartForward,SmartReply,GetAttachment,FolderSync,FolderCreate,FolderDelete,FolderUpdate," +
        "MoveItems,GetItemEstimate,Search,Settings,Ping,ItemOperations,Provision,MeetingResponse,ResolveRecipients," +
        "ValidateCert,Find";
    private const int NeedsProvisioning = 449;

    /// <summary>Returns the signed-in user, or writes the 401/403 response and returns null.</summary>
    public static async Task<User?> AuthenticateAsync(HttpContext http, ServerOptions options, Authenticator auth,
        Protocol protocol = Protocol.ActiveSync, string? via = null)
    {
        if (!http.Request.IsHttps && !options.Http.AllowInsecureAuth)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsync("HTTPS is required.");
            return null;
        }
        // Phones and mail programs send no web origin. A page in a browser, using a password the browser remembers,
        // always does. Extensions of mail programs send one of their own kind, which is let through.
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.StartsWith("http", StringComparison.OrdinalIgnoreCase) || origin == "null")
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }
        var remote = http.Connection.RemoteIpAddress ?? IPAddress.None;
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            string decoded = "";
            try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim())); }
            catch (FormatException) { }
            var colon = decoded.IndexOf(':');
            if (colon > 0 && auth.Authenticate(decoded[..colon], decoded[(colon + 1)..], remote, protocol, via) is { } user) return user;
        }
        http.Response.StatusCode = auth.IsLockedOut(remote) ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
        http.Response.Headers.WWWAuthenticate = "Basic realm=\"ActiveSync\"";
        return null;
    }

    private void AddServerHeaders(HttpResponse response)
    {
        response.Headers["MS-Server-ActiveSync"] = ServerVersion;
        response.Headers["MS-ASProtocolVersions"] = Versions;
        response.Headers["MS-ASProtocolCommands"] = Commands;
        response.Headers.Allow = "OPTIONS,POST";
        response.Headers["Public"] = "OPTIONS,POST";
    }

    /// <summary>Handles OPTIONS, which devices use to discover versions and commands.</summary>
    public async Task OptionsAsync(HttpContext http)
    {
        if (await AuthenticateAsync(http, options, auth) is null) return;
        AddServerHeaders(http.Response);
    }

    /// <summary>Handles every ActiveSync command.</summary>
    public async Task PostAsync(HttpContext http)
    {
        if (await AuthenticateAsync(http, options, auth) is not { } user) return;
        http.Response.Headers["MS-Server-ActiveSync"] = ServerVersion;
        try
        {
            await DispatchAsync(http, user);
        }
        catch (Exception ex) when (ex is WbxmlException or FormatException)
        {
            log.LogWarning("Bad request from {User}: {Error}", user.Email, ex.Message);
            if (!http.Response.HasStarted) http.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
    }

    private async Task DispatchAsync(HttpContext http, User user)
    {
        var query = EasQuery.Parse(http.Request);
        var command = query.GetValueOrDefault("Cmd") ?? "";
        var deviceId = query.GetValueOrDefault("DeviceId") ?? "";
        var deviceType = query.GetValueOrDefault("DeviceType") ?? "unknown";
        var version = query.GetValueOrDefault("ProtocolVersion") ?? http.Request.Headers["MS-ASProtocolVersion"].ToString();

        if (deviceId.Length is 0 or > 64 || !deviceId.All(char.IsAsciiLetterOrDigit) || deviceType.Length > 64)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!Versions.Split(',').Contains(version))
        {
            http.Response.StatusCode = StatusCodes.Status505HttpVersionNotsupported;
            return;
        }

        var known = store.Devices(user.Id).Any(d => d.DeviceId == deviceId);
        var device = store.TouchDevice(user.Id, deviceId, deviceType, !options.Security.ApproveDevices);
        if (!device.Approved && options.Security.ApproveDevices)
        {
            if (!known) TellOfNewDevice(user, device);
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var policyHeader = query.GetValueOrDefault("PolicyKey") ?? http.Request.Headers["X-MS-PolicyKey"].ToString();
        if (command != "Provision" && (device.WipeRequested || options.Security.RequireProvisioning &&
                (device.PolicyKey == 0 || policyHeader != device.PolicyKey.ToString())))
        {
            http.Response.StatusCode = NeedsProvisioning;
            return;
        }

        using var ms = new MemoryStream();
        await http.Request.Body.CopyToAsync(ms, http.RequestAborted);
        var body = ms.ToArray();
        var isWbxml = body.Length > 0 && http.Request.ContentType?.StartsWith("message/rfc822", StringComparison.OrdinalIgnoreCase) != true;
        var context = new EasContext
        {
            User = user, Device = device, Version = version, Command = command, Http = http, Query = query, Body = body,
            Request = isWbxml ? WbxmlCodec.Decode(body) : null
        };
        log.LogDebug("{User} {Device} {Command}", user.Email, deviceId, command);

        var response = command switch
        {
            "Provision" => provision.Handle(context),
            "FolderSync" => folders.Sync(context),
            "FolderCreate" => folders.Create(context),
            "FolderDelete" => folders.Delete(context),
            "FolderUpdate" => folders.Update(context),
            "Sync" => await sync.SyncAsync(context),
            "GetItemEstimate" => sync.Estimate(context),
            "Ping" => await ping.HandleAsync(context),
            "MoveItems" => items.Move(context),
            "ItemOperations" => items.Operations(context),
            "Search" => items.Search(context),
            "Settings" => items.Settings(context),
            "Find" => items.Find(context),
            "MeetingResponse" => collaboration.Respond(context),
            "ResolveRecipients" => collaboration.Resolve(context),
            "ValidateCert" => collaboration.ValidateCertificates(context),
            "GetAttachment" => await items.GetAttachmentAsync(context),
            "SendMail" or "SmartReply" or "SmartForward" => compose.Handle(context),
            _ => Unsupported(http)
        };

        if (response is not null)
        {
            var bytes = WbxmlCodec.Encode(response);
            http.Response.ContentType = "application/vnd.ms-sync.wbxml";
            http.Response.ContentLength = bytes.Length;
            await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
        }
    }

    // Said once, when the device first tries.
    private void TellOfNewDevice(User user, Device device)
    {
        log.LogWarning("{User}: a new {Type} device {Device} is waiting to be allowed", user.Email, device.DeviceType, device.DeviceId);
        using var mail = new MimeKit.MimeMessage { Subject = "A new device is waiting to be allowed" };
        mail.From.Add(new MimeKit.MailboxAddress("RJLP-Mail Server", $"postmaster@{Mail.Delivery.DomainOf(user.Email)}"));
        mail.To.Add(new MimeKit.MailboxAddress(user.DisplayName, user.Email));
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        mail.Body = new MimeKit.TextPart("plain")
        {
            Text = $"A {device.DeviceType} device ({device.DeviceId}) signed in with your password and is waiting.\r\n\r\n" +
                   "If it is yours, open webmail, go to Settings and choose Allow under Devices.\r\n" +
                   "If it is not, change your password now and tell your administrator.\r\n"
        };
        using var raw = new MemoryStream();
        mail.WriteCrlf(raw);
        store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, raw.ToArray());
    }

    private static WbxmlNode? Unsupported(HttpContext http)
    {
        http.Response.StatusCode = StatusCodes.Status501NotImplemented;
        return null;
    }
}
