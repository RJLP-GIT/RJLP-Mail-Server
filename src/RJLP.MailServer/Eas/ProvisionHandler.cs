using System.Security.Cryptography;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>Two-phase policy exchange and remote wipe (MS-ASPROV).</summary>
public sealed class ProvisionHandler(MailStore store, ServerOptions options, ILogger<ProvisionHandler> log)
{
    private const string PolicyType = "MS-EAS-Provisioning-WBXML";

    private static WbxmlNode P(string name, params object?[] content) => new("Provision:" + name, content);

    /// <summary>Runs one step of provisioning or remote wipe.</summary>
    public WbxmlNode Handle(EasContext c)
    {
        var request = c.Require("Provision:Provision");
        var device = c.Device;
        var response = P("Provision");
        if (request.Has("Settings:DeviceInformation"))
            response.Add(new WbxmlNode("Settings:DeviceInformation", new WbxmlNode("Settings:Status", 1)));
        response.Add(P("Status", 1));

        if (request.Child("Provision:RemoteWipe") is { } wipeReport)
        {
            log.LogWarning("Device {Device} of {User} reported remote wipe status {Status}",
                device.DeviceId, c.User.Email, wipeReport.Str("Provision:Status"));
            return response;
        }
        if (device.WipeRequested) return response.Add(P("RemoteWipe"));

        var policy = request.Child("Provision:Policies")?.Child("Provision:Policy")
                     ?? throw new WbxmlException("Provision without a policy");
        var type = policy.Str("Provision:PolicyType") ?? "";
        WbxmlNode Policies(int status, params object?[] more) =>
            P("Policies", P("Policy", P("PolicyType", type), P("Status", status), more));

        if (type != PolicyType) return response.Add(Policies(3)); // unknown policy type

        if (policy.Str("Provision:PolicyKey") is not { } clientKey)
        {
            // Phase 1: hand out the policy with a temporary key.
            var temporary = NewKey();
            store.SetPolicyKeys(c.User.Id, device.DeviceId, device.PolicyKey, temporary);
            return response.Add(Policies(1, P("PolicyKey", temporary), P("Data", PolicyDocument())));
        }

        // Phase 2: the device confirms it applied the policy.
        if (policy.Str("Provision:Status") != "1" || device.PendingPolicyKey == 0 || clientKey != device.PendingPolicyKey.ToString())
            return response.Add(Policies(5)); // policy key mismatch: start again
        var final = NewKey();
        store.SetPolicyKeys(c.User.Id, device.DeviceId, final, 0);
        return response.Add(Policies(1, P("PolicyKey", final)));
    }

    private static long NewKey() => RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private WbxmlNode PolicyDocument()
    {
        var required = options.Security.RequireDevicePassword;
        var document = P("EASProvisionDoc", P("DevicePasswordEnabled", required));
        if (required)
            document.Add(P("MinDevicePasswordLength", 4), P("MaxInactivityTimeDeviceLock", 900),
                P("MaxDevicePasswordFailedAttempts", 8), P("AllowSimpleDevicePassword", false));
        return document.Add(P("AttachmentsEnabled", true));
    }
}
