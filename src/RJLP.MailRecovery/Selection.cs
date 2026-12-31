using System.IO.Compression;
using RJLP.MailServer.Backup;
using RJLP.MailServer.Storage;

namespace RJLP.MailRecovery;

/// <summary>Some messages or items of one folder.</summary>
public sealed record FolderItems(long Folder, List<long>? Ids);

/// <summary>What was chosen from one mailbox: all of it, or some folders and some single entries.</summary>
public sealed record Pick(long User, bool All, List<long>? Folders, List<FolderItems>? Items)
{
    /// <summary>The filter the export takes, or null for the whole mailbox.</summary>
    public Func<Folder, Func<long, bool>?>? Filter()
    {
        if (All) return null;
        var folders = (Folders ?? []).ToHashSet();
        var items = (Items ?? []).ToDictionary(i => i.Folder, i => (i.Ids ?? []).ToHashSet());
        return folder => folders.Contains(folder.Id) ? _ => true
            : items.TryGetValue(folder.Id, out var ids) ? ids.Contains : null;
    }
}

internal static class Zip
{
    /// <summary>Writes what was chosen, one top folder per mailbox, without encryption.</summary>
    public static void Write(Source source, IReadOnlyList<Pick> picks, Stream output)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var problems = new List<string>();
        foreach (var pick in picks)
        {
            var user = source.User(pick.User);
            MailboxExport.Write(zip, source.Store, user, MailboxExport.Clean(user.Email) + "/", pick.Filter(), problems);
        }
        if (problems.Count == 0) return;
        using var report = new StreamWriter(zip.CreateEntry("NOT-RECOVERED.txt").Open());
        report.WriteLine("These could not be read from the database:");
        foreach (var problem in problems) report.WriteLine(problem);
    }
}
