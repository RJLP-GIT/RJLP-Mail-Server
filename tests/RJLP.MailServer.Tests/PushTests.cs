using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MailServerTests;

/// <summary>Notifications sent while webmail is closed.</summary>
public sealed class PushTests
{
    private static byte[] B(string text) => Base64Url.DecodeFromChars(text);

    // The example in RFC 8291, appendix A.
    [Fact]
    public void EncryptsAsThePublishedExampleDoes()
    {
        var point = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var sender = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, D = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new ECPoint { X = point[1..33], Y = point[33..] }
        };
        var result = PushService.Encrypt(B("V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24"),
            B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            B("BTBZMqHH6r4Tts7J_aSIgg"), sender, B("DGv6ra1nlYgDCS1FRnbzlw"));
        byte[] expected =
        [
            .. B("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8"),
            .. B("8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ")
        ];
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task SendsOnlyToKnownServicesAndStopsWhenThePasswordChanges()
    {
        Assert.True(PushService.IsPushService("https://fcm.googleapis.com/fcm/send/abc"));
        Assert.False(PushService.IsPushService("https://googleapis.com.example.net/x"));
        Assert.False(PushService.IsPushService("http://fcm.googleapis.com/x"));
        Assert.False(PushService.IsPushService("https://127.0.0.1/x"));

        await using var server = await TestServer.StartAsync();
        var push = server.App.Services.GetRequiredService<PushService>();
        var sent = new List<HttpRequestMessage>();
        var answer = HttpStatusCode.Created;
        push.Transport = (request, _) =>
        {
            lock (sent) sent.Add(request);
            return Task.FromResult(new HttpResponseMessage(answer));
        };
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = browser.ExportParameters(false).Q;
        var alice = server.User("alice");
        var key = Base64Url.EncodeToString((byte[])[4, .. q.X!, .. q.Y!]);
        var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        void Subscribe() => server.Store.SavePush(alice.Id, "https://fcm.googleapis.com/fcm/send/one", key, secret, Stamp(server, alice), 60);

        Subscribe();
        server.App.Services.GetRequiredService<Delivery>().Route("carol@remote.test", [alice.Email], TestServer.Message("Hello"));
        for (var i = 0; i < 100 && sent.Count == 0; i++) await Task.Delay(50);
        var request = Assert.Single(sent);
        Assert.StartsWith("vapid t=", request.Headers.GetValues("Authorization").Single());

        // A browser that has unsubscribed is forgotten.
        answer = HttpStatusCode.Gone;
        await push.SendAsync(Assert.Single(server.Store.PushSubscribers(alice.Id)), "t", "b", "x");
        Assert.Empty(server.Store.PushSubscribers(alice.Id));

        Subscribe();
        server.Store.SetPassword(alice.Id, "something else");
        sent.Clear();
        await push.SendRemindersAsync();
        Assert.Empty(sent);
        Assert.Empty(server.Store.PushSubscribers(alice.Id));
    }

    private static string Stamp(TestServer server, User user) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(user.PasswordHash + "\0" + server.Store.Webmail(user.Id).Secret)));
}
