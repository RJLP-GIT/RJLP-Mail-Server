using System.Net.Sockets;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed class DeliveryReportTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private List<MimeMessage> Inbox(string user) => _server.Store
        .Messages(_server.User(user).Id, _server.Folder(user, FolderType.Inbox))
        .Select(m => MimeMessage.Load(new MemoryStream(_server.Store.GetRaw(_server.User(user).Id, m.Id)!))).ToList();

    private static string Fields(MimeMessage report)
    {
        var body = Assert.IsType<MultipartReport>(report.Body);
        Assert.Equal("delivery-status", body.ReportType);
        var status = body.OfType<MimeEntity>().Single(p => p.ContentType.IsMimeType("message", "delivery-status"));
        var text = new MemoryStream();
        status.WriteTo(text);
        return Encoding.UTF8.GetString(text.ToArray());
    }

    [Fact]
    public void ABounceIsAStandardReport()
    {
        var delivery = (Delivery)_server.App.Services.GetService(typeof(Delivery))!;
        delivery.Bounce("alice@example.test", "gone@elsewhere.test", "550 no such person\r\nAction: delivered",
            TestServer.Message("x"), "5.1.1");
        var report = Assert.Single(Inbox("alice"));
        var fields = Fields(report);
        Assert.Contains("Final-Recipient: rfc822; gone@elsewhere.test", fields);
        Assert.Contains("Action: failed", fields);
        Assert.Contains("Status: 5.1.1", fields);
        // What another server said stays on one line and cannot add fields.
        Assert.DoesNotContain("\nAction: delivered", fields);
    }

    [Theory]
    [InlineData("SUCCESS", 1)]
    [InlineData("FAILURE", 0)]
    [InlineData("NEVER", 0)]
    public async Task ReportsArrivalOnlyWhenAsked(string notify, int reports)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _server.Smtp.SubmissionPort);
        using var smtp = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await smtp.ConnectAsync("127.0.0.1", _server.Smtp.SubmissionPort, SecureSocketOptions.StartTls);
        Assert.True(smtp.Capabilities.Contains(SmtpCapability.Dsn));
        await smtp.AuthenticateAsync("alice@example.test", TestServer.Password);
        var message = MimeMessage.Load(new MemoryStream(TestServer.Message("Hello", from: "alice@example.test", to: "bob@example.test")));
        var request = new SmtpSendRequest(message)
        {
            DeliveryStatusNotifications = notify == "SUCCESS" ? MailKit.DeliveryStatusNotification.Success
                : notify == "FAILURE" ? MailKit.DeliveryStatusNotification.Failure : MailKit.DeliveryStatusNotification.Never
        };
        await smtp.SendAsync(request);
        Assert.Single(Inbox("bob"));
        Assert.Equal(reports, Inbox("alice").Count);
        if (reports > 0) Assert.Contains("Action: delivered", Fields(Inbox("alice")[0]));
    }

    [Fact]
    public void AHeaderAsksForADeliveryReceipt()
    {
        var delivery = (Delivery)_server.App.Services.GetService(typeof(Delivery))!;
        byte[] raw = [.. Encoding.ASCII.GetBytes("Return-Receipt-To: <alice@example.test>\r\n"),
            .. TestServer.Message("Receipt please", from: "alice@example.test", to: "bob@example.test")];
        delivery.Route("alice@example.test", ["bob@example.test"], raw, _server.User("alice"));
        Assert.Contains("Action: delivered", Fields(Assert.Single(Inbox("alice"))));
    }

    [Fact]
    public void WhatWasAskedIsKeptWithTheQueue()
    {
        DeliveryRequest.Wanted = new Dictionary<string, Notify> { ["a@elsewhere.test"] = Notify.Success | Notify.Delay };
        try { _server.Store.Enqueue("alice@example.test", "a@elsewhere.test", TestServer.Message("x")); }
        finally { DeliveryRequest.Wanted = null; }
        var item = Assert.Single(_server.Store.DueQueue(5));
        Assert.Equal(Notify.Success | Notify.Delay, item.Asked);
        Assert.False(item.Warned);
        _server.Store.MarkQueueWarned(item.Id);
        Assert.True(Assert.Single(_server.Store.DueQueue(5)).Warned);
    }
}
