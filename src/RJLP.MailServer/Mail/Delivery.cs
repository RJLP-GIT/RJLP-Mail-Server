using System.Runtime.CompilerServices;
using System.Text;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>A mailbox has sent to as many recipients as it may for now.</summary>
public sealed class SendLimitException() : MailRefusedException("You have reached the sending limit for now. Try again later, or ask your administrator.");

/// <summary>Routes accepted mail to a local mailbox or the outbound queue.</summary>
public sealed class Delivery(MailStore store, ServerOptions options, Antivirus antivirus, Replication.Replicator replica, ILogger<Delivery> log)
{
    /// <summary>
    /// The mailbox mail to this address goes to: the address or an alias, then name+anything, then the domain's
    /// catch-all. Only for delivering; who someone is never depends on it.
    /// </summary>
    public User? Mailbox(string address)
    {
        if (store.FindRecipient(address) is { } exact) return exact;
        if (store.FindGroup(address) is not null) return null;
        var at = address.LastIndexOf('@');
        if (at < 1) return null;
        var plus = address.IndexOf('+');
        if (options.Addresses.PlusAddressing && plus > 0 && plus < at &&
            store.FindRecipient(address[..plus] + address[at..]) is { } owner) return owner;
        var domain = DomainOf(address);
        foreach (var rule in options.Addresses.CatchAll)
        {
            var parts = rule.Split([' ', '=', ','], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0].TrimStart('@').Equals(domain, StringComparison.OrdinalIgnoreCase) && IsLocalDomain(domain))
                return store.FindRecipient(parts[1]);
        }
        return null;
    }

    /// <summary>The lower-cased domain part of an address.</summary>
    public static string DomainOf(string address) => address[(address.LastIndexOf('@') + 1)..].ToLowerInvariant();

    /// <summary>True if this server is responsible for the domain.</summary>
    public bool IsLocalDomain(string domain) =>
        options.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase) || store.HasDomain(domain);

    /// <summary>
    /// Delivers to mailboxes, expands distribution lists and queues everything else.
    /// <paramref name="authenticated"/> is the signed-in sender, or null for mail from another server.
    /// </summary>
    public void Route(string sender, IEnumerable<string> recipients, byte[] raw, User? authenticated = null, bool junk = false,
        bool fromServer = false)
    {
        // The server's own notices are let through: one of them is the warning that the standby is gone.
        if (!fromServer && !replica.CanAccept) throw new Replication.StandbyUnavailableException();
        var list_ = recipients.Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Mail from a signed-in sender or from the server itself, which the trace must tell apart from outside mail.
        if (authenticated is not null || fromServer || sender.Length == 0) Ours.AddOrUpdate(raw, Ours);
        var origin = TraceOrigin.Address;
        if (fromServer) TraceOrigin.Address = "";
        // What the sender asked about these recipients; the server's own messages ask nothing.
        var asked = DeliveryRequest.Wanted;
        DeliveryRequest.Wanted = fromServer || sender.Length == 0 ? null : ReceiptAsked(list_, raw, authenticated) ?? asked;
        try { Carry(sender, list_, raw, authenticated, junk, fromServer); }
        finally
        {
            TraceOrigin.Address = origin;
            DeliveryRequest.Wanted = asked;
        }
    }

    // A mail program that asks for a delivery receipt in a header, as the web pages' compose window does.
    private IReadOnlyDictionary<string, Notify>? ReceiptAsked(List<string> recipients, byte[] raw, User? authenticated)
    {
        if (authenticated is null || raw.AsSpan().IndexOf("Return-Receipt-To"u8) < 0) return null;
        try
        {
            using var mime = Eas.EmailData.Parse(raw);
            if (!mime.Headers.Contains("Return-Receipt-To")) return null;
        }
        catch (FormatException) { return null; }
        return recipients.ToDictionary(r => r, r => DeliveryRequest.For(r) is var given && given != Notify.Default ? given
            : Notify.Success | Notify.Failure | Notify.Delay, StringComparer.OrdinalIgnoreCase);
    }

    private void Carry(string sender, List<string> list_, byte[] raw, User? authenticated, bool junk, bool fromServer)
    {
        // The server's own notices are not scanned, or it could not report that the scanner is down.
        if (!fromServer) CheckForViruses(sender, list_, raw, authenticated);
        if (authenticated is not null) CountSend(authenticated, list_.Count);
        // Before delivering, so that nothing reaches a mailbox without its record.
        if (!fromServer) Journal(sender, list_, raw, authenticated);
        foreach (var recipient in list_)
        {
            if (Mailbox(recipient) is { } user)
                Deliver(user, sender, raw, authenticated, junk);
            else if (store.FindGroup(recipient) is { } list)
                Distribute(list, sender, raw, authenticated, junk);
            else if (IsLocalDomain(DomainOf(recipient)))
                Bounce(sender, recipient, "No such user here.", raw, "5.1.1");
            else
            {
                store.Enqueue(sender, recipient, raw);
                store.Trace(sender, recipient, Describe(raw), "queued", "waiting to be sent to another server", "outgoing");
            }
        }
    }

    // The server's own notices are not journaled, nor is what the journal mailbox sends.
    private void Journal(string sender, List<string> recipients, byte[] raw, User? authenticated)
    {
        var address = options.Compliance.JournalMailbox.Trim();
        if (address.Length == 0 || recipients.Count == 0) return;
        if (store.FindRecipient(address) is not { } journal)
        {
            log.LogWarning("Mail is not being journaled: there is no mailbox {Address}", address);
            return;
        }
        if (authenticated?.Id == journal.Id) return;
        // Kept even over quota: a record with gaps is no record.
        store.AddMessage(journal.Id, store.FolderOfType(journal.Id, FolderType.Inbox).Id,
            Notices.Journal(journal, sender, recipients, raw), read: true);
    }

    /// <summary>Told when a virus is stopped, with the mailbox that tried to send it if it was one of ours.</summary>
    public Action<User?, string>? VirusFound { get; set; }

    /// <summary>A message from a phone or mail program, with the company signature if the server adds it.</summary>
    public byte[] Sign(User writer, byte[] raw) => ServerSignature.Apply(store, writer, raw);

    /// <summary>
    /// Refuses a message with a virus in it, or one that could not be checked unless such mail is accepted.
    /// </summary>
    public void CheckForViruses(string sender, IReadOnlyCollection<string> recipients, byte[] raw, User? authenticated)
    {
        if (!antivirus.Enabled) return;
        var result = antivirus.Scan(raw);
        if (result.Outcome == ScanOutcome.Clean) return;
        void Trace(string outcome, string detail)
        {
            foreach (var recipient in recipients)
                store.Trace(sender, recipient, Describe(raw), outcome, detail, Direction(recipient, authenticated is not null));
        }
        if (result.Outcome == ScanOutcome.Found)
        {
            log.LogWarning("Refused a message from <{Sender}>: virus {Virus}", sender, result.Detail);
            Trace("refused", $"virus: {result.Detail}");
            VirusFound?.Invoke(authenticated, result.Detail);
            throw new VirusFoundException(result.Detail);
        }
        var tooLarge = result.Outcome == ScanOutcome.TooLarge;
        var why = tooLarge ? "larger than the scanner's StreamMaxLength" : result.Detail;
        if (options.Antivirus.AcceptUnscanned)
        {
            log.LogWarning("Accepted a message from <{Sender}> without a virus check: {Reason}", sender, why);
            Trace("unscanned", why);
            return;
        }
        log.LogWarning("Could not check a message from <{Sender}> for viruses: {Reason}", sender, why);
        Trace("refused", $"not scanned: {why}");
        throw new NotScannedException(tooLarge);
    }

    /// <summary>Told of each message that reaches an Inbox.</summary>
    public Action<User, byte[]>? Delivered { get; set; }

    /// <summary>Told when a mailbox is stopped by its sending limit.</summary>
    public Action<User>? LimitReached { get; set; }

    // The limits of a mailbox: recipients an hour and a day, 0 for none.
    private (int Hour, int Day) Limits(long userId) => store.SendLimit(userId) switch
    {
        < 0 => (0, 0),
        0 => (options.Security.SendLimitPerHour, options.Security.SendLimitPerDay),
        var own => (options.Security.SendLimitPerHour, own)
    };

    /// <summary>Whether a mailbox may send to this many more recipients now, without counting them.</summary>
    public bool CanSend(User user, int recipients)
    {
        var (hour, day) = Limits(user.Id);
        return (hour <= 0 || store.SentSince(user.Id, DateTime.UtcNow.AddHours(-1)) + recipients <= hour) &&
               (day <= 0 || store.SentSince(user.Id, DateTime.UtcNow.AddDays(-1)) + recipients <= day);
    }

    private void CountSend(User user, int recipients)
    {
        var (hour, day) = Limits(user.Id);
        if (store.CountSend(user.Id, recipients, hour, day)) return;
        log.LogWarning("{User} was stopped by the sending limit ({Count} more recipient(s))", user.Email, recipients);
        LimitReached?.Invoke(user);
        throw new SendLimitException();
    }

    /// <summary>The Message-ID header of a message, or empty.</summary>
    public static string MessageIdOf(byte[] raw)
    {
        var text = Encoding.Latin1.GetString(raw, 0, Math.Min(raw.Length, 32 * 1024));
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = end < 0 ? text : text[..end];
        var at = ("\n" + headers).IndexOf("\nMessage-Id:", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return "";
        var open = headers.IndexOf('<', at);
        var close = open < 0 ? -1 : headers.IndexOf('>', open);
        return close < 0 ? "" : headers[open..(close + 1)];
    }

    private static readonly ConditionalWeakTable<byte[], object> Ours = [];

    private static bool Sent(byte[] raw, User? authenticated) => authenticated is not null || Ours.TryGetValue(raw, out _);

    /// <summary>Which way a message goes: out to another server, in from one, or between our own.</summary>
    public string Direction(string recipient, bool ours) =>
        !IsLocalDomain(DomainOf(recipient)) ? "outgoing" : ours ? "internal" : "incoming";

    // One message is traced once for each recipient, so what is read from it is remembered while it is in memory.
    private static readonly ConditionalWeakTable<byte[], TraceMessage> Described = [];

    /// <summary>What the message trace records about a message.</summary>
    public static TraceMessage Describe(byte[] raw) => Described.GetValue(raw, static raw =>
    {
        IReadOnlyList<string>? files = null;
        string? subject = null;
        try
        {
            using var mime = Eas.EmailData.Parse(raw);
            files = Eas.EmailData.Attachments(mime)
                .Where(p => p.IsAttachment || p is MimePart { FileName.Length: > 0, ContentId: null })
                .Select(Eas.EmailData.FileName).ToList();
            subject = mime.Subject ?? "";
        }
        // Only a record: a message that cannot be taken apart must still be delivered or refused as usual.
        catch (Exception) { }
        return new TraceMessage(MessageIdOf(raw), files, raw.Length, subject);
    });

    /// <summary>
    /// List restrictions rely on the sender having signed in. A From or MAIL FROM address alone is trivially
    /// forged, so mail from other servers can only reach lists open to anyone.
    /// </summary>
    public bool MayPost(Group list, User? sender) => list.Policy switch
    {
        PostPolicy.Anyone => true,
        PostPolicy.SignedIn => sender is not null,
        _ => sender is not null && store.Expand(list.Id).Local.Any(u => u.Id == sender.Id)
    };

    /// <summary>The folder spam goes to, made again if the owner removed it.</summary>
    public long JunkFolder(long userId) =>
        store.Folders(userId).FirstOrDefault(f => f.Type == FolderType.UserMail && f.ParentId == 0 && f.Name == "Junk Email")?.Id
        ?? store.CreateFolder(userId, 0, "Junk Email");

    private void Deliver(User user, string sender, byte[] raw, User? authenticated, bool junk)
    {
        if (store.IsOverQuota(user))
        {
            Bounce(sender, user.Email, "The recipient's mailbox is full.", raw, "5.2.2");
            return;
        }
        // The owner's own blocked and allowed senders, for mail from outside.
        if (authenticated is null && sender.Length > 0)
        {
            var rule = store.SenderRule(user.Id, sender) ?? store.SenderRule(user.Id, FromOf(raw));
            if (rule is { } allowed) junk = !allowed;
        }
        // Spam gets no rules, calendar entries or automatic replies.
        if (junk)
        {
            store.AddMessage(user.Id, JunkFolder(user.Id), raw);
            store.Trace(sender, user.Email, Describe(raw), "junk", "filed as junk", Direction(user.Email, Sent(raw, authenticated)));
            log.LogInformation("Filed a message from <{Sender}> as junk for {User}", sender, user.Email);
            // Only our own people hear about junk: a report to a forged sender is junk of our making.
            if (authenticated is not null) ReportDelivered(sender, user.Email, raw);
            return;
        }
        // Only the stored copy is unpacked: what is forwarded stays as signed by its sender.
        var stored = options.Filtering.UnpackWinmail ? Winmail.Unpack(raw) : raw;
        if (user.Resource.Length > 0)
        {
            Book(user, sender, raw, authenticated);
            return;
        }
        var rules = new RuleOutcome(null, false, false, [], []);
        try
        {
            using var parsed = Eas.EmailData.Parse(stored);
            rules = MailRules.Apply(store, user.Id, parsed);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            log.LogWarning("Could not apply the rules of {User}: {Error}", user.Email, ex.Message);
        }
        var id = store.AddMessage(user.Id, rules.Folder ?? store.FolderOfType(user.Id, FolderType.Inbox).Id, stored, rules.Read);
        if (rules.Flagged) store.SetFlagged(user.Id, id, true);
        foreach (var folder in rules.Copies) store.AddMessage(user.Id, folder, stored, rules.Read);
        log.LogInformation("Delivered a message from <{Sender}> to {User}", sender, user.Email);
        ReportDelivered(sender, user.Email, raw);
        store.Trace(sender, user.Email, Describe(raw), "delivered", rules.Folder is null ? "to the Inbox" : "moved by a rule",
            Direction(user.Email, Sent(raw, authenticated)));
        if (rules.Folder is null) Delivered?.Invoke(user, raw);
        // The mail is safely stored; a problem with the extras must not make the sender deliver it again.
        try
        {
            Forward(user, rules.Forward, raw);
            using (var mime = Eas.EmailData.Parse(raw))
            {
                Calendaring.MeetingCalendar.Incoming(store, user, mime);
                TellDelegates(user, mime, raw);
            }
            if (OutOfOffice.Reply(store, user, sender, raw, authenticated is not null) is { } reply)
                Route("", [sender], reply); // an empty envelope sender: nobody auto-replies or bounces back
            WarnAboutSpace(user);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Wbxml.WbxmlException)
        {
            log.LogWarning("Could not process a message for {User}: {Error}", user.Email, ex.Message);
        }
    }

    // Those the owner asked to be told of invitations. Theirs is a note: the invitation is the owner's to answer.
    private void TellDelegates(User owner, MimeMessage mime, byte[] raw)
    {
        if (!mime.BodyParts.OfType<TextPart>().Any(p => p.ContentType.IsMimeType("text", "calendar") &&
                "REQUEST".Equals(p.ContentType.Parameters["method"], StringComparison.OrdinalIgnoreCase))) return;
        foreach (var id in store.InvitationDelegates(owner.Id))
            if (store.GetUser(id) is { Enabled: true } other && !store.IsOverQuota(other))
                store.AddMessage(other.Id, store.FolderOfType(other.Id, FolderType.Inbox).Id, Notices.Invitation(other, owner, raw));
    }

    // A room or piece of equipment: the message is kept for whoever looks after it, and the invitation answered.
    private void Book(User resource, string sender, byte[] raw, User? authenticated)
    {
        store.AddMessage(resource.Id, store.FolderOfType(resource.Id, FolderType.Inbox).Id, raw);
        store.Trace(sender, resource.Email, Describe(raw), "delivered", "to a room or equipment", Direction(resource.Email, Sent(raw, authenticated)));
        try
        {
            using var mime = Eas.EmailData.Parse(raw);
            if (Calendaring.ResourceBooking.Handle(store, resource, mime, authenticated) is not { } booking) return;
            log.LogInformation("{Resource} {Outcome} a booking by {Organizer}", resource.Email,
                booking.Accepted ? "accepted" : "declined", booking.Organizer);
            Route(resource.Email, [booking.Organizer], booking.Reply, fromServer: true);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Wbxml.WbxmlException)
        {
            log.LogWarning("Could not answer an invitation to {Resource}: {Error}", resource.Email, ex.Message);
        }
    }

    // The address in the From header, which is what the reader sees.
    private static string FromOf(byte[] raw)
    {
        try
        {
            using var mime = Eas.EmailData.Parse(raw);
            return mime.From.Mailboxes.FirstOrDefault()?.Address ?? "";
        }
        catch (FormatException) { return ""; }
    }

    private static bool HasHeader(byte[] raw, string header)
    {
        var text = Encoding.Latin1.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).Contains(header, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Forwards in the owner's name. The marker stops two mailboxes forwarding to each other for ever.</summary>
    private void Forward(User user, List<string> targets, byte[] raw)
    {
        var marker = "X-Loop: " + user.Email;
        if (targets.Count == 0 || HasHeader(raw, marker)) return;
        byte[] copy = [.. Encoding.UTF8.GetBytes(marker + "\r\n"), .. raw];
        Ours.AddOrUpdate(copy, Ours); // sent by one of our mailboxes
        Route(user.Email, targets, copy);
    }

    private void WarnAboutSpace(User user)
    {
        var percent = options.Filtering.QuotaWarningPercent;
        if (percent <= 0 || user.QuotaMb <= 0) return;
        var used = store.Usage(user.Id).Bytes * 100 / (user.QuotaMb * 1024L * 1024L);
        if (used < percent || !store.MarkQuotaWarned(user.Id)) return;
        using var warning = new MimeMessage();
        warning.From.Add(new MailboxAddress("RJLP-Mail Server", $"postmaster@{DomainOf(user.Email)}"));
        warning.To.Add(new MailboxAddress(user.DisplayName, user.Email));
        warning.Subject = "Your mailbox is almost full";
        warning.Body = new TextPart("plain")
        {
            Text = $"Your mailbox is using {used}% of its {user.QuotaMb} MB.\r\nDelete mail you no longer need, " +
                   "including from Deleted Items and Junk Email. When it is full, new mail is refused.\r\n"
        };
        using var ms = new MemoryStream();
        warning.WriteCrlf(ms);
        store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, ms.ToArray());
    }

    private void Distribute(Group list, string sender, byte[] raw, User? authenticated, bool junk)
    {
        var address = list.Address!;
        if (!MayPost(list, authenticated))
        {
            Bounce(sender, address, "You are not allowed to post to this list.", raw, "5.7.1");
            return;
        }
        // A list member elsewhere may forward back to us; the header stops the message going round forever.
        var marker = "X-Loop: " + address;
        var text = Encoding.Latin1.GetString(raw);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if ((headerEnd < 0 ? text : text[..headerEnd]).Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("Dropped looping message for list {List}", address);
            return;
        }
        byte[] marked = [.. Encoding.ASCII.GetBytes($"{marker}\r\nList-Id: <{address.Replace('@', '.')}>\r\n"), .. raw];

        var (local, external) = store.Expand(list.Id);
        if (Sent(raw, authenticated)) Ours.AddOrUpdate(marked, Ours);
        foreach (var member in local) Deliver(member, sender, marked, authenticated, junk);
        // Outside copies are sent in this domain's name so that SPF checks at the destination pass.
        if (!junk) // passing spam on would damage this domain's reputation
            foreach (var member in external) store.Enqueue($"postmaster@{DomainOf(address)}", member, marked);
    }

    /// <summary>Sends a non-delivery report to a local sender. Never bounces a bounce (empty sender).</summary>
    /// <param name="sender">The envelope sender of the message.</param>
    /// <param name="recipient">Who it could not be delivered to.</param>
    /// <param name="reason">Why, in words.</param>
    /// <param name="original">The message.</param>
    /// <param name="status">The enhanced status code (RFC 3463).</param>
    /// <param name="asked">What the sender asked to be told, when it is not the request being routed now.</param>
    public void Bounce(string sender, string recipient, string reason, byte[] original, string status = "5.0.0", Notify? asked = null)
    {
        log.LogWarning("Delivery from <{Sender}> to <{Recipient}> failed: {Reason}", sender, recipient, reason);
        store.Trace(sender, recipient, Describe(original), "failed", reason, Direction(recipient, Sent(original, null)));
        if (!DeliveryRequest.Failures(asked ?? DeliveryRequest.For(recipient))) return;
        Report(sender, recipient, ReportAction.Failed, status, reason, original, outside: false);
    }

    private void ReportDelivered(string sender, string recipient, byte[] original)
    {
        if (DeliveryRequest.For(recipient).HasFlag(Notify.Success))
            Report(sender, recipient, ReportAction.Delivered, "2.0.0", "", original, outside: true);
    }

    /// <summary>
    /// Tells a sender what became of a message. A local sender finds the report in the Inbox; one elsewhere is
    /// sent it only when "outside" says they asked for it.
    /// </summary>
    public void Report(string sender, string recipient, ReportAction action, string status, string reason, byte[] original,
        bool outside)
    {
        if (sender.Length == 0) return;
        var user = store.FindRecipient(sender);
        if (user is null && (!outside || IsLocalDomain(DomainOf(sender)))) return;
        if (user is null && !MailboxAddress.TryParse(sender, out _)) return;
        var domain = DomainOf(user?.Email ?? recipient);
        var report = DeliveryReport.Build(options.Hostname, domain,
            new MailboxAddress(user?.DisplayName ?? "", user?.Email ?? sender), recipient, action, status, reason, original);
        if (user is not null) store.AddMessage(user.Id, store.FolderOfType(user.Id, FolderType.Inbox).Id, report);
        else store.Enqueue("", sender, report); // an empty sender: a report is never reported on
    }
}
