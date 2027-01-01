using Microsoft.AspNetCore.Http.Features;
using RJLP.MailServer.Calendaring;
using RJLP.MailServer.Eas;
using System.Text.RegularExpressions;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using MimeKit;
using QRCoder;

namespace RJLP.MailServer.Admin;

/// <summary>Starting or ending two-factor enrolment.</summary>
public sealed record TotpRequest(string? Password, string? Code);
/// <summary>An action on one message: read, unread, flag, unflag, delete, move, junk, notjunk or block.</summary>
public sealed record MessageAction(string? Action, long? FolderId);
/// <summary>The colour categories a message is to have.</summary>
public sealed record MessageCategories(string[]? Categories);
/// <summary>A message written in the web interface.</summary>
public sealed record Compose(string? To, string? Cc, string? Subject, string? Text, long? ReplyTo, long? Forward = null,
    List<Upload>? Attachments = null, string? Html = null, string? Bcc = null, string? Importance = null,
    long? Draft = null, List<int>? Remove = null, int? Delay = null, DateTimeOffset? SendAt = null, bool Receipt = false, bool Delivered = false,
    string? From = null);
/// <summary>Whether to send the read receipt that was asked for.</summary>
public sealed record ReceiptAnswer(bool Send);
/// <summary>A file to attach, base64 encoded.</summary>
public sealed record Upload(string? Name, string? Data);

/// <summary>API routes for two-factor sign-in and for opening a mailbox.</summary>
public static partial class AdminApi
{
    private const int PageSize = 50;
    private const int MaxUndoSeconds = 120;

    private static void MapTotp(RouteGroupBuilder api)
    {
        api.MapPost("/admin/totp/begin", (TotpRequest request, HttpContext http, AdminSessions sessions, MailStore store,
            Authenticator auth, ServerOptions options) =>
        {
            var name = sessions.Find(http.Request.Cookies[Cookie])!;
            if (!auth.AuthenticateAdmin(name, request.Password ?? "", Remote(http))) return Fail("The password is wrong.", 403);
            if (store.Security(name).Secret.Length > 0) return Fail("Two-factor sign-in is already on.", 409);
            var secret = Totp.NewSecret();
            sessions.Pending[name] = secret; // kept in memory until a code proves the app has it
            var uri = Totp.Uri(secret, name, options.Hostname);
            using var data = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            return Results.Json(new { secret, uri, qr = "data:image/png;base64," + Convert.ToBase64String(png.GetGraphic(5)) });
        });

        api.MapPost("/admin/totp/enable", (TotpRequest request, HttpContext http, AdminSessions sessions, MailStore store) =>
        {
            var name = sessions.Find(http.Request.Cookies[Cookie])!;
            if (!sessions.Pending.TryGetValue(name, out var secret)) return Fail("Start the setup again.");
            if (Totp.Verify(secret, request.Code ?? "", 0, DateTimeOffset.UtcNow) is not { } step)
                return Fail("That code is not right. Check the clock on your phone and this server.");
            var codes = Totp.NewRecoveryCodes();
            store.SetTotp(name, secret, step, codes.Select(Totp.HashRecoveryCode));
            sessions.Pending.TryRemove(name, out _);
            sessions.RemoveAll(name, except: http.Request.Cookies[Cookie]);
            Audit(http, "turned on two-factor sign-in");
            return Results.Json(new { recoveryCodes = codes });
        });

        api.MapPost("/admin/totp/disable", (TotpRequest request, HttpContext http, AdminSessions sessions, MailStore store, Authenticator auth) =>
        {
            var name = sessions.Find(http.Request.Cookies[Cookie])!;
            if (!auth.AuthenticateAdmin(name, request.Password ?? "", Remote(http)) || !SecondFactor(store, auth, name, request.Code, Remote(http)))
                return Fail("The password or code is wrong.", 403);
            store.SetTotp(name, "", 0, []);
            Audit(http, "turned off two-factor sign-in");
            return Results.Json(Done);
        });
    }

    /// <summary>A mailbox's folders, limited to the shared ones when someone else is looking.</summary>
    private static List<Folder> Allowed(MailStore store, HttpContext http, long id)
    {
        if (!http.Items.TryGetValue(ViewerItem, out var viewer)) return store.Folders(id);
        var visible = store.VisibleFolders((long)viewer!).Where(f => f.OwnerId == id).Select(f => f.Id).ToHashSet();
        return store.Folders(id).Where(f => visible.Contains(f.Id)).ToList();
    }

    /// <summary>The folders a viewer of a shared mailbox may change; null when there is no such limit.</summary>
    private static HashSet<long>? Writable(MailStore store, HttpContext http, long id) =>
        !http.Items.TryGetValue(ViewerItem, out var viewer) ? null
            : store.VisibleFolders((long)viewer!).Where(f => f.OwnerId == id && f.CanWrite).Select(f => f.Id).ToHashSet();

    private static System.Net.IPAddress Remote(HttpContext http) => http.Connection.RemoteIpAddress ?? System.Net.IPAddress.None;

    /// <summary>Checks an authenticator or recovery code, counting failures towards the lockout.</summary>
    private static bool SecondFactor(MailStore store, Authenticator auth, string name, string? code, System.Net.IPAddress address)
    {
        var state = store.Security(name);
        if (state.Secret.Length == 0) return true;
        if (auth.IsLockedOut(address) || string.IsNullOrWhiteSpace(code)) return false;
        if (Totp.Verify(state.Secret, code.Trim(), state.LastStep, DateTimeOffset.UtcNow) is { } step && store.UseTotpStep(name, step))
            return true;
        if (store.UseRecoveryCode(name, Totp.HashRecoveryCode(code))) return true;
        auth.RecordFailure(address);
        return false;
    }

    private const long MaxImportBytes = 8L * 1024 * 1024 * 1024;

    // The file is the whole request body, so that large ones are streamed to disk rather than held in memory.
    private static async Task<IResult> ImportAsync(long id, string? name, long? folder, HttpContext http, MailStore store,
        ServerOptions options, ILoggerFactory logs)
    {
        if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
        if (folder is { } target && (store.GetFolder(id, target) is not { } existing || FolderType.KindOf(existing.Type) != FolderKind.Mail))
            return Fail("No such mail folder.", 404);
        var fileName = Path.GetFileName(name ?? "");
        if (Path.GetExtension(fileName).ToLowerInvariant() is not (".eml" or ".zip" or ".pst" or ".ost"))
            return Fail("Choose a .eml, .zip or .pst file.");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxImportBytes;

        var temporary = Path.Combine(options.DataDirectory, $"import-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                await http.Request.Body.CopyToAsync(file, http.RequestAborted);
            var result = await Task.Run(() => new MailImport(store, user).Run(temporary, fileName, folder, http.RequestAborted));
            logs.CreateLogger("Import").LogInformation(
                "Imported {Imported} message(s) into {User}: {Duplicates} already there, {Skipped} not email, {Failed} unreadable",
                result.Imported, user.Email, result.Duplicates, result.Skipped, result.Failed);
            Audit(http, $"imported {fileName} into {user.Email}");
            return Results.Json(result);
        }
        catch (InvalidDataException ex) { return Fail(ex.Message); }
        finally { File.Delete(temporary); }
    }

    [GeneratedRegex("<(style|script|head|title)\\b.*?</\\1\\s*>|<!--.*?-->|<[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex Markup();

    // The first words of a message on one line. Mail with only a formatted version is stored as that, so its
    // tags are taken out here; the styles at its top can be longer than the stored opening.
    private static string Preview(MailStore store, long userId, long id, string start)
    {
        if (start.TrimStart().StartsWith('<'))
        {
            try { start = System.Net.WebUtility.HtmlDecode(Markup().Replace(store.MessageText(userId, id), " ")); }
            catch (RegexMatchTimeoutException) { start = ""; }
        }
        var line = string.Join(' ', start.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 400 ? line[..400] : line;
    }

    [GeneratedRegex("src=\"data:image/(png|jpeg|gif);base64,([A-Za-z0-9+/=]+)\"")]
    private static partial Regex DataPicture();

    // Judged by the first bytes, not by the name or the type the sender claimed.
    private static string? PreviewType(byte[] data)
    {
        bool Starts(ReadOnlySpan<byte> with, int at = 0) => data.Length >= at + with.Length && data.AsSpan(at, with.Length).SequenceEqual(with);
        return Starts("%PDF-"u8) ? "application/pdf"
            : Starts([0x89, (byte)'P', (byte)'N', (byte)'G']) ? "image/png"
            : Starts([0xFF, 0xD8, 0xFF]) ? "image/jpeg"
            : Starts("GIF8"u8) ? "image/gif"
            : Starts("RIFF"u8) && Starts("WEBP"u8, 8) ? "image/webp"
            : Starts("BM"u8) ? "image/bmp"
            : null;
    }

    // Many mail programs do not show pictures written into the HTML itself, so each becomes a part of the message.
    private static string EmbedPictures(string html, BodyBuilder body) => DataPicture().Replace(html, match =>
    {
        var type = match.Groups[1].Value;
        var picture = body.LinkedResources.Add($"picture{body.LinkedResources.Count + 1}.{type}",
            Convert.FromBase64String(match.Groups[2].Value), new ContentType("image", type));
        picture.ContentId = MimeKit.Utils.MimeUtils.GenerateMessageId();
        return $"src=\"cid:{picture.ContentId}\"";
    });

    // The reverse, for display: the sandboxed frame can show pictures carried in the page but cannot fetch parts.
    private static string? ShowPictures(MimeMessage mime)
    {
        var html = mime.HtmlBody;
        if (html is null) return null;
        foreach (var part in mime.BodyParts.OfType<MimePart>())
        {
            if (part.ContentId is not { Length: > 0 } id || part.Content is null || !part.ContentType.IsMimeType("image", "*") ||
                !html.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase)) continue;
            using var data = new MemoryStream();
            part.Content.DecodeTo(data);
            if (data.Length <= 5 * 1024 * 1024)
                html = html.Replace("cid:" + id, $"data:{part.ContentType.MimeType};base64,{Convert.ToBase64String(data.ToArray())}",
                    StringComparison.OrdinalIgnoreCase);
        }
        return html;
    }

    // The saved draft a message being written came from, if it still exists. Only something in Drafts counts, as it
    // is replaced or removed without a way back.
    private static byte[]? DraftOf(MailStore store, long userId, long? id) =>
        id is { } draft && store.GetMessage(userId, draft) is { } info && info.FolderId == store.FolderOfType(userId, FolderType.Drafts).Id
            ? store.GetRaw(userId, draft) : null;

    private static bool Inline(MimeEntity part, string? html) =>
        part.ContentId is { Length: > 0 } id && html?.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase) == true;

    private static object AttachmentList(MimeMessage mime) => EmailData.Attachments(mime)
        .Select((part, i) => new { index = i, name = EmailData.FileName(part, i), size = EmailData.Content(part).Length, inline = Inline(part, mime.HtmlBody) })
        .ToList();

    /// <summary>
    /// Fills in a message from what was written. Returns what is wrong with it, which only matters when sending:
    /// a draft keeps an unfinished address as it was typed.
    /// </summary>
    private static string? Compose(MailStore store, User user, Compose compose, byte[]? draft, MimeMessage message, bool strict)
    {
        if (compose.Attachments?.Any(a => a is null) == true) throw new ArgumentException("An attachment is not valid.");
        var sender = user.Email;
        if (!string.IsNullOrEmpty(compose.From) && !compose.From.Equals(user.Email, StringComparison.OrdinalIgnoreCase))
        {
            if (store.FindRecipient(compose.From)?.Id != user.Id) return "That is not an address of this mailbox.";
            sender = compose.From.ToLowerInvariant();
        }
        message.From.Add(new MailboxAddress(user.DisplayName, sender));
        foreach (var (field, text, list) in new[] { ("To", compose.To, message.To), ("Cc", compose.Cc, message.Cc), ("Bcc", compose.Bcc, message.Bcc) })
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (InternetAddressList.TryParse(text.Replace(';', ','), out var parsed)) list.AddRange(parsed);
                else if (strict) return "An address is not valid.";
                else message.Headers.Add("X-Draft-" + field, new string(text.Where(c => !char.IsControl(c)).ToArray()));
            }
        message.Subject = compose.Subject ?? "";
        if (compose.Receipt) message.Headers.Add(HeaderId.DispositionNotificationTo, $"<{sender}>");
        if (compose.Delivered) message.Headers.Add("Return-Receipt-To", $"<{sender}>");
        if (compose.Importance is "high" or "low")
            message.Importance = compose.Importance == "high" ? MessageImportance.High : MessageImportance.Low;
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(Delivery.DomainOf(sender));

        var body = new BodyBuilder { TextBody = compose.Text ?? "" };
        foreach (var file in compose.Attachments ?? [])
        {
            // Only the last part of the name: a path from the browser means nothing to the recipient.
            var name = Path.GetFileName(file.Name ?? "") is { Length: > 0 } given ? given : "attachment";
            body.Attachments.Add(name, Convert.FromBase64String(file.Data ?? ""));
        }
        // A saved draft already holds the files of the message it forwards.
        var source = draft ?? (compose.Forward is { } forwarded ? store.GetRaw(user.Id, forwarded) : null);
        if (source is not null)
        {
            using var earlier = EmailData.Parse(source);
            var parts = EmailData.Attachments(earlier);
            for (var i = 0; i < parts.Count; i++)
            {
                // Pictures in a draft's text come back with the text itself.
                if (draft is not null && (Inline(parts[i], earlier.HtmlBody) || compose.Remove?.Contains(i) == true)) continue;
                var content = EmailData.Content(parts[i]);
                // As does a picture still shown in the quoted text of a forwarded message.
                if (draft is null && compose.Html is { } written && Inline(parts[i], earlier.HtmlBody) &&
                    written.Contains(Convert.ToBase64String(content), StringComparison.Ordinal)) continue;
                body.Attachments.Add(EmailData.FileName(parts[i], i), content);
            }
            if (draft is not null && !string.IsNullOrEmpty(earlier.InReplyTo)) message.InReplyTo = earlier.InReplyTo;
        }
        if (!string.IsNullOrWhiteSpace(compose.Html))
            body.HtmlBody = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + EmbedPictures(compose.Html, body) + "</body></html>";
        message.Body = body.ToMessageBody();
        if (compose.ReplyTo is { } originalId && store.GetRaw(user.Id, originalId) is { } originalRaw)
        {
            using var original = EmailData.Parse(originalRaw);
            if (!string.IsNullOrEmpty(original.MessageId)) message.InReplyTo = original.MessageId;
        }
        return null;
    }

    // The list as asked for: all, unread, flagged or with files; by date, sender, subject or size.
    private static List<MessageInfo> Arrange(MailStore store, long userId, long folderId, List<MessageInfo> messages,
        string? sort, bool? ascending, string? only)
    {
        IEnumerable<MessageInfo> chosen = messages;
        if (only?.StartsWith("category:", StringComparison.Ordinal) == true)
        {
            var tagged = store.Categories(userId, folderId);
            chosen = chosen.Where(m => tagged.TryGetValue(m.Id, out var names) && names.Contains(only[9..]));
        }
        if (only == "unread") chosen = chosen.Where(m => !m.Read);
        else if (only == "flagged") chosen = chosen.Where(m => m.Flagged);
        else if (only == "files")
        {
            var with = store.MessagesWithFiles(userId, folderId, HasFiles);
            chosen = chosen.Where(m => with.Contains(m.Id));
        }
        var up = ascending ?? sort is "from" or "subject";
        IOrderedEnumerable<MessageInfo> Order<T>(Func<MessageInfo, T> key, IComparer<T>? comparer = null) =>
            up ? chosen.OrderBy(key, comparer) : chosen.OrderByDescending(key, comparer);
        return sort switch
        {
            "from" => Order(m => m.From.TrimStart('"'), StringComparer.CurrentCultureIgnoreCase).ThenByDescending(m => m.ReceivedTicks).ToList(),
            "subject" => Order(m => m.Subject, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(m => m.ReceivedTicks).ToList(),
            "size" => Order(m => m.Size).ToList(),
            _ => Order(m => m.ReceivedTicks).ToList()
        };
    }

    private static bool HasFiles(byte[] raw)
    {
        using var mime = EmailData.Parse(raw);
        return EmailData.Attachments(mime).Any(part => !Inline(part, mime.HtmlBody));
    }

    private static byte[] Zip(MimeMessage mime)
    {
        using var output = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parts = EmailData.Attachments(mime);
            for (var i = 0; i < parts.Count; i++)
            {
                if (Inline(parts[i], mime.HtmlBody)) continue;
                // A name from a sender must not be able to place a file outside the folder it is unpacked into.
                var name = new string(EmailData.FileName(parts[i], i).Select(c => c is '/' or '\\' or ':' || char.IsControl(c) ? '_' : c).ToArray())
                    .Trim().TrimStart('.');
                if (name.Length == 0) name = $"attachment{i + 1}";
                var unique = name;
                for (var n = 2; !taken.Add(unique); n++)
                    unique = $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
                using var entry = zip.CreateEntry(unique).Open();
                entry.Write(EmailData.Content(parts[i]));
            }
        }
        return output.ToArray();
    }

    private static void MapMailbox(RouteGroupBuilder api)
    {
        api.MapPost("/users/{id:long}/import", ImportAsync);

        MapFolders(api);
        MapLater(api);

        api.MapGet("/users/{id:long}/signins", (long id, MailStore store) =>
            store.GetUser(id) is { } user ? Results.Json(store.SignIns(user.Email)) : Fail("No such mailbox.", 404));

        api.MapGet("/users/{id:long}/mail/folders", (long id, HttpContext http, MailStore store) =>
        {
            var writable = Writable(store, http, id);
            return Results.Json(Allowed(store, http, id).Where(f => FolderType.KindOf(f.Type) == FolderKind.Mail).Select(f =>
            {
                var messages = store.Messages(id, f.Id);
                return new
                {
                    f.Id, f.Name, f.ParentId, f.Type, total = messages.Count, unread = messages.Count(m => !m.Read),
                    canWrite = writable?.Contains(f.Id) ?? true, isFixed = IsFixed(f)
                };
            }));
        });

        api.MapGet("/users/{id:long}/mail/folders/{folderId:long}/messages",
            (long id, long folderId, string? q, int? skip, string? sort, bool? asc, string? only, MailStore store) =>
        {
            var all = Arrange(store, id, folderId,
                string.IsNullOrWhiteSpace(q) ? store.Messages(id, folderId) : store.Search(id, q.Trim(), folderId, 1000), sort, asc, only);
            var categories = store.Categories(id, folderId);
            return Results.Json(new
            {
                total = all.Count,
                pageSize = PageSize,
                messages = all.Skip(Math.Max(0, skip ?? 0)).Take(PageSize)
                    .Select(m => new
                {
                    m.Id, m.Subject, m.From, m.To, m.Received, m.Read, m.Flagged, m.Size,
                    categories = categories.GetValueOrDefault(m.Id) ?? [],
                    // The first words, on one line, for the list.
                    preview = Preview(store, id, m.Id, m.Start)
                })
            });
        });

        api.MapPost("/users/{id:long}/mail/folders/{folderId:long}/read", (long id, long folderId, HttpContext http, MailStore store) =>
        {
            if (store.GetFolder(id, folderId) is not { } folder) return Fail("No such folder.", 404);
            var count = store.MarkFolderRead(id, folderId);
            Audit(http, $"marked {folder.Name} of {store.GetUser(id)?.Email} read");
            return Results.Json(new { count });
        });

        // Only the two folders that hold what is already unwanted can be emptied at a stroke.
        api.MapPost("/users/{id:long}/mail/folders/{folderId:long}/empty",
            (long id, long folderId, HttpContext http, MailStore store, Delivery delivery) =>
        {
            if (store.GetFolder(id, folderId) is not { } folder) return Fail("No such folder.", 404);
            if (folder.Type != FolderType.Deleted && folder.Id != delivery.JunkFolder(id))
                return Fail("Only Deleted Items and Junk Email can be emptied.");
            var messages = store.Messages(id, folderId);
            foreach (var message in messages) store.DeleteMessage(id, message.Id);
            // Folders that were deleted go for good too.
            if (folder.Type == FolderType.Deleted)
                foreach (var child in store.Folders(id).Where(f => f.ParentId == folderId).ToList()) store.DeleteFolder(id, child.Id);
            Audit(http, $"emptied {folder.Name} of {store.GetUser(id)?.Email}");
            return Results.Json(new { count = messages.Count });
        });

        // Every attached file in one archive.
        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}/attachments.zip",
            (long id, long messageId, HttpContext http, MailStore store) =>
        {
            if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
            using var mime = EmailData.Parse(raw);
            Audit(http, $"downloaded the attachments of message {messageId} of {store.GetUser(id)?.Email}");
            return Results.File(Zip(mime), "application/zip", $"attachments-{messageId}.zip");
        });

        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}/booking",
            (long id, long messageId, HttpContext http, MailStore store, Calendaring.Bookings bookings) =>
        {
            if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
            using var mime = EmailData.Parse(raw);
            if (mime.Headers["X-RJLP-Booking"] is not { } code || bookings.Booked(code)?.Request.UserId != id)
                return Fail("That is not a booking.", 404);
            var (done, message) = bookings.SendInvite(code);
            if (!done) return Fail(message);
            Audit(http, $"sent a booking invitation for {store.GetUser(id)?.Email}");
            return Results.Json(new { message });
        });

        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}", (long id, long messageId, HttpContext http, MailStore store, Calendaring.Bookings bookings) =>
        {
            if (store.GetMessage(id, messageId) is not { } info || store.GetRaw(id, messageId) is not { } raw)
                return Fail("No such message.", 404);
            using var mime = EmailData.Parse(raw);
            Audit(http, $"opened message {messageId} of {store.GetUser(id)?.Email}");
            return Results.Json(new
            {
                info.Id, info.FolderId, info.Read, info.Flagged, info.Received,
                subject = mime.Subject ?? "", from = mime.From.ToString(), to = mime.Headers["X-Draft-To"] ?? mime.To.ToString(),
                cc = mime.Headers["X-Draft-Cc"] ?? mime.Cc.ToString(), bcc = mime.Headers["X-Draft-Bcc"] ?? mime.Bcc.ToString(),
                draft = info.FolderId == store.FolderOfType(id, FolderType.Drafts).Id,
                importance = mime.Importance == MessageImportance.High ? "high" : mime.Importance == MessageImportance.Low ? "low" : "",
                replyTo = (mime.ReplyTo.Count > 0 ? mime.ReplyTo : mime.From).ToString(),
                receiptRequested = ReadReceipt.Asked(mime) is not null,
                deliveryRequested = mime.Headers.Contains("Return-Receipt-To"),
                // Who is waiting to hear that this was read; only its owner is asked, and only once.
                receipt = !http.Items.ContainsKey(ViewerItem) && !store.ReceiptAnswered(id, messageId) &&
                          ReadReceipt.Asked(mime) is { } asker && store.FindRecipient(asker.Address)?.Id != id &&
                          store.GetFolder(id, info.FolderId)?.Type is not (FolderType.Sent or FolderType.Drafts or FolderType.Outbox)
                    ? asker.Address : null,
                text = mime.TextBody, html = ShowPictures(mime),
                // A notice from this mailbox's booking page, which can send the invitation again.
                booking = mime.Headers["X-RJLP-Booking"] is { } code && bookings.Booked(code)?.Request.UserId == id ? code : null,
                meeting = MeetingCalendar.Read(mime) is { } invite
                    ? new
                    {
                        invite.Method, invite.Subject, invite.Location, invite.Start, invite.End, invite.AllDay, invite.Organizer,
                        canRespond = invite.Method == "REQUEST" && store.FindRecipient(invite.Organizer)?.Id != id && !http.Items.ContainsKey(ViewerItem)
                    }
                    : null,
                attachments = AttachmentList(mime) // read before the message is disposed
            });
        });

        // The formatted version of a message as a page of its own, so that it keeps the sender's styling: the
        // administration pages' security policy would strip it. This page may run nothing and load nothing.
        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}/html", (long id, long messageId, HttpContext http, MailStore store) =>
        {
            if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
            using var mime = EmailData.Parse(raw);
            if (ShowPictures(mime) is not { } html) return Fail("This message has no formatted version.", 404);
            Audit(http, $"viewed the formatted version of message {messageId} of {store.GetUser(id)?.Email}");
            http.Response.Headers.ContentSecurityPolicy = "sandbox allow-popups allow-popups-to-escape-sandbox; default-src 'none'; " +
                "style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'";
            http.Response.Headers.XFrameOptions = "SAMEORIGIN";
            // Links open in a new tab. Text without styling of its own gets the page's font.
            const string head = "<!doctype html><meta charset=\"utf-8\"><base target=\"_blank\">" +
                "<style>body{margin:8px;font-family:'Segoe UI',system-ui,sans-serif;background:#fff;color:#000;overflow-wrap:break-word}</style>";
            return Results.Text(head + html, "text/html; charset=utf-8");
        });

        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}/receipt",
            (long id, long messageId, ReceiptAnswer answer, HttpContext http, MailStore store, Delivery delivery) =>
        {
            if (http.Items.ContainsKey(ViewerItem)) return Fail("Only the owner of the mailbox can do that.", 403);
            if (store.GetUser(id) is not { } user || store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
            using var original = EmailData.Parse(raw);
            if (ReadReceipt.Asked(original) is not { } to) return Fail("No receipt was asked for.");
            if (!store.AnswerReceipt(id, messageId) || !answer.Send) return Results.Json(Done);
            using var receipt = ReadReceipt.Create(original, new MailboxAddress(user.DisplayName, user.Email), to);
            using var bytes = new MemoryStream();
            receipt.WriteCrlf(bytes);
            delivery.Route(user.Email, [to.Address], bytes.ToArray(), user);
            Audit(http, $"sent a read receipt as {user.Email}");
            return Results.Json(Done);
        });

        // What the writer has waiting to be sent, and stopping or hurrying one of them.
        api.MapGet("/users/{id:long}/mail/scheduled", (long id, MailStore store) =>
        {
            if (store.GetUser(id) is null) return Fail("No such mailbox.", 404);
            var outbox = store.FolderOfType(id, FolderType.Outbox).Id;
            return Results.Json(store.Scheduled(id)
                .Select(s => (Item: s, Message: store.GetMessage(id, s.MessageId)))
                .Where(x => x.Message?.FolderId == outbox)
                .Select(x => new
                {
                    x.Item.Id, x.Item.MessageId, x.Message!.Subject, x.Message.To,
                    sendAt = new DateTime(x.Item.SendTicks, DateTimeKind.Utc)
                }));
        });

        api.MapPost("/users/{id:long}/mail/scheduled/{scheduledId:long}/cancel", (long id, long scheduledId, HttpContext http, MailStore store) =>
        {
            if (store.Scheduled(id).FirstOrDefault(s => s.Id == scheduledId) is not { } item || !store.Unschedule(item.Id))
                return Fail("That message has already been sent or cancelled.", 409);
            var drafts = store.FolderOfType(id, FolderType.Drafts).Id;
            if (!store.MoveMessage(id, item.MessageId, drafts)) return Fail("That message is no longer in the Outbox.", 404);
            Audit(http, $"cancelled sending a message of {store.GetUser(id)?.Email}");
            return Results.Json(new { id = item.MessageId });
        });

        api.MapPost("/users/{id:long}/mail/scheduled/{scheduledId:long}/now", (long id, long scheduledId, MailStore store, ScheduledSender sender) =>
        {
            if (store.Scheduled(id).FirstOrDefault(s => s.Id == scheduledId) is not { } item)
                return Fail("That message has already been sent or cancelled.", 409);
            sender.Send(item);
            return Results.Json(Done);
        });

        // Pictures and PDFs can be looked at without downloading. Only content that really is one of those is
        // served as such, and a PDF is shown with nothing else allowed to load.
        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}/attachments/{index:int}/preview",
            (long id, long messageId, int index, HttpContext http, MailStore store) =>
            {
                if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
                using var mime = EmailData.Parse(raw);
                var parts = EmailData.Attachments(mime);
                if (index < 0 || index >= parts.Count) return Fail("No such attachment.", 404);
                var content = EmailData.Content(parts[index]);
                if (PreviewType(content) is not { } type) return Fail("This file cannot be previewed.", 415);
                if (type == "application/pdf")
                {
                    // The browser's own viewer needs its styles and the file itself; no script from the file runs.
                    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; object-src 'self'; frame-ancestors 'none'";
                }
                Audit(http, $"viewed an attachment of message {messageId} of {store.GetUser(id)?.Email}");
                return Results.File(content, type);
            });

        // Attachments are otherwise always downloaded, never displayed: their content is untrusted.
        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}/attachments/{index:int}",
            (long id, long messageId, int index, HttpContext http, MailStore store) =>
            {
                if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
                using var mime = EmailData.Parse(raw);
                var parts = EmailData.Attachments(mime);
                if (index < 0 || index >= parts.Count) return Fail("No such attachment.", 404);
                Audit(http, $"downloaded an attachment of message {messageId} of {store.GetUser(id)?.Email}");
                return Results.File(EmailData.Content(parts[index]), "application/octet-stream", EmailData.FileName(parts[index], index));
            });

        api.MapGet("/users/{id:long}/mail/messages/{messageId:long}/eml", (long id, long messageId, HttpContext http, MailStore store) =>
        {
            if (store.GetRaw(id, messageId) is not { } raw) return Fail("No such message.", 404);
            Audit(http, $"downloaded message {messageId} of {store.GetUser(id)?.Email}");
            return Results.File(raw, "application/octet-stream", $"message-{messageId}.eml");
        });

        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}/categories",
            (long id, long messageId, MessageCategories request, MailStore store) =>
            store.SetCategories(id, messageId, request.Categories ?? []) ? Results.Json(Done) : Fail("No such message.", 404));

        api.MapPost("/users/{id:long}/mail/messages/{messageId:long}", (long id, long messageId, MessageAction action, HttpContext http,
            MailStore store, Delivery delivery) =>
        {
            if (store.GetMessage(id, messageId) is not { } info) return Fail("No such message.", 404);
            switch (action.Action)
            {
                case "read" or "unread": store.SetRead(id, messageId, action.Action == "read"); break;
                case "flag" or "unflag": store.SetFlagged(id, messageId, action.Action == "flag"); break;
                case "delete":
                    var trash = store.FolderOfType(id, FolderType.Deleted);
                    if (info.FolderId == trash.Id) store.DeleteMessage(id, messageId);
                    else store.MoveMessage(id, messageId, trash.Id);
                    break;
                case "move" when Allowed(store, http, id).FirstOrDefault(f => f.Id == action.FolderId) is { } target && FolderType.KindOf(target.Type) == FolderKind.Mail:
                    store.MoveMessage(id, messageId, target.Id);
                    break;
                case "junk" or "notjunk" or "block":
                    if (action.Action != "junk")
                    {
                        // Lists belong to the owner; someone sharing the mailbox does not change them.
                        if (http.Items.ContainsKey(ViewerItem)) return Fail("Only the owner of the mailbox can do that.", 403);
                        string from;
                        using (var mime = EmailData.Parse(store.GetRaw(id, messageId)!)) from = mime.From.Mailboxes.FirstOrDefault()?.Address ?? "";
                        if (from.Length == 0) return Fail("This message has no sender address.");
                        if (store.FindRecipient(from)?.Id == id) return Fail("That is your own address.");
                        store.SaveBlock(id, "sender", from, allow: action.Action == "notjunk", action.Action == "block" ? "blocked from a message" : "not junk");
                    }
                    var junkFolder = delivery.JunkFolder(id);
                    // Only a change of mind teaches the filter, so that asking twice does not count twice.
                    if ((info.FolderId == junkFolder) == (action.Action == "notjunk"))
                        http.RequestServices.GetRequiredService<ModuleControl>().Report(store.GetRaw(id, messageId)!,
                            action.Action != "notjunk", http.RequestServices.GetRequiredService<ILogger<ModuleControl>>());
                    store.MoveMessage(id, messageId, action.Action == "notjunk" ? store.FolderOfType(id, FolderType.Inbox).Id : junkFolder);
                    break;
                default: return Fail("Unknown action.");
            }
            Audit(http, $"{action.Action} on message {messageId} of {store.GetUser(id)?.Email}");
            return Results.Json(Done);
        });

        // Keeps an unsent message in Drafts, replacing the version saved before.
        api.MapPost("/users/{id:long}/mail/draft", (long id, Compose compose, MailStore store, ServerOptions options) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            if (store.IsOverQuota(user)) return Fail("The mailbox is full.");
            var drafts = store.FolderOfType(id, FolderType.Drafts).Id;
            var previous = DraftOf(store, id, compose.Draft);
            using var message = new MimeMessage();
            Compose(store, user, compose, previous, message, strict: false);
            using var ms = new MemoryStream();
            message.WriteCrlf(ms);
            if (ms.Length > options.MaxMessageBytes) return Fail("The message is too large.");
            var saved = store.AddMessage(id, drafts, ms.ToArray(), read: true);
            if (previous is not null) store.DiscardMessage(id, compose.Draft!.Value);
            return Results.Json(new { id = saved, attachments = AttachmentList(message) });
        });

        // With a delay (time to undo) or a time, the message waits in the writer's Outbox instead of going at once.
        api.MapPost("/users/{id:long}/mail/send", (long id, Compose compose, HttpContext http, MailStore store, Delivery delivery, ServerOptions options) =>
        {
            if (store.GetUser(id) is not { } user) return Fail("No such mailbox.", 404);
            // Sending as someone else must not be a way to read their mail by quoting or forwarding it.
            if (http.Items.ContainsKey(ViewerItem))
            {
                var visible = Allowed(store, http, id).Select(f => f.Id).ToHashSet();
                if (new[] { compose.ReplyTo, compose.Forward }.OfType<long>().Any(m => !visible.Contains(store.MessageFolder(m) ?? 0)))
                    return Fail("No such message.", 404);
            }
            var now = DateTimeOffset.UtcNow;
            if (compose.SendAt is { } asked && (asked < now.AddMinutes(-1) || asked > now.AddYears(1)))
                return Fail("Choose a time in the next year.");
            // The writer: whoever is signed in to webmail, or the mailbox itself.
            var actor = http.Items.TryGetValue(ViewerItem, out var viewer) ? (long)viewer! : id;
            DateTime? due = compose.SendAt is { } at ? at.UtcDateTime
                : compose.Delay is > 0 ? now.UtcDateTime.AddSeconds(Math.Min(compose.Delay.Value, MaxUndoSeconds)) : null;
            // The draft is the writer's, also when sending as a shared mailbox.
            var previous = DraftOf(store, actor, compose.Draft);
            using var message = new MimeMessage();
            if (Compose(store, user, compose, previous, message, strict: true) is { } problem) return Fail(problem);
            var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
                .Select(a => a.Address).Where(a => a.Contains('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (recipients.Count == 0) return Fail("Enter at least one recipient.");
            if (store.OnlyOnBehalf(actor, id) && store.GetUser(actor) is { } behalf)
                message.Sender = new MailboxAddress(behalf.DisplayName, behalf.Email);
            var (kept, bytes) = ScheduledSender.Serialize(message);
            if (kept.Length > options.MaxMessageBytes) return Fail("The message is too large.");
            // Said now, rather than when a held message would be sent.
            if (due is not null && !delivery.CanSend(user, recipients.Count)) return Fail(new SendLimitException().Message, 429);
            if (due is not null) delivery.CheckForViruses(user.Email, recipients, bytes, user);
            if (due is { } time)
            {
                if (store.GetUser(actor) is not { } writer || store.IsOverQuota(writer)) return Fail("The mailbox is full.");
                var held = store.AddMessage(actor, store.FolderOfType(actor, FolderType.Outbox).Id, kept, read: true);
                var scheduled = store.Schedule(actor, id, held, time);
                if (previous is not null) store.DiscardMessage(actor, compose.Draft!.Value);
                Audit(http, $"queued mail to send as {user.Email}");
                return Results.Json(new { ok = true, pending = new { id = scheduled, messageId = held, sendAt = DateTime.SpecifyKind(time, DateTimeKind.Utc) } });
            }
            delivery.Route(user.Email, recipients, bytes, user);
            store.AddMessage(id, store.FolderOfType(id, FolderType.Sent).Id, kept, read: true);
            if (previous is not null) store.DiscardMessage(actor, compose.Draft!.Value);
            Audit(http, $"sent mail as {user.Email}");
            return Results.Json(Done);
        });
    }
}
