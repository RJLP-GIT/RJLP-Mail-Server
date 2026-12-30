using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;
using MimeKit;

namespace RJLP.MailServer.Eas;

/// <summary>MoveItems, ItemOperations, GetAttachment, Search and Settings.</summary>
public sealed class ItemHandler(MailStore store, CollaborationHandler collaboration)
{
    private static WbxmlNode N(string name, params object?[] content) => new(name, content);

    /// <summary>MoveItems between folders of the same kind, including to and from writable shared folders.</summary>
    public WbxmlNode Move(EasContext c)
    {
        var results = c.Require("Move:MoveItems").All("Move:Move").Select(move =>
        {
            var source = move.Str("Move:SrcMsgId") ?? "";
            var response = N("Move:Response", N("Move:SrcMsgId", source));
            if (!ItemId.TryParse(source, out var folderId, out var id) || move.Str("Move:SrcFldId") != folderId.ToString() ||
                store.FindFolder(c.User.Id, folderId) is not { CanWrite: true } from || !Exists(from, id))
                return response.Add(N("Move:Status", 1));
            if (!long.TryParse(move.Str("Move:DstFldId"), out var target) ||
                store.FindFolder(c.User.Id, target) is not { CanWrite: true } to || to.Kind != from.Kind)
                return response.Add(N("Move:Status", 2));
            if (target == folderId) return response.Add(N("Move:Status", 4));
            if (from.Kind == FolderKind.Mail) store.MoveMessage(from.OwnerId, id, target);
            else store.MoveItem(from.OwnerId, id, target);
            return response.Add(N("Move:Status", 3), N("Move:DstMsgId", ItemId.Format(target, id))); // 3 = success
        }).ToList();
        return N("Move:MoveItems", results);
    }

    private bool Exists(FolderView folder, long id) => folder.Kind == FolderKind.Mail
        ? store.GetMessage(folder.OwnerId, id)?.FolderId == folder.Id
        : store.GetItem(folder.OwnerId, id)?.FolderId == folder.Id;

    /// <summary>A message by ServerId, only if this user can see its folder.</summary>
    private (MessageInfo Info, byte[] Raw)? Find(long userId, string? serverId)
    {
        if (!ItemId.TryParse(serverId, out var folderId, out var id) || store.FindFolder(userId, folderId) is not { } folder)
            return null;
        var info = store.GetMessage(folder.OwnerId, id);
        return info?.FolderId == folderId && store.GetRaw(folder.OwnerId, id) is { } raw ? (info, raw) : null;
    }

    /// <summary>An attachment by FileReference "messageId:index", only if this user can see the message.</summary>
    private (string ContentType, byte[] Data)? Attachment(long userId, string? fileReference)
    {
        var parts = fileReference?.Split(':');
        if (parts is not { Length: 2 } || !long.TryParse(parts[0], out var id) || !int.TryParse(parts[1], out var index) ||
            store.MessageFolder(id) is not { } folderId || store.FindFolder(userId, folderId) is not { } folder ||
            store.GetRaw(folder.OwnerId, id) is not { } raw) return null;
        using var mime = EmailData.Parse(raw);
        var attachments = EmailData.Attachments(mime);
        if (index < 0 || index >= attachments.Count) return null;
        return (attachments[index].ContentType.MimeType, EmailData.Content(attachments[index]));
    }

    /// <summary>GetAttachment, used by protocol 12.1.</summary>
    public async Task<WbxmlNode?> GetAttachmentAsync(EasContext c)
    {
        if (Attachment(c.User.Id, c.Query.GetValueOrDefault("AttachmentName")) is not { } found)
        {
            c.Http.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }
        c.Http.Response.ContentType = found.ContentType;
        await c.Http.Response.Body.WriteAsync(found.Data, c.Aborted);
        return null;
    }

    /// <summary>ItemOperations: fetch items or attachments, and empty folders.</summary>
    public WbxmlNode Operations(EasContext c)
    {
        var results = new List<WbxmlNode>();
        foreach (var operation in c.Require("ItemOperations:ItemOperations").Children)
        {
            if (operation.Name == "ItemOperations:Fetch") results.Add(Fetch(c, operation));
            else if (operation.Name == "ItemOperations:EmptyFolderContents") results.Add(EmptyFolder(c, operation));
        }
        return N("ItemOperations:ItemOperations", N("ItemOperations:Status", 1), N("ItemOperations:Response", results));
    }

    private WbxmlNode Fetch(EasContext c, WbxmlNode fetch)
    {
        var response = N("ItemOperations:Fetch");
        if (fetch.Str("AirSyncBase:FileReference") is { } reference)
        {
            if (Attachment(c.User.Id, reference) is not { } attachment)
                return response.Add(N("ItemOperations:Status", 15), N("AirSyncBase:FileReference", reference));
            return response.Add(N("ItemOperations:Status", 1), N("AirSyncBase:FileReference", reference),
                N("ItemOperations:Properties",
                    N("AirSyncBase:ContentType", attachment.ContentType),
                    N("ItemOperations:Data", Convert.ToBase64String(attachment.Data))));
        }

        var longId = fetch.Str("Search:LongId");
        var serverId = longId ?? fetch.Str("AirSync:ServerId");
        var identity = new List<WbxmlNode>();
        if (longId is not null) identity.Add(N("Search:LongId", longId));
        else
            identity.AddRange([N("AirSync:CollectionId", fetch.Str("AirSync:CollectionId") ?? ""), N("AirSync:ServerId", serverId ?? "")]);

        if (Find(c.User.Id, serverId) is not { } item)
            return response.Add(N("ItemOperations:Status", 6), identity);
        var options = BodyOptions.Parse(fetch.Child("ItemOperations:Options"));
        return response.Add(N("ItemOperations:Status", 1), identity, N("AirSync:Class", "Email"),
            EmailData.ApplicationData("ItemOperations:Properties", item.Info, item.Raw, options, c.IsLegacy));
    }

    private WbxmlNode EmptyFolder(EasContext c, WbxmlNode operation)
    {
        var collectionId = operation.Str("AirSync:CollectionId") ?? "";
        var response = N("ItemOperations:EmptyFolderContents");
        var folder = long.TryParse(collectionId, out var folderId) ? store.FindFolder(c.User.Id, folderId) : null;
        if (folder is { CanWrite: true, Kind: FolderKind.Mail })
        {
            foreach (var message in store.Messages(folder.OwnerId, folderId)) store.DeleteMessage(folder.OwnerId, message.Id);
            if (operation.Child("ItemOperations:Options")?.Has("ItemOperations:DeleteSubFolders") == true)
                foreach (var child in store.Folders(folder.OwnerId).Where(f => f.ParentId == folderId && FolderType.IsUserCreated(f.Type)))
                    store.DeleteFolder(folder.OwnerId, child.Id);
        }
        var status = folder is { CanWrite: true, Kind: FolderKind.Mail } ? 1 : 2;
        return response.Add(N("ItemOperations:Status", status), N("AirSync:CollectionId", collectionId));
    }

    /// <summary>Search of the user's mail, or of the address directory (GAL).</summary>
    public WbxmlNode Search(EasContext c)
    {
        var request = c.Require("Search:Search").Child("Search:Store") ?? throw new WbxmlException("Search without a store");
        var name = request.Str("Search:Name") ?? "";
        var query = request.Child("Search:Query");
        var options = request.Child("Search:Options");

        var range = (options?.Str("Search:Range") ?? "0-99").Split('-');
        var first = int.TryParse(range[0], out var a) ? Math.Clamp(a, 0, 1000) : 0;
        var last = range.Length > 1 && int.TryParse(range[1], out var b) ? Math.Clamp(b, first, first + 99) : first + 99;

        List<WbxmlNode> results;
        int total;
        if (name.Equals("GAL", StringComparison.OrdinalIgnoreCase))
        {
            var text = query?.Value.Trim() ?? "";
            // The directory lists every mailbox and distribution list.
            var matches = store.Users().Select(u => (Name: u.DisplayName, u.Email, Id: (long?)u.Id))
                .Concat(store.Groups().Where(g => g.Address is not null).Select(g => (g.Name, Email: g.Address!, Id: (long?)null)))
                .Where(u => text.Length > 0 && (u.Email.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                                                u.Name.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
            total = matches.Count;
            results = matches.Skip(first).Take(last - first + 1).Select(u => N("Search:Result",
                N("Search:Properties", Listing(u.Name, u.Email, u.Id)))).ToList();
        }
        else
        {
            var and = query?.Child("Search:And") ?? query;
            var text = and?.Str("Search:FreeText")?.Trim() ?? "";
            long? folder = long.TryParse(and?.Str("AirSync:CollectionId"), out var f) ? f : null;
            // Search the user's own mail and every mail folder shared with them.
            var visible = store.VisibleFolders(c.User.Id).Where(v => v.Kind == FolderKind.Mail && (folder is null || v.Id == folder)).ToList();
            var ids = visible.Select(v => v.Id).ToHashSet();
            var matches = text.Length == 0 ? [] : visible.Select(v => v.OwnerId).Distinct()
                .SelectMany(owner => store.Search(owner, text, folder, 1100))
                .Where(m => ids.Contains(m.FolderId)).OrderByDescending(m => m.ReceivedTicks).Take(1100).ToList();
            total = matches.Count;
            var body = BodyOptions.Parse(options);
            results = [];
            foreach (var m in matches.Skip(first).Take(last - first + 1))
            {
                if (Find(c.User.Id, ItemId.Format(m.FolderId, m.Id)) is not { } item) continue;
                var raw = item.Raw;
                results.Add(N("Search:Result",
                    N("AirSync:Class", "Email"),
                    N("Search:LongId", ItemId.Format(m.FolderId, m.Id)),
                    N("AirSync:CollectionId", m.FolderId),
                    EmailData.ApplicationData("Search:Properties", m, raw, body, c.IsLegacy)));
            }
        }

        var storeNode = N("Search:Store", N("Search:Status", 1), results);
        if (results.Count > 0)
            storeNode.Add(N("Search:Range", $"{first}-{first + results.Count - 1}"), N("Search:Total", total));
        return N("Search:Search", N("Search:Status", 1), N("Search:Response", storeNode));
    }

    // One entry of the address book, with whatever is known about a person.
    private object[] Listing(string name, string email, long? userId)
    {
        var person = userId is { } id ? store.Profile(id) : new Profile();
        var company = userId is null ? "" : store.Organization().Company;
        var more = new[] { ("GAL:Phone", person.Phone), ("GAL:Office", person.Office), ("GAL:Title", person.JobTitle), ("GAL:Company", company),
            ("GAL:FirstName", person.FirstName), ("GAL:LastName", person.LastName), ("GAL:MobilePhone", person.Mobile) };
        return [N("GAL:DisplayName", name), .. more.Where(x => x.Item2.Length > 0).Select(x => N(x.Item1, x.Item2)), N("GAL:EmailAddress", email)];
    }

    /// <summary>Find, the mail and directory search of protocol 16.1.</summary>
    public WbxmlNode Find(EasContext c)
    {
        var execute = c.Require("Find:Find").Child("Find:ExecuteSearch");
        var criterion = execute?.Child("Find:MailBoxSearchCriterion") ?? execute?.Child("Find:GalSearchCriterion")
            ?? throw new WbxmlException("Find without criteria");
        var gal = criterion.Name == "Find:GalSearchCriterion";
        var query = criterion.Child("Find:Query");
        var range = (criterion.Child("Find:Options")?.Str("Find:Range") ?? "0-99").Split('-');
        var first = int.TryParse(range[0], out var a) ? Math.Clamp(a, 0, 1000) : 0;
        var last = range.Length > 1 && int.TryParse(range[1], out var b) ? Math.Clamp(b, first, first + 99) : first + 99;

        var results = new List<WbxmlNode>();
        var total = 0;
        if (gal)
        {
            var text = (query?.Children.Count > 0 ? query.Str("Find:FreeText") : query?.Value)?.Trim() ?? "";
            var matches = store.Users().Where(u => text.Length > 0 && (u.Email.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                u.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
            total = matches.Count;
            results.AddRange(matches.Skip(first).Take(last - first + 1).Select(u => N("Find:Result",
                N("Find:Properties", Listing(u.DisplayName, u.Email, u.Id)))));
        }
        else
        {
            var text = query?.Str("Find:FreeText")?.Trim() ?? "";
            long? folder = long.TryParse(query?.Str("AirSync:CollectionId"), out var f) ? f : null;
            var visible = store.VisibleFolders(c.User.Id).Where(v => v.Kind == FolderKind.Mail && (folder is null || v.Id == folder)).ToList();
            var ids = visible.ToDictionary(v => v.Id, v => v.OwnerId);
            var matches = text.Length == 0 ? [] : visible.Select(v => v.OwnerId).Distinct()
                .SelectMany(owner => store.Search(owner, text, folder, 1100))
                .Where(m => ids.ContainsKey(m.FolderId)).OrderByDescending(m => m.ReceivedTicks).ToList();
            total = matches.Count;
            foreach (var m in matches.Skip(first).Take(last - first + 1))
            {
                if (store.GetRaw(ids[m.FolderId], m.Id) is not { } raw) continue;
                using var mime = EmailData.Parse(raw);
                var preview = (mime.TextBody ?? "").ReplaceLineEndings(" ").Trim();
                results.Add(N("Find:Result", N("AirSync:Class", "Email"), N("AirSync:ServerId", ItemId.Format(m.FolderId, m.Id)),
                    N("AirSync:CollectionId", m.FolderId),
                    N("Find:Properties", N("Email:Subject", m.Subject), N("Email:DateReceived", EmailData.Date(m.Received)),
                        N("Email:DisplayTo", m.To), N("Email:From", m.From), N("Email:Read", m.Read),
                        N("Find:Preview", preview.Length > 200 ? preview[..200] : preview),
                        N("Find:HasAttachments", EmailData.Attachments(mime).Count > 0))));
            }
        }
        var response = N("Find:Response", N("ItemOperations:Store", gal ? "GAL" : "Mailbox"), N("Find:Status", 1), results);
        if (results.Count > 0) response.Add(N("Find:Range", $"{first}-{first + results.Count - 1}"), N("Find:Total", total));
        return N("Find:Find", N("Find:Status", 1), response);
    }

    /// <summary>Settings: device information, user addresses and out-of-office state.</summary>
    public WbxmlNode Settings(EasContext c)
    {
        var response = N("Settings:Settings", N("Settings:Status", 1));
        foreach (var section in c.Require("Settings:Settings").Children)
        {
            switch (section.Name)
            {
                case "Settings:DeviceInformation" or "Settings:DevicePassword":
                    response.Add(N(section.Name, N("Settings:Status", 1)));
                    break;
                case "Settings:UserInformation":
                    var addresses = N("Settings:EmailAddresses", N("Settings:SMTPAddress", c.User.Email));
                    var get = N("Settings:Get");
                    if (c.Version == "14.1")
                        get.Add(N("Settings:Accounts", N("Settings:Account",
                            N("Settings:UserDisplayName", c.User.DisplayName),
                            addresses.Add(N("Settings:PrimarySmtpAddress", c.User.Email)))));
                    else get.Add(addresses);
                    response.Add(N(section.Name, N("Settings:Status", 1), get));
                    break;
                case "Settings:Oof":
                    response.Add(collaboration.Oof(c, section));
                    break;
            }
        }
        return response;
    }
}
