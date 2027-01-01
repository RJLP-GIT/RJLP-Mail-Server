using RJLP.MailServer;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Wbxml;

namespace MailServerTests;

public class CodecTests
{
    // FolderSync request with SyncKey 0, byte for byte as phones send it.
    private static readonly byte[] FolderSync = [0x03, 0x01, 0x6A, 0x00, 0x00, 0x07, 0x56, 0x52, 0x03, 0x30, 0x00, 0x01, 0x01];

    [Fact]
    public void EncodesKnownDocument() => Assert.Equal(FolderSync, WbxmlCodec.Encode(
        new WbxmlNode("FolderHierarchy:FolderSync", new WbxmlNode("FolderHierarchy:SyncKey", "0"))));

    [Fact]
    public void DecodesKnownDocument()
    {
        var node = WbxmlCodec.Decode(FolderSync);
        Assert.Equal("FolderHierarchy:FolderSync", node.Name);
        Assert.Equal("0", node.Str("FolderHierarchy:SyncKey"));
    }

    [Fact]
    public void RoundTripsOpaqueUnicodeAndPageSwitches()
    {
        var blob = Enumerable.Range(0, 70_000).Select(i => (byte)i).ToArray();
        var node = WbxmlCodec.Decode(WbxmlCodec.Encode(new WbxmlNode("ComposeMail:SendMail",
            new WbxmlNode("ComposeMail:Mime", blob),
            new WbxmlNode("Email:Subject", "Grüße 📧"),
            new WbxmlNode("ComposeMail:SaveInSentItems"))));
        Assert.Equal(blob, node.Child("ComposeMail:Mime")!.Opaque);
        Assert.Equal("Grüße 📧", node.Str("Email:Subject"));
        Assert.True(node.Has("ComposeMail:SaveInSentItems"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("03016A")]
    [InlineData("03016A000007564C")]              // truncated
    [InlineData("03016A000045C3FFFFFFFF7F")]      // absurd opaque length
    [InlineData("03016A0000010101")]              // END without element
    [InlineData("03016A0000FF")]                  // attributes
    public void RejectsMalformedInput(string hex) =>
        Assert.Throws<WbxmlException>(() => WbxmlCodec.Decode(Convert.FromHexString(hex)));

    [Fact]
    public void DecodesBase64QueryString()
    {
        byte[] data = [141, 9, 0x09, 0x04, 2, 0xAB, 0xCD, 4, 0x39, 0x30, 0, 0, 2, (byte)'W', (byte)'P', 8, 1, (byte)'a'];
        var query = EasQuery.Decode(data);
        Assert.Equal("14.1", query["ProtocolVersion"]);
        Assert.Equal("FolderSync", query["Cmd"]);
        Assert.Equal("ABCD", query["DeviceId"]);
        Assert.Equal("12345", query["PolicyKey"]);
        Assert.Equal("WP", query["DeviceType"]);
        Assert.Equal("a", query["User"]);
    }

    [Fact]
    public void ParsesMxResponseInPreferenceOrder()
    {
        var response = new List<byte>(Dns.BuildQuery(7, "example.test"));
        response[2] = 0x81; response[3] = 0x80; response[7] = 2; // response with two answers
        void Answer(byte preference, byte label) => response.AddRange(
            [0xC0, 12, 0, 15, 0, 1, 0, 0, 0, 60, 0, 7, 0, preference, 2, (byte)'m', label, 0xC0, 12]);
        Answer(20, (byte)'b');
        Answer(10, (byte)'a');
        Assert.Equal(["ma.example.test", "mb.example.test"], Dns.ParseResponse(7, [.. response]));
        Assert.Throws<InvalidDataException>(() => Dns.ParseResponse(8, [.. response]));
        Assert.Throws<InvalidDataException>(() => Dns.ParseResponse(7, [.. response.Take(30)]));
    }

    [Fact]
    public void HashesPasswords()
    {
        var hash = Passwords.Hash("long enough");
        Assert.True(Passwords.Verify("long enough", hash));
        Assert.False(Passwords.Verify("long enougH", hash));
        Assert.Throws<ArgumentException>(() => Passwords.Hash("short"));
    }
}
