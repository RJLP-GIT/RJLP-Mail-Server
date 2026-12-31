using System.Globalization;
using System.IO.Compression;
using System.Text;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Backup;

/// <summary>
/// Exports one mailbox in open formats that other mail programs import: a folder of .eml files per mail folder,
/// vCard contacts, iCalendar events and tasks, and notes as text files. (Outlook's .ost files are a private cache tied to one profile on one
/// computer and cannot be imported, so they are deliberately not produced.)
/// </summary>
public static class MailboxExport
{
    /// <summary>Writes the archive to a stream.</summary>
    public static void Write(MailStore store, User user, Stream output)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Write(zip, store, user, "", null, null);
    }

    /// <summary>Adds one mailbox, or part of it, to an archive.</summary>
    /// <param name="zip">The archive being written.</param>
    /// <param name="store">The mail database.</param>
    /// <param name="user">The mailbox.</param>
    /// <param name="prefix">Put before every name, such as the mailbox's address and a slash.</param>
    /// <param name="wanted">For each folder, which of its messages or items to take, or null to leave it out.
    /// With no filter at all the whole mailbox is written.</param>
    /// <param name="problems">When given, what cannot be read (in a damaged database) is noted here and passed over.</param>
    internal static void Write(ZipArchive zip, MailStore store, User user, string prefix,
        Func<Folder, Func<long, bool>?>? wanted, List<string>? problems)
    {
        var folders = store.Folders(user.Id);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string PathOf(Folder folder, int depth = 0) =>
            (depth < 20 && folders.FirstOrDefault(f => f.Id == folder.ParentId) is { } parent ? PathOf(parent, depth + 1) + "/" : "") +
            Clean(folder.Name);

        void Add(string name, byte[] content)
        {
            var unique = prefix + name;
            for (var n = 2; !used.Add(unique); n++)
                unique = prefix + Path.ChangeExtension(name, null) + $" ({n})" + Path.GetExtension(name);
            using var stream = zip.CreateEntry(unique).Open();
            stream.Write(content);
        }

        void Attempt(string what, Action work)
        {
            if (problems is null) { work(); return; }
            try { work(); }
            catch (Exception e) when (e is not (IOException or OperationCanceledException)) { problems.Add($"{prefix}{what}: {e.Message}"); }
        }

        // Under a legal hold, what was deleted is part of the mailbox too.
        if (wanted is null)
            Attempt("Recoverable Items", () =>
            {
                foreach (var held in store.HeldMail(user.Id))
                    Add($"Recoverable Items/{Clean(held.Folder)}/{Clean(held.Title)} [{held.Id}].eml", held.Raw);
            });

        foreach (var folder in folders)
        {
            var take = wanted is null ? _ => true : wanted(folder);
            if (take is null) continue;
            Attempt(PathOf(folder), () =>
            {
                switch (FolderType.KindOf(folder.Type))
                {
                    case FolderKind.Mail:
                        zip.CreateEntry($"{prefix}Mail/{PathOf(folder)}/");
                        foreach (var message in store.Messages(user.Id, folder.Id).Where(m => take(m.Id)))
                            Attempt($"{PathOf(folder)}, message {message.Id}", () =>
                            {
                                if (store.GetRaw(user.Id, message.Id) is { } raw)
                                    Add($"Mail/{PathOf(folder)}/{message.Received:yyyy-MM-dd HHmm} {Clean(message.Subject)} [{message.Id}].eml", raw);
                            });
                        break;
                    case FolderKind.Contacts:
                        foreach (var item in store.Items(user.Id, folder.Id).Where(i => take(i.Id)))
                        {
                            var c = PimForms.ReadContact(PimData.Parse(item.Data));
                            Add($"Contacts/{PathOf(folder)}/{Clean($"{c.FirstName} {c.LastName} {c.Company}")} [{item.Id}].vcf",
                                Encoding.UTF8.GetBytes(VCard(c)));
                        }
                        break;
                    case FolderKind.Calendar:
                        foreach (var item in store.Items(user.Id, folder.Id).Where(i => take(i.Id)))
                        {
                            var fields = PimData.Parse(item.Data);
                            var e = PimForms.ReadEvent(fields);
                            Add($"Calendars/{PathOf(folder)}/{e.Start:yyyy-MM-dd} {Clean(e.Subject)} [{item.Id}].ics",
                                Encoding.UTF8.GetBytes(ICalendar(e, $"{user.Id}-{item.Id}")));
                        }
                        break;
                    case FolderKind.Tasks:
                        foreach (var item in store.Items(user.Id, folder.Id).Where(i => take(i.Id)))
                        {
                            var t = PimForms.ReadTask(PimData.Parse(item.Data));
                            Add($"Tasks/{PathOf(folder)}/{Clean(t.Subject)} [{item.Id}].ics",
                                Encoding.UTF8.GetBytes(Todo(t, $"{user.Id}-{item.Id}")));
                        }
                        break;
                    case FolderKind.Notes:
                        foreach (var item in store.Items(user.Id, folder.Id).Where(i => take(i.Id)))
                        {
                            var n = PimForms.ReadNote(PimData.Parse(item.Data));
                            Add($"Notes/{PathOf(folder)}/{Clean(n.Subject)} [{item.Id}].txt",
                                Encoding.UTF8.GetBytes($"{n.Subject}\r\n\r\n{n.Text}"));
                        }
                        break;
                }
            });
        }
    }

    private static string Todo(TaskForm t, string id) => Lines([
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//RJLP-Mail Server//Export//EN",
        "BEGIN:VTODO", $"UID:{id}@rjlp-mail-server", "DTSTAMP:" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture),
        t.DueDate is null ? null : "DUE;VALUE=DATE:" + t.DueDate.Replace("-", ""),
        "PRIORITY:" + (t.Importance == 2 ? 1 : t.Importance == 0 ? 9 : 5),
        "STATUS:" + (t.Complete ? "COMPLETED" : "NEEDS-ACTION"),
        Field("SUMMARY", t.Subject), Field("DESCRIPTION", t.Notes),
        "END:VTODO", "END:VCALENDAR"]);

    /// <summary>Makes any text safe as one component of a file name.</summary>
    internal static string Clean(string? text)
    {
        var name = new string((text ?? "").Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (name.Length > 60) name = name[..60].TrimEnd();
        return name.Length == 0 ? "untitled" : name;
    }

    private static string Escape(string? text) =>
        (text ?? "").Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n").Replace(";", "\\;").Replace(",", "\\,");

    private static string Lines(IEnumerable<string?> lines) => string.Join("\r\n", lines.OfType<string>()) + "\r\n";
    private static string? Field(string name, string? value) => string.IsNullOrWhiteSpace(value) ? null : $"{name}:{Escape(value)}";

    private static string VCard(ContactForm c)
    {
        var full = $"{c.FirstName} {c.LastName}".Trim();
        var address = new[] { c.Street, c.City, c.State, c.PostalCode, c.Country };
        return Lines([
            "BEGIN:VCARD", "VERSION:3.0",
            $"N:{Escape(c.LastName)};{Escape(c.FirstName)};;;",
            $"FN:{Escape(full.Length > 0 ? full : c.Company ?? c.Email)}",
            Field("ORG", c.Company), Field("TITLE", c.JobTitle),
            Field("EMAIL;TYPE=INTERNET", c.Email), Field("EMAIL;TYPE=INTERNET", c.Email2),
            Field("TEL;TYPE=CELL", c.Mobile), Field("TEL;TYPE=WORK", c.BusinessPhone), Field("TEL;TYPE=HOME", c.HomePhone),
            address.All(string.IsNullOrWhiteSpace) ? null : "ADR;TYPE=HOME:;;" + string.Join(";", address.Select(Escape)),
            Field("BDAY", c.Birthday), Field("NOTE", c.Notes),
            "END:VCARD"]);
    }

    private static string ICalendar(EventForm e, string id)
    {
        static string Utc(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        static string Day(DateTime t) => t.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var rule = e.Repeat is "daily" or "weekly" or "monthly" or "yearly" ? "RRULE:FREQ=" + e.Repeat.ToUpperInvariant() : null;
        return Lines([
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//RJLP-Mail Server//Export//EN",
            "BEGIN:VEVENT", $"UID:{id}@rjlp-mail-server", "DTSTAMP:" + Utc(DateTime.UtcNow),
            e.AllDay ? "DTSTART;VALUE=DATE:" + Day(e.Start) : "DTSTART:" + Utc(e.Start),
            e.AllDay ? "DTEND;VALUE=DATE:" + Day(e.End > e.Start ? e.End : e.Start.AddDays(1)) : "DTEND:" + Utc(e.End),
            rule, Field("SUMMARY", e.Subject), Field("LOCATION", e.Location), Field("DESCRIPTION", e.Notes),
            "END:VEVENT", "END:VCALENDAR"]);
    }
}
