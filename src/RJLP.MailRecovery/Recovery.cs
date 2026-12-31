using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RJLP.MailServer.Admin;
using RJLP.MailServer.Dav;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailRecovery;

/// <summary>Where one chosen mailbox is to go: its address on the server being recovered to.</summary>
public sealed record Target(long User, string? Address);

/// <summary>A request to put what was chosen back onto a server.</summary>
public sealed record RecoverRequest(
    string? Server, string? Name, string? Password, string? Code, string? Trust,
    string? NewPassword, string? Under, List<Pick>? Picks, List<Target>? Targets);

/// <summary>
/// Sends chosen mail, contacts, calendars, tasks and notes to a server through its administration interface.
/// What is already there is left alone, so a run can safely be repeated.
/// </summary>
internal sealed class Recovery(Source source, RecoverRequest request, ServerClient server)
{
    private const int BatchBytes = 40 * 1024 * 1024, BatchMessages = 250;
    private readonly Lock _gate = new();
    private readonly List<string> _log = [];
    private readonly CancellationTokenSource _cancel = new();
    private int _done, _total, _failed;
    private string _step = "Signing in";

    public bool Finished { get; private set; }

    public object Status()
    {
        lock (_gate) return new { step = _step, done = _done, total = _total, failed = _failed, finished = Finished, log = _log.ToList() };
    }

    public void Cancel()
    {
        if (!Finished) _cancel.Cancel();
    }

    private void Say(string line)
    {
        lock (_gate) _log.Add(line);
    }

    /// <summary>Signs in, so that a wrong password or certificate is reported before anything starts.</summary>
    public async Task SignIn()
    {
        await server.Post("/api/login", new { name = request.Name, password = request.Password, code = request.Code }, _cancel.Token);
    }

    public async Task Run()
    {
        try
        {
            var picks = request.Picks ?? [];
            _total = picks.Sum(Count);
            foreach (var pick in picks)
            {
                _cancel.Token.ThrowIfCancellationRequested();
                var user = source.User(pick.User);
                var address = request.Targets?.FirstOrDefault(t => t.User == pick.User)?.Address?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(address)) address = user.Email;
                _step = $"Recovering {user.Email}";
                try { await Mailbox(pick, user, address); }
                catch (ServerRefused e)
                {
                    _failed++;
                    Say($"{user.Email}: {e.Message}");
                }
            }
            _step = _failed == 0 ? "Done" : "Done, with problems";
        }
        catch (OperationCanceledException) { _step = "Stopped"; }
        catch (Exception e)
        {
            Say(e.Message);
            _step = "Stopped by a problem";
        }
        finally
        {
            Finished = true;
            server.Dispose();
        }
    }

    private int Count(Pick pick)
    {
        var filter = pick.Filter();
        var total = 0;
        foreach (var folder in source.Store.Folders(pick.User))
        {
            var take = filter is null ? _ => true : filter(folder);
            if (take is null) continue;
            total += FolderType.KindOf(folder.Type) == FolderKind.Mail
                ? source.Store.Messages(pick.User, folder.Id).Count(m => take(m.Id))
                : source.Store.Items(pick.User, folder.Id).Count(i => take(i.Id));
        }
        return total;
    }

    private async Task Mailbox(Pick pick, User user, string address)
    {
        // On a server with several sites, work in the one the address belongs to.
        await ChooseSite(address);
        var id = await FindMailbox(address);
        if (id is null)
        {
            if (string.IsNullOrEmpty(request.NewPassword))
                throw new ServerRefused($"the server has no mailbox {address}. Make it there, or give a password here for new mailboxes.");
            var made = await server.Post("/api/users",
                new { email = address, displayName = user.DisplayName, password = request.NewPassword, quotaMb = 0 }, _cancel.Token);
            id = made.GetProperty("id").GetInt64();
            Say($"{address}: mailbox made.");
        }

        var filter = pick.Filter();
        var folders = source.Store.Folders(user.Id);
        var mail = new List<(Folder, MessageInfo)>();
        foreach (var folder in folders)
        {
            var take = filter is null ? _ => true : filter(folder);
            if (take is null) continue;
            if (FolderType.KindOf(folder.Type) == FolderKind.Mail)
                mail.AddRange(source.Store.Messages(user.Id, folder.Id).Where(m => take(m.Id)).Select(m => (folder, m)));
            else await Items(user, address, id.Value, folder, take);
        }
        await Mail(user, address, id.Value, folders, mail);
    }

    private async Task ChooseSite(string address)
    {
        JsonElement list;
        try { list = await server.Get("/api/sites", _cancel.Token); }
        catch (ServerRefused) { return; } // an administrator of one site is already in it
        var domain = address[(address.LastIndexOf('@') + 1)..];
        var site = "";
        foreach (var entry in list.GetProperty("sites").EnumerateArray())
            if (domain.Equals(entry.GetProperty("domain").GetString(), StringComparison.OrdinalIgnoreCase))
                site = entry.GetProperty("id").GetString()!;
        await server.Post("/api/sites/select", new { id = site }, _cancel.Token);
    }

    private async Task<long?> FindMailbox(string address)
    {
        foreach (var entry in (await server.Get("/api/users", _cancel.Token)).EnumerateArray())
            if (address.Equals(entry.GetProperty("email").GetString(), StringComparison.OrdinalIgnoreCase))
                return entry.GetProperty("id").GetInt64();
        return null;
    }

    // Messages travel in archives whose folders the server's importer recreates.
    private async Task Mail(User user, string address, long id, List<Folder> folders, List<(Folder Folder, MessageInfo Message)> mail)
    {
        static string Part(string name) => name.Replace('/', ' ').Replace('\\', ' ');
        string PathOf(Folder folder, int depth = 0) =>
            (depth < 15 && folders.FirstOrDefault(f => f.Id == folder.ParentId) is { } parent ? PathOf(parent, depth + 1) + "/" : "") +
            Part(folder.Name);
        var under = Part(request.Under?.Trim() ?? "");

        int added = 0, there = 0, failed = 0;
        for (var next = 0; next < mail.Count;)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            var file = Path.Combine(source.Folder, "send.zip");
            var batch = 0;
            long bytes = 0;
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
                while (next < mail.Count && batch < BatchMessages && bytes < BatchBytes)
                {
                    var (folder, message) = mail[next++];
                    try
                    {
                        if (source.Store.GetRaw(user.Id, message.Id) is not { } raw) continue;
                        var path = (under.Length > 0 ? under + "/" : "") + PathOf(folder);
                        using var entry = zip.CreateEntry($"{path}/{message.Id}.eml", CompressionLevel.Fastest).Open();
                        entry.Write(raw);
                        bytes += raw.Length;
                        batch++;
                    }
                    catch (SqliteException e)
                    {
                        failed++;
                        Say($"{user.Email}, message {message.Id} cannot be read: {e.Message}");
                    }
                }
            if (batch > 0)
            {
                await using var body = File.OpenRead(file);
                var result = await server.Upload($"/api/users/{id}/import?name=recovery.zip", body, _cancel.Token);
                added += result.GetProperty("imported").GetInt32();
                there += result.GetProperty("duplicates").GetInt32();
                failed += result.GetProperty("failed").GetInt32() + result.GetProperty("skipped").GetInt32();
                foreach (var note in result.GetProperty("notes").EnumerateArray()) Say($"{address}: {note.GetString()}");
                _done += batch;
            }
            File.Delete(file);
        }
        if (mail.Count > 0) Say($"{address}: {added} message(s) added, {there} already there, {failed} not recovered.");
        if (failed > 0) _failed++;
    }

    // Contacts, calendars, tasks and notes go into the folder of the same name, or the standard one.
    private async Task Items(User user, string address, long id, Folder folder, Func<long, bool> take)
    {
        var items = source.Store.Items(user.Id, folder.Id).Where(i => take(i.Id)).ToList();
        if (items.Count == 0) return;
        var kind = FolderType.KindOf(folder.Type);
        var target = await TargetFolder(id, folder, kind);

        var known = new HashSet<(string, string)>();
        if (kind == FolderKind.Notes)
            foreach (var entry in (await server.Get($"/api/folders/{target}/items", _cancel.Token)).EnumerateArray())
            {
                var data = entry.GetProperty("data");
                known.Add((data.GetProperty("subject").GetString() ?? "", data.GetProperty("text").GetString() ?? ""));
            }

        int added = 0, there = 0, failed = 0;
        foreach (var item in items)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            try
            {
                var fields = PimData.Parse(item.Data);
                var uid = $"{user.Id}-{item.Id}";
                if (kind == FolderKind.Notes)
                {
                    var note = PimForms.ReadNote(fields);
                    if (!known.Add((note.Subject ?? "", note.Text ?? ""))) there++;
                    else
                    {
                        await server.Post($"/api/folders/{target}/items", new { subject = note.Subject, text = note.Text }, _cancel.Token);
                        added++;
                    }
                }
                else
                {
                    var (name, text) = kind switch
                    {
                        FolderKind.Contacts => ("contact.vcf", DavConvert.WriteContact(fields, uid)),
                        FolderKind.Calendar => ("event.ics", DavConvert.WriteEvent(fields, uid)),
                        _ => ("task.ics", DavConvert.WriteTask(fields, uid))
                    };
                    var result = await server.Post($"/api/folders/{target}/import",
                        new { name, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) }, _cancel.Token);
                    added += result.GetProperty("added").GetInt32();
                    there += result.GetProperty("duplicates").GetInt32();
                    failed += result.GetProperty("failed").GetInt32();
                }
            }
            catch (Exception e) when (e is ServerRefused or ArgumentException or FormatException or InvalidDataException)
            {
                failed++;
                Say($"{address}, {folder.Name}, entry {item.Id}: {e.Message}");
            }
            _done++;
        }
        Say($"{address}, {folder.Name}: {added} added, {there} already there, {failed} not recovered.");
        if (failed > 0) _failed++;
    }

    private async Task<long> TargetFolder(long id, Folder folder, FolderKind kind)
    {
        var wanted = kind.ToString().ToLowerInvariant();
        var there = (await server.Get($"/api/users/{id}/folders", _cancel.Token)).EnumerateArray().ToList();
        long? Find(Func<JsonElement, bool> test) => there
            .Where(f => f.GetProperty("kind").GetString() == wanted && test(f))
            .Select(f => (long?)f.GetProperty("id").GetInt64()).FirstOrDefault();

        if (Find(f => folder.Name.Equals(f.GetProperty("name").GetString(), StringComparison.OrdinalIgnoreCase)) is { } same) return same;
        if (!FolderType.IsUserCreated(folder.Type) && Find(f => f.GetProperty("standard").GetBoolean()) is { } standard) return standard;
        try { return await Make(folder.Name); }
        catch (ServerRefused) { return await Make(folder.Name + " (recovered)"); }

        async Task<long> Make(string name) =>
            (await server.Post($"/api/users/{id}/folders", new { name, kind = wanted }, _cancel.Token)).GetProperty("id").GetInt64();
    }
}
