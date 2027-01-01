using RJLP.MailServer.Mapi;
using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed partial class MapiTests
{
    [Fact]
    public async Task TellsOutlookWhatChanged()
    {
        await using var server = await StartAsync();
        using var outlook = new Outlook(server);
        var (logon, _) = await LogonAsync(outlook);
        var alice = server.User("alice").Id;
        var inbox = server.Store.FolderOfType(alice, FolderType.Inbox).Id;

        // RegisterNotification for everything in the mailbox.
        var (r, handles) = await outlook.RunAsync(new MapiWriter()
            .U8(0x29).U8(0).U8(0).U8(1).U16(0x00FE).U8(1).ToArray(), logon, None);
        Answer(r, 0x29, 1);
        var sink = handles[1];

        var message = server.Store.AddMessage(alice, inbox, TestServer.Message("News"));
        var (n, _) = await outlook.RunAsync([], logon);
        var id = MapiMailbox.IdFor(MailStore.MapiMessageKind, message, 0);
        var folder = MapiMailbox.FolderId(inbox);

        // NewMail, ObjectCreated, then the folder with its new counts.
        Assert.Equal((0x2A, sink, 0, 0x8002), (n.U8(), n.U32(), n.U8(), (int)n.U16()));
        Assert.Equal((folder, id), (n.U64(), n.U64()));
        Assert.Equal(0u, n.U32());
        n.U8();
        Assert.Equal("IPM.Note", n.Ascii());
        Assert.Equal((0x2A, sink, 0, 0x8004), (n.U8(), n.U32(), n.U8(), (int)n.U16()));
        Assert.Equal((folder, id, 0), (n.U64(), n.U64(), (int)n.U16()));
        Assert.Equal((0x2A, sink, 0, 0x3010), (n.U8(), n.U32(), n.U8(), (int)n.U16()));
        Assert.Equal((folder, 0), (n.U64(), (int)n.U16()));
        Assert.Equal((1u, 1u), (n.U32(), n.U32()));
        Assert.Equal(0, n.Remaining);

        server.Store.DeleteMessage(alice, message);
        var (d, _) = await outlook.RunAsync([], logon);
        Assert.Equal((0x2A, sink, 0, 0x8008), (d.U8(), d.U32(), d.U8(), (int)d.U16()));
        Assert.Equal((folder, id), (d.U64(), d.U64()));

        var (quiet, _) = await outlook.RunAsync([], logon);
        Assert.Equal(0, quiet.Remaining);
    }
}
