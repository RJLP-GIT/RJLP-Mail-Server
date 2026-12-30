using System.Globalization;
using System.Text;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;
using RJLP.MailServer.Wbxml;

namespace RJLP.MailServer.Admin;

/// <summary>What an import did.</summary>
public sealed record PimImportResult(int Added, int Duplicates, int Failed);

/// <summary>Reads contacts from .vcf and .csv files, and appointments and tasks from .ics files.</summary>
public static class PimImporter
{
    private const int Most = 10_000;

    /// <summary>Adds what the file holds to a folder. Entries already there are left alone.</summary>
    public static PimImportResult Run(MailStore store, Folder folder, string extension, string text)
    {
        var kind = FolderType.KindOf(folder.Type);
        var owner = store.GetUser(folder.UserId)!;
        text = text.TrimStart('\uFEFF');
        IEnumerable<Func<List<WbxmlNode>>> entries = (kind, extension) switch
        {
            (FolderKind.Contacts, ".vcf") => Cards(text),
            (FolderKind.Contacts, ".csv") => Rows(text),
            (FolderKind.Calendar, ".ics") => Components(text, "VEVENT", c => DavConvert.ReadEvent(c, owner, [])),
            (FolderKind.Tasks, ".ics") => Components(text, "VTODO", c => DavConvert.ReadTask(c, [])),
            _ => throw new ArgumentException("Choose a .vcf or .csv file for contacts, or an .ics file for a calendar or task list.")
        };

        var known = store.Items(folder.UserId, folder.Id).Select(i => Identity(kind, PimData.Parse(i.Data))).ToHashSet();
        int added = 0, duplicates = 0, failed = 0;
        foreach (var entry in entries.Take(Most))
        {
            try
            {
                var fields = entry();
                if (!known.Add(Identity(kind, fields))) { duplicates++; continue; }
                store.AddItem(folder.UserId, folder.Id, PimData.Serialize(fields));
                added++;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { failed++; }
        }
        if (added + duplicates + failed == 0) throw new ArgumentException("Nothing to import was found in that file.");
        return new PimImportResult(added, duplicates, failed);
    }

    // What makes two entries the same one.
    private static string Identity(FolderKind kind, List<WbxmlNode> fields)
    {
        string V(string name) => fields.FirstOrDefault(f => f.Name == name)?.Value?.Trim().ToLowerInvariant() ?? "";
        return kind switch
        {
            FolderKind.Calendar => V("Calendar:Subject") + "|" + V("Calendar:StartTime"),
            FolderKind.Tasks => V("Tasks:Subject") + "|" + V("Tasks:DueDate"),
            _ => string.Join('|', V("Contacts:FirstName"), V("Contacts:LastName"), V("Contacts:CompanyName"), V("Contacts:Email1Address"),
                V("Contacts:MobilePhoneNumber"))
        };
    }

    private static IEnumerable<Func<List<WbxmlNode>>> Cards(string text)
    {
        var block = new StringBuilder();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)) block.Clear();
            block.Append(line).Append('\n');
            if (!line.StartsWith("END:VCARD", StringComparison.OrdinalIgnoreCase)) continue;
            var card = block.ToString();
            block.Clear();
            yield return () => Named(DavConvert.ReadContact(VObject.Parse(card) ?? throw new FormatException(), []));
        }
    }

    // Phones sort and show contacts by FileAs.
    private static List<WbxmlNode> Named(List<WbxmlNode> fields)
    {
        string V(string name) => fields.FirstOrDefault(f => f.Name == "Contacts:" + name)?.Value ?? "";
        if (V("FileAs").Length > 0) return fields;
        var name = string.Join(", ", new[] { V("LastName"), V("FirstName") }.Where(s => s.Length > 0));
        if (name.Length == 0) name = V("CompanyName").Length > 0 ? V("CompanyName") : V("Email1Address");
        if (name.Length == 0) throw new ArgumentException("A contact without a name.");
        fields.Add(new WbxmlNode("Contacts:FileAs", name));
        return fields;
    }

    // Each appointment (with its changed occurrences) or task becomes its own calendar object.
    private static IEnumerable<Func<List<WbxmlNode>>> Components(string text, string type, Func<VObject, List<WbxmlNode>> read)
    {
        var calendar = VObject.Parse(text) ?? throw new ArgumentException("That is not a calendar file.");
        var zones = calendar.Children.Where(c => c.Name == "VTIMEZONE").ToList();
        foreach (var group in calendar.Children.Where(c => c.Name == type).GroupBy(c => c.Text("UID") is { Length: > 0 } uid ? uid : Guid.NewGuid().ToString()))
        {
            var single = new VObject("VCALENDAR");
            single.Children.AddRange(zones);
            single.Children.AddRange(group);
            yield return () => read(single);
        }
    }

    // Column names used by Outlook, Google Contacts and spreadsheets made by hand.
    private static readonly (string Field, string[] Columns)[] CsvColumns =
    [
        ("FirstName", ["first name", "given name", "firstname"]), ("LastName", ["last name", "family name", "lastname", "surname"]),
        ("MiddleName", ["middle name"]), ("CompanyName", ["company", "organization 1 - name", "organization name", "organisation"]),
        ("JobTitle", ["job title", "organization 1 - title", "organization title"]),
        ("Email1Address", ["e-mail address", "email", "e-mail 1 - value", "email address"]),
        ("Email2Address", ["e-mail 2 address", "e-mail 2 - value"]), ("MobilePhoneNumber", ["mobile phone", "mobile", "phone 1 - value"]),
        ("BusinessPhoneNumber", ["business phone", "work phone"]), ("HomePhoneNumber", ["home phone", "phone"]),
        ("HomeAddressStreet", ["home street", "street", "address 1 - street"]), ("HomeAddressCity", ["home city", "city", "address 1 - city"]),
        ("HomeAddressState", ["home state", "state", "address 1 - region"]),
        ("HomeAddressPostalCode", ["home postal code", "postal code", "zip", "address 1 - postal code"]),
        ("HomeAddressCountry", ["home country", "home country/region", "country", "address 1 - country"])
    ];

    private static IEnumerable<Func<List<WbxmlNode>>> Rows(string text)
    {
        var rows = Csv(text).GetEnumerator();
        if (!rows.MoveNext()) yield break;
        var header = rows.Current.Select(h => h.Trim().ToLowerInvariant()).ToList();
        var columns = CsvColumns.Select(c => (c.Field, Index: c.Columns.Select(name => header.IndexOf(name)).FirstOrDefault(i => i >= 0, -1)))
            .Where(c => c.Index >= 0).ToList();
        var full = header.IndexOf("name");
        if (columns.Count == 0 && full < 0) throw new ArgumentException("The first line should name the columns, such as First Name, Last Name, Email.");
        while (rows.MoveNext())
        {
            var row = rows.Current;
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            yield return () =>
            {
                var fields = columns.Where(c => c.Index < row.Count && row[c.Index].Trim().Length > 0)
                    .Select(c => new WbxmlNode("Contacts:" + c.Field, row[c.Index].Trim())).ToList();
                if (full >= 0 && full < row.Count && !fields.Any(f => f.Name is "Contacts:FirstName" or "Contacts:LastName"))
                    fields.Add(new WbxmlNode("Contacts:LastName", row[full].Trim()));
                return Named(fields);
            };
        }
    }

    private static IEnumerable<List<string>> Csv(string text)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n')
            {
                row.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                yield return row;
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length == 0 && row.Count == 0) yield break;
        row.Add(field.ToString().TrimEnd('\r'));
        yield return row;
    }
}
