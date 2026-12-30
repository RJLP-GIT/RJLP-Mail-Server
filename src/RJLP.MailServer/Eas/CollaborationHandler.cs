using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Eas;

/// <summary>MeetingResponse, ResolveRecipients (free/busy and certificates), ValidateCert and out-of-office.</summary>
public sealed class CollaborationHandler(MailStore store, Meetings meetings)
{
    private static WbxmlNode N(string name, params object?[] content) => new(name, content);

    /// <summary>Accepts, tentatively accepts or declines invitations.</summary>
    public WbxmlNode Respond(EasContext c)
    {
        var results = new List<WbxmlNode>();
        foreach (var request in c.Require("MeetingResponse:MeetingResponse").All("MeetingResponse:Request"))
        {
            var requestId = request.Str("MeetingResponse:RequestId") ?? request.Str("Search:LongId") ?? "";
            var result = N("MeetingResponse:Result", N("MeetingResponse:RequestId", requestId));
            var answer = request.Int("MeetingResponse:UserResponse");
            if (answer is < 1 or > 3 || !Answer(c, request, requestId, (MeetingAnswer)answer, out var calendarId))
            {
                results.Add(result.Add(N("MeetingResponse:Status", 2)));
                continue;
            }
            result.Add(N("MeetingResponse:Status", 1));
            if (calendarId is not null) result.Add(N("MeetingResponse:CalendarId", calendarId));
            results.Add(result);
        }
        return N("MeetingResponse:MeetingResponse", results);
    }

    /// <summary>The request names either the invitation email or the calendar entry, in the user's own folders.</summary>
    private bool Answer(EasContext c, WbxmlNode request, string requestId, MeetingAnswer answer, out string? calendarId)
    {
        calendarId = null;
        if (!ItemId.TryParse(requestId, out var folderId, out var id) || store.GetFolder(c.User.Id, folderId) is not { } folder) return false;

        PimItem? item;
        var fromMail = FolderType.KindOf(folder.Type) == FolderKind.Mail;
        if (fromMail)
        {
            if (store.GetMessage(c.User.Id, id)?.FolderId != folderId || store.GetRaw(c.User.Id, id) is not { } raw) return false;
            using var mime = EmailData.Parse(raw);
            if (MeetingCalendar.Read(mime) is not { Method: "REQUEST" } invite) return false;
            if (MeetingCalendar.Find(store, c.User.Id, invite.Uid) is null) MeetingCalendar.Incoming(store, c.User, mime);
            item = MeetingCalendar.Find(store, c.User.Id, invite.Uid)?.Item;
        }
        else item = store.GetItem(c.User.Id, id) is { } found && found.FolderId == folderId ? found : null;
        if (item is null) return false;

        // Version 16 asks the server to tell the organizer; earlier devices send that mail themselves.
        var send = c.IsV16 && request.Child("MeetingResponse:SendResponse") is not null;
        var instance = request.Str("MeetingResponse:InstanceId");
        long? kept;
        if (instance is not null && answer == MeetingAnswer.Decline)
        {
            var fields = PimData.Parse(item.Data);
            Calendar16.ApplyToOccurrence(fields, instance, null); // only this occurrence goes
            store.UpdateItem(c.User.Id, item.Id, PimData.Serialize(fields));
            kept = item.Id;
        }
        else kept = meetings.Respond(c.User, item, answer, send);

        if (kept is { } calendarItem) calendarId = ItemId.Format(item.FolderId, calendarItem);
        if (fromMail) store.MoveMessage(c.User.Id, id, store.FolderOfType(c.User.Id, FolderType.Deleted).Id);
        return true;
    }

    /// <summary>Directory lookup used when composing: availability for meetings and certificates for S/MIME.</summary>
    public WbxmlNode Resolve(EasContext c)
    {
        var request = c.Require("ResolveRecipients:ResolveRecipients");
        var options = request.Child("ResolveRecipients:Options");
        var wantCertificates = options?.Int("ResolveRecipients:CertificateRetrieval", 1) > 1;
        var availability = options?.Child("ResolveRecipients:Availability");
        var response = N("ResolveRecipients:ResolveRecipients", N("ResolveRecipients:Status", 1));

        foreach (var to in request.All("ResolveRecipients:To").Take(100).Select(t => t.Value))
        {
            var user = store.FindRecipient(to);
            var matches = user is not null ? [user]
                : store.Users().Where(u => to.Length >= 2 && (u.Email.StartsWith(to, StringComparison.OrdinalIgnoreCase) ||
                                                              u.DisplayName.Contains(to, StringComparison.OrdinalIgnoreCase))).Take(10).ToList();
            var node = N("ResolveRecipients:Response", N("ResolveRecipients:To", to),
                N("ResolveRecipients:Status", matches.Count == 1 ? 1 : matches.Count == 0 ? 4 : 2),
                N("ResolveRecipients:RecipientCount", matches.Count));
            foreach (var match in matches)
            {
                var recipient = N("ResolveRecipients:Recipient", N("ResolveRecipients:Type", 1),
                    N("ResolveRecipients:DisplayName", match.DisplayName), N("ResolveRecipients:EmailAddress", match.Email));
                if (availability is not null) recipient.Add(FreeBusy(match.Id, availability));
                if (wantCertificates)
                {
                    var certificate = store.Certificate(match.Id);
                    var certificates = N("ResolveRecipients:Certificates", N("ResolveRecipients:Status", certificate is null ? 7 : 1),
                        N("ResolveRecipients:CertificateCount", certificate is null ? 0 : 1),
                        N("ResolveRecipients:RecipientCount", 1));
                    if (certificate is not null) certificates.Add(N("ResolveRecipients:Certificate", Convert.ToBase64String(certificate)));
                    recipient.Add(certificates);
                }
                node.Add(recipient);
            }
            response.Add(node);
        }
        return response;
    }

    /// <summary>One digit per half hour: 0 free, 1 tentative, 2 busy, 3 out of office. No details are revealed.</summary>
    private WbxmlNode FreeBusy(long userId, WbxmlNode availability)
    {
        static DateTime? Time(string? text) => DateTime.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        if (Time(availability.Str("ResolveRecipients:StartTime")) is not { } start ||
            Time(availability.Str("ResolveRecipients:EndTime")) is not { } end || end <= start || end - start > TimeSpan.FromDays(42))
            return N("ResolveRecipients:Availability", N("ResolveRecipients:Status", 5));
        var slots = new char[(int)Math.Ceiling((end - start).TotalMinutes / 30)];
        Array.Fill(slots, '0');
        foreach (var folder in store.Folders(userId).Where(f => f.Type == FolderType.Calendar))
            foreach (var item in store.Items(userId, folder.Id))
                foreach (var (from, to, busy) in Recurrence.Occurrences(PimData.Parse(item.Data), start, end))
                    for (var i = Math.Max(0, (int)((from - start).TotalMinutes / 30)); i < slots.Length && start.AddMinutes(i * 30) < to; i++)
                        if (busy > 0) slots[i] = (char)Math.Max(slots[i], '0' + Math.Min(3, busy));
        return N("ResolveRecipients:Availability", N("ResolveRecipients:Status", 1), N("ResolveRecipients:MergedFreeBusy", new string(slots)));
    }

    /// <summary>Checks that certificates a device received are trusted and current.</summary>
    public WbxmlNode ValidateCertificates(EasContext c)
    {
        var response = N("ValidateCert:ValidateCert", N("ValidateCert:Status", 1));
        var certificates = c.Require("ValidateCert:ValidateCert").Child("ValidateCert:Certificates")?.Children ?? [];
        foreach (var node in certificates.Take(20))
        {
            var status = 2;
            try
            {
                using var certificate = X509CertificateLoader.LoadCertificate(node.Opaque ?? Convert.FromBase64String(node.Value));
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.DisableCertificateDownloads = true; // the input names URLs; do not fetch them
                status = certificate.NotAfter < DateTime.Now ? 7 : chain.Build(certificate) ? 1 : 4;
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException) { }
            response.Add(N("ValidateCert:Certificate", N("ValidateCert:Status", status)));
        }
        return response;
    }

    /// <summary>The Oof section of the Settings command.</summary>
    public WbxmlNode Oof(EasContext c, WbxmlNode section)
    {
        const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        var settings = OofSettings.Load(store, c.User.Id);
        if (section.Child("Settings:Set") is { } set)
        {
            static DateTime? Time(string? text) => DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            var next = settings with
            {
                State = set.Int("Settings:OofState", settings.State),
                Start = Time(set.Str("Settings:StartTime")) ?? settings.Start,
                End = Time(set.Str("Settings:EndTime")) ?? settings.End
            };
            var externalKnown = false;
            var externalAll = false;
            var externalSeen = false;
            foreach (var message in set.All("Settings:OofMessage"))
            {
                var enabled = message.Str("Settings:Enabled") == "1";
                var text = message.Str("Settings:ReplyMessage");
                if (message.Has("Settings:AppliesToInternal"))
                    next = next with { InternalMessage = enabled ? text ?? next.InternalMessage : "" };
                else
                {
                    externalSeen = true;
                    if (message.Has("Settings:AppliesToExternalKnown")) externalKnown = enabled;
                    else externalAll = enabled;
                    if (enabled && text is not null) next = next with { ExternalMessage = text };
                }
            }
            if (externalSeen) next = next with { External = externalKnown || externalAll, KnownOnly = externalKnown && !externalAll };
            try { next.Save(store, c.User.Id); }
            catch (ArgumentException) { return N("Settings:Oof", N("Settings:Status", 6)); }
            return N("Settings:Oof", N("Settings:Status", 1));
        }

        var get = N("Settings:Get", N("Settings:OofState", settings.State));
        if (settings is { State: 2, Start: { } start, End: { } end })
            get.Add(N("Settings:StartTime", start.ToString(Format, CultureInfo.InvariantCulture)),
                N("Settings:EndTime", end.ToString(Format, CultureInfo.InvariantCulture)));
        foreach (var (applies, enabled, text) in new[]
                 {
                     ("Settings:AppliesToInternal", settings.InternalMessage.Length > 0, settings.InternalMessage),
                     ("Settings:AppliesToExternalKnown", settings.External, settings.ExternalMessage),
                     ("Settings:AppliesToExternalUnknown", settings.External && !settings.KnownOnly, settings.ExternalMessage)
                 })
            get.Add(N("Settings:OofMessage", N(applies), N("Settings:Enabled", enabled), N("Settings:ReplyMessage", text),
                N("Settings:BodyType", "TEXT")));
        return N("Settings:Oof", N("Settings:Status", 1), get);
    }
}
