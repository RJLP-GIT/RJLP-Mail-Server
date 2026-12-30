using System.IO.Compression;
using RJLP.MailServer.Storage;
using MimeKit;

namespace RJLP.MailServer.Mail;

/// <summary>What an import did.</summary>
public sealed class ImportResult
{
    /// <summary>Messages added.</summary>
    public int Imported { get; set; }
    /// <summary>Messages already in the folder.</summary>
    public int Duplicates { get; set; }
    /// <summary>Items that are not email, such as contacts or appointments.</summary>
    public int Skipped { get; set; }
    /// <summary>Messages that could not be read.</summary>
    public int Failed { get; set; }
    /// <summary>Anything else the person importing should know.</summary>
    public List<string> Notes { get; } = [];
}

/// <summary>Brings email from .eml files, zip archives of them and Outlook .pst files into a mailbox.</summary>
public sealed class MailImport(MailStore store, User user)
{
    /// <summary>The largest single message that is imported.</summary>
    public const int MaxMessageBytes = 150 * 1024 * 1024;
    private const int MaxFolderDepth = 16;

    private readonly ImportResult _result = new();
    private readonly Dictionary<long, HashSet<(string, string, long, int)>> _existing = [];
    private readonly Dictionary<string, long> _folders = new(StringComparer.OrdinalIgnoreCase);
    private bool _full;

    /// <summary>Imports a file into a folder, or into the mailbox's own folders when none is given.</summary>
    /// <exception cref="InvalidDataException">The file is of a kind that cannot be imported, or cannot be read at all.</exception>
    public ImportResult Run(string path, string fileName, long? folderId, CancellationToken cancel = default)
    {
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".eml":
                if (new FileInfo(path).Length > MaxMessageBytes) throw new InvalidDataException("The message is too large.");
                Eml(File.ReadAllBytes(path), Folder(folderId, []));
                break;
            case ".zip": Zip(path, folderId, cancel); break;
            case ".pst": Pst(path, folderId, cancel); break;
            case ".ost": throw new InvalidDataException("Outlook .ost files cannot be imported. In Outlook, export the mailbox to a .pst file and import that.");
            default: throw new InvalidDataException("Choose a .eml, .zip or .pst file.");
        }
        if (_full) _result.Notes.Add("The mailbox reached its storage quota, so the rest was not imported.");
        return _result;
    }

    /// <summary>The folder for a path of names, made if need be.</summary>
    public long FolderFor(IReadOnlyList<string> path) => Folder(null, path);

    /// <summary>Adds one message. True if added, false if it was there already, null if the mailbox is full.</summary>
    public bool? Keep(long folder, byte[] raw, bool read, bool flagged, DateTime? received)
    {
        var before = _result.Imported;
        Add(folder, raw, read, flagged, received);
        return _full ? null : _result.Imported > before;
    }

    private void Zip(string path, long? folderId, CancellationToken cancel)
    {
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)))
        {
            cancel.ThrowIfCancellationRequested();
            if (_full) return;
            // Entry names only ever become mailbox folder names, never paths on disk.
            var folders = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)[..^1];
            if (entry.Length > MaxMessageBytes) { _result.Failed++; continue; }
            try
            {
                using var input = entry.Open();
                using var copy = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                // The size recorded in the archive is not trusted.
                while ((read = input.Read(buffer)) > 0 && copy.Length <= MaxMessageBytes) copy.Write(buffer, 0, read);
                if (copy.Length > MaxMessageBytes) { _result.Failed++; continue; }
                Eml(copy.ToArray(), Folder(folderId, folders));
            }
            catch (InvalidDataException) { _result.Failed++; }
        }
    }

    private void Eml(byte[] raw, long folder)
    {
        DateTime? received;
        try
        {
            using var mime = MimeMessage.Load(new MemoryStream(raw));
            if (mime.Headers.Count == 0 || !mime.Headers.Any(h => h.Id is HeaderId.From or HeaderId.Subject or HeaderId.Date or HeaderId.To))
            {
                _result.Failed++;
                return;
            }
            received = ReceivedDate(mime);
        }
        catch (FormatException)
        {
            _result.Failed++;
            return;
        }
        Add(folder, raw, read: true, flagged: false, received);
    }

    private static DateTime? ReceivedDate(MimeMessage mime)
    {
        // The newest Received header records when the message arrived; Date is when it was written.
        var header = mime.Headers.FirstOrDefault(h => h.Id == HeaderId.Received)?.Value;
        if (header is not null && header.LastIndexOf(';') is var at and >= 0 &&
            MimeKit.Utils.DateUtils.TryParse(header[(at + 1)..].Trim(), out var arrived))
            return arrived.UtcDateTime;
        return mime.Date == DateTimeOffset.MinValue ? null : mime.Date.UtcDateTime;
    }

    private void Pst(string path, long? folderId, CancellationToken cancel)
    {
        using var pst = new PstReader(path);
        foreach (var source in pst.Folders().Where(f => f.Messages.Count > 0))
        {
            long? folder = null;
            foreach (var node in source.Messages)
            {
                cancel.ThrowIfCancellationRequested();
                if (_full) return;
                try
                {
                    if (pst.Read(node) is not { } message) { _result.Skipped++; continue; }
                    using var mime = message.Mime;
                    using var raw = new MemoryStream();
                    mime.WriteCrlf(raw);
                    if (raw.Length > MaxMessageBytes) { _result.Failed++; continue; }
                    Add(folder ??= Folder(folderId, source.Path), raw.ToArray(), message.Read, message.Flagged, message.Received);
                }
                catch (Exception e) when (e is InvalidDataException || PstReader.IsDamage(e))
                {
                    _result.Failed++;
                }
            }
        }
    }

    /// <summary>Finds or creates the folder for a path, matching the standard folders by their usual names.</summary>
    private long Folder(long? target, IReadOnlyList<string> path)
    {
        var parent = target ?? 0;
        if (path.Count == 0) return target ?? store.FolderOfType(user.Id, FolderType.Inbox).Id;
        for (var i = 0; i < Math.Min(path.Count, MaxFolderDepth); i++)
        {
            var name = new string(path[i].Where(c => !char.IsControl(c) && c is not ('/' or '\\')).ToArray()).Trim();
            if (name.Length > 100) name = name[..100];
            if (name.Length == 0 || name is "." or "..") name = "Imported";
            var standard = target is null && i == 0 ? name.ToLowerInvariant() switch
            {
                "inbox" => FolderType.Inbox,
                "sent" or "sent items" => FolderType.Sent,
                "deleted items" or "trash" => FolderType.Deleted,
                "drafts" or "outbox" => FolderType.Drafts,
                _ => 0
            } : 0;
            if (standard != 0)
            {
                parent = store.FolderOfType(user.Id, standard).Id;
                continue;
            }
            var key = $"{parent}/{name}";
            if (!_folders.TryGetValue(key, out var id))
            {
                var found = store.Folders(user.Id).FirstOrDefault(f => f.ParentId == parent && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                // A calendar or address book with the same name cannot hold mail.
                if (found is not null && FolderType.KindOf(found.Type) != FolderKind.Mail)
                {
                    name += " (mail)";
                    found = store.Folders(user.Id).FirstOrDefault(f => f.ParentId == parent && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                }
                _folders[key] = id = found?.Id ?? store.CreateFolder(user.Id, parent, name);
            }
            parent = id;
        }
        return parent;
    }

    private void Add(long folder, byte[] raw, bool read, bool flagged, DateTime? received)
    {
        if (!_existing.TryGetValue(folder, out var existing))
            _existing[folder] = existing = store.Messages(user.Id, folder).Select(m => Key(m)).ToHashSet();
        if (_full || store.IsOverQuota(user))
        {
            _full = true;
            return;
        }
        var id = store.AddMessage(user.Id, folder, raw, read, received);
        // A message is a duplicate if one with the same subject, sender, time and size was there already.
        if (received is not null && !existing.Add(Key(store.GetMessage(user.Id, id)!)))
        {
            store.DiscardMessage(user.Id, id);
            _result.Duplicates++;
            return;
        }
        if (flagged) store.SetFlagged(user.Id, id, true);
        _result.Imported++;
    }

    private static (string, string, long, int) Key(MessageInfo m) => (m.Subject, m.From, m.ReceivedTicks / TimeSpan.TicksPerSecond, m.Size);
}
