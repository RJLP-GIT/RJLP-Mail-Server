using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed partial class MapiTests
{
    // The worked example in MS-OXRTFCP 3.1.
    [Fact]
    public void ReadsCompressedRichText()
    {
        var data = Convert.FromHexString(
            "2d0000002b0000004c5a4675f1c5c7a703000a007263706731323542320af32068656c090020627705b06c647d0a800fa0");
        var rtf = RichText.Decompress(data);
        Assert.Equal("{\\rtf1\\ansi\\ansicpg1252\\pard hello world}\r\n", rtf);
        Assert.Equal("hello world", RichText.ToPlain(rtf).Trim());
        Assert.Equal("", RichText.Decompress([1, 2, 3]));
    }

    [Fact]
    public async Task CopiesAMessageForOutlook()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var inbox = server.Store.FolderOfType(server.User("alice").Id, FolderType.Inbox);
        var values = new MapiWriter().U16(1).U32(SubjectTag).Unicode("Copied");

        // CreateMessage, SetProperties, FastTransferSourceCopyTo, FastTransferSourceGetBuffer.
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x06).U8(0).U8(0).U8(1).U16(0x0FFF).U64(MapiMailbox.FolderId(inbox.Id)).U8(0)
            .U8(0x0A).U8(0).U8(1).U16(values.Length).Bytes(values.ToArray())
            .U8(0x4D).U8(0).U8(1).U8(2).U8(0).U32(0).U8(1).U16(0)
            .U8(0x4E).U8(0).U8(2).U16(4000)
            .ToArray(), logon, None, None);
        Answer(r, 0x06, 1);
        r.U8();
        Answer(r, 0x0A, 1);
        r.U16();
        Answer(r, 0x4D, 2);
        Answer(r, 0x4E, 2);
        Assert.Equal(3, r.U16()); // the whole stream
        r.Bytes(5);
        var stream = r.Bytes(r.U16());
        Assert.Contains("Copied", System.Text.Encoding.Unicode.GetString(stream));
    }

    [Fact]
    public async Task CopiesAFolderWithWhatIsInIt()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var alice = server.User("alice").Id;
        var inbox = server.Store.FolderOfType(alice, FolderType.Inbox);
        var child = server.Store.CreateFolder(alice, inbox.Id, "Projects");
        await SaveNewAsync(outlook, logon, inbox.Id, new MapiWriter().U16(1).U32(SubjectTag).Unicode("Inside"));
        await SaveNewAsync(outlook, logon, child, new MapiWriter().U16(1).U32(SubjectTag).Unicode("Deeper"));

        // OpenFolder, FastTransferSourceCopyTo, FastTransferSourceGetBuffer.
        var (r, _) = await outlook.RunAsync(new MapiWriter()
            .U8(0x02).U8(0).U8(0).U8(1).U64(MapiMailbox.FolderId(inbox.Id)).U8(0)
            .U8(0x4D).U8(0).U8(1).U8(2).U8(0).U32(0).U8(1).U16(0)
            .U8(0x4E).U8(0).U8(2).U16(0x7000)
            .ToArray(), logon, None, None);
        Answer(r, 0x02, 1);
        r.Bytes(2);
        Answer(r, 0x4D, 2);
        Answer(r, 0x4E, 2);
        Assert.Equal(3, r.U16());
        r.Bytes(5);
        var stream = r.Bytes(r.U16()).AsSpan().ToArray();
        foreach (var expected in new[] { "Inside", "Projects", "Deeper" })
            Assert.True(stream.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(expected)) >= 0, expected);
    }
}
