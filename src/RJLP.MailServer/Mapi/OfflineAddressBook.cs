using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Mapi;

/// <summary>
/// The offline address book Outlook keeps a copy of (MS-OXOAB version 4, served as MS-OXWOAB describes): a
/// manifest, one list of everyone, and an empty display template. No differential files are offered, so a
/// change makes Outlook fetch the whole list again. The files use LZX's container with the data stored as is.
/// </summary>
public static class OfflineAddressBook
{
    private const string Name = "\\Global Address List";
    private const int BlockSize = 0x40000;

    // Property tags, with the flags of OAB_META_DATA: 1 is searched by name, 2 is the key.
    private static readonly (uint Tag, uint Flags)[] HeaderProperties =
        [(0x6800001F, 0), (0x6804001E, 0), (0x68010003, 0), (0x6802001E, 0)];

    private static readonly (uint Tag, uint Flags)[] Properties =
    [
        (0x3003001E, 2), (0x39FE001F, 2), (0x3001001F, 1), (0x0FFE0003, 0), (0x39000003, 0),
        (0x3A00001F, 1), (0x3A06001F, 0), (0x3A11001F, 1), (0x3A17001F, 0), (0x3A18001F, 0),
        (0x3A16001F, 0), (0x3A19001F, 0), (0x3A08001F, 0), (0x800F101F, 0)
    ];

    private static readonly object Numbering = new();

    /// <summary>One file as the manifest describes it.</summary>
    public sealed record OabFile(string Name, byte[] Data, int UncompressedSize);

    /// <summary>The manifest and the two files it names, as things stand now.</summary>
    public sealed record Book(Guid Id, int Sequence, byte[] Manifest, OabFile Full, OabFile Template);

    /// <summary>The identifier of this server's address list, made the first time it is asked for.</summary>
    public static Guid Id(MailStore store)
    {
        lock (Numbering)
        {
            if (Guid.TryParse(store.GetMeta("oab-id"), out var id)) return id;
            id = Guid.NewGuid();
            store.SetMeta("oab-id", id.ToString());
            return id;
        }
    }

    public static Book Build(MailStore store)
    {
        var id = Id(store);
        var records = Records(store);

        // The number goes up only when the contents change, so Outlook downloads only then.
        var hash = Convert.ToHexString(SHA256.HashData(records.SelectMany(r => r).ToArray()));
        int sequence;
        lock (Numbering)
        {
            var parts = (store.GetMeta("oab-state") ?? "").Split(' ');
            sequence = int.TryParse(parts[0], out var last) ? last : 0;
            if (parts.Length != 2 || parts[1] != hash)
            {
                sequence++;
                store.SetMeta("oab-state", $"{sequence} {hash}");
            }
        }

        var full = Compressed($"{id}-data-{sequence}.lzx", FullDetails(id, sequence, records));
        var template = Compressed($"{id}-lng0409-1.lzx", TemplateData());
        static string Described(OabFile f) =>
            $"size='{f.Data.Length}' uncompressedsize='{f.UncompressedSize}' SHA='{Convert.ToHexString(SHA1.HashData(f.Data)).ToLowerInvariant()}'";
        var manifest = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<OAB>\r\n" +
            $"<OAL id='{id}' dn='/' name='{Name}'>\r\n" +
            $"<Full seq='{sequence}' ver='32' {Described(full)}>{full.Name}</Full>\r\n" +
            $"<Template seq='1' ver='7' {Described(template)} langid='0409' type='windows'>{template.Name}</Template>\r\n" +
            "</OAL>\r\n</OAB>\r\n");
        return new Book(id, sequence, manifest, full, template);
    }

    /// <summary>Answers GET /OAB/{id}/{file}.</summary>
    public static async Task HandleAsync(HttpContext http, ServerOptions options, Authenticator auth, MailStore store,
        string list, string file)
    {
        if (!options.Mapi.Enabled || !options.Mapi.OfflineAddressBook)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // Outlook sends no Origin. A web page using a browser's remembered password would.
        if (http.Request.Headers.Origin.Count > 0)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (await EasEndpoint.AuthenticateAsync(http, options, auth, Protocol.Imap, "Outlook") is null) return;

        var book = Guid.TryParse(list, out var asked) && asked == Id(store) ? Build(store) : null;
        var (data, type) = book is null ? (null, "")
            : file.Equals("oab.xml", StringComparison.OrdinalIgnoreCase) ? (book.Manifest, "text/xml")
            : file == book.Full.Name ? (book.Full.Data, "application/octet-stream")
            : file == book.Template.Name ? (book.Template.Data, "application/octet-stream")
            : (null, "");
        if (data is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        http.Response.ContentType = type;
        http.Response.ContentLength = data.Length;
        if (HttpMethods.IsGet(http.Request.Method)) await http.Response.Body.WriteAsync(data, http.RequestAborted);
    }

    // ---- the list ----

    private static List<byte[]> Records(MailStore store)
    {
        var profiles = store.Profiles();
        var company = store.Organization().Company;
        var aliases = store.Aliases().ToLookup(a => a.Email, a => a.Alias, StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string Name, byte[] Record)>();
        foreach (var user in store.Users().Where(u => u.Enabled))
        {
            var person = profiles.GetValueOrDefault(user.Id) ?? new Profile();
            entries.Add((user.DisplayName, Record(Properties,
            [
                MapiMailbox.DnOf(user.Email), user.Email, user.DisplayName, 6, 0,
                user.Email.Split('@')[0], person.FirstName, person.LastName, person.JobTitle, person.Department,
                company, person.Office, person.Phone,
                new[] { "SMTP:" + user.Email }.Concat(aliases[user.Email].Select(a => "smtp:" + a)).ToArray()
            ])));
        }
        foreach (var group in store.Groups())
            if (group.Address is { Length: > 0 } address)
                entries.Add((group.Name, Record(Properties,
                [
                    MapiMailbox.DnOf(address), address, group.Name, 8, 1,
                    address.Split('@')[0], "", "", "", "", "", "", "", new[] { "SMTP:" + address }
                ])));
        return [.. entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Record)];
    }

    private static byte[] FullDetails(Guid id, int sequence, List<byte[]> records)
    {
        var body = new MemoryStream();
        var table = new MemoryStream();
        foreach (var properties in new[] { HeaderProperties, Properties })
        {
            U32(table, (uint)properties.Length);
            foreach (var (tag, flags) in properties)
            {
                U32(table, tag);
                U32(table, flags);
            }
        }
        U32(body, (uint)table.Length + 4);
        table.WriteTo(body);
        body.Write(Record(HeaderProperties, [Name, "/", sequence, id.ToString()]));
        foreach (var record in records) body.Write(record);

        var rest = body.ToArray();
        var file = new MemoryStream();
        U32(file, 0x20);
        U32(file, Crc(rest));
        U32(file, (uint)records.Count);
        file.Write(rest);
        return file.ToArray();
    }

    // No display templates of its own: Outlook's built-in ones are used. Seven empty template entries, an empty
    // table of named properties and no templates for new addresses.
    private static byte[] TemplateData()
    {
        var file = new MemoryStream();
        U32(file, 7);
        U32(file, 0);
        U32(file, 0);
        file.Write(new byte[7 * 8 * 4 + 16 + 4]);
        return file.ToArray();
    }

    // ---- encoding ----

    // cbSize, a bit for each property that is present (first property in the high bit), then their values.
    private static byte[] Record((uint Tag, uint Flags)[] properties, object[] values)
    {
        var present = new byte[(properties.Length + 7) / 8];
        var data = new MemoryStream();
        for (var i = 0; i < properties.Length; i++)
        {
            switch (values[i])
            {
                case int number: Number(data, (uint)number); break;
                case string { Length: > 0 } text: Text(data, text); break;
                case string[] { Length: > 0 } many:
                    Number(data, (uint)many.Length);
                    foreach (var one in many) Text(data, one);
                    break;
                default: continue; // empty values are left out
            }
            present[i / 8] |= (byte)(0x80 >> (i % 8));
        }
        var record = new MemoryStream();
        U32(record, (uint)(4 + present.Length + data.Length));
        record.Write(present);
        data.WriteTo(record);
        return record.ToArray();
    }

    // Up to 127 in one byte; larger numbers say how many bytes follow.
    private static void Number(Stream to, uint value)
    {
        if (value <= 127)
        {
            to.WriteByte((byte)value);
            return;
        }
        var count = value <= 0xFF ? 1 : value <= 0xFFFF ? 2 : value <= 0xFFFFFF ? 3 : 4;
        to.WriteByte((byte)(0x80 + count));
        for (var i = 0; i < count; i++) to.WriteByte((byte)(value >> (8 * i)));
    }

    private static void Text(Stream to, string text)
    {
        to.Write(Encoding.UTF8.GetBytes(text.Replace("\0", "")));
        to.WriteByte(0);
    }

    private static void U32(Stream to, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        to.Write(bytes);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (uint)i;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>The CRC these files use: seeded with all ones and, unlike the usual CRC-32, not inverted at the end.</summary>
    public static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    // LZX_HDR, then blocks marked as not compressed (MS-OXOAB 2.11).
    private static OabFile Compressed(string name, byte[] data)
    {
        var file = new MemoryStream();
        U32(file, 3);
        U32(file, 1);
        U32(file, BlockSize);
        U32(file, (uint)data.Length);
        for (var at = 0; at < data.Length; at += BlockSize)
        {
            var block = data.AsSpan(at, Math.Min(BlockSize, data.Length - at));
            U32(file, 0);
            U32(file, (uint)block.Length);
            U32(file, (uint)block.Length);
            U32(file, Crc(block));
            file.Write(block);
        }
        return new OabFile(name, file.ToArray(), data.Length);
    }
}
