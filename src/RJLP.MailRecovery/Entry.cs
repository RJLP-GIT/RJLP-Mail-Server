using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailRecovery;

/// <summary>One line of a folder's listing.</summary>
public sealed record Entry(long Id, string Title, string Detail, DateTime? When, int? Size)
{
    public static Entry Of(Folder folder, PimItem item)
    {
        try
        {
            var fields = PimData.Parse(item.Data);
            switch (FolderType.KindOf(folder.Type))
            {
                case FolderKind.Calendar:
                    var e = PimForms.ReadEvent(fields);
                    return new(item.Id, e.Subject ?? "", e.Location ?? "", e.Start, null);
                case FolderKind.Contacts:
                    var c = PimForms.ReadContact(fields);
                    var name = $"{c.FirstName} {c.LastName}".Trim();
                    return new(item.Id, name.Length > 0 ? name : c.Company ?? "", c.Email ?? "", null, null);
                case FolderKind.Tasks:
                    var t = PimForms.ReadTask(fields);
                    return new(item.Id, t.Subject ?? "", t.Complete ? "Done" : t.DueDate is null ? "" : "Due " + t.DueDate, null, null);
                default:
                    var n = PimForms.ReadNote(fields);
                    return new(item.Id, n.Subject ?? "", n.Text is { Length: > 100 } text ? text[..100] : n.Text ?? "", null, null);
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentException)
        {
            return new(item.Id, "(cannot be read)", "", null, null);
        }
    }
}
