using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using MimeKit;
using myshoppinglist_api.Configuration;
using myshoppinglist_api.Services;

namespace myshoppinglist_api.Tests;

public sealed class EmailDeliveryTests
{
    [Theory]
    [InlineData("127.0.0.1", true, "", true)]
    [InlineData("127.0.0.1", false, "", false)]
    [InlineData("smtp.example.test", true, "", false)]
    [InlineData("localhost", true, "", false)]
    [InlineData("127.0.0.1", true, "username", false)]
    public void Plaintext_smtp_is_limited_to_explicit_credential_free_development_loopback(string host, bool development, string username, bool valid)
    {
        var options = Settings(); options.Host = host; options.AllowLoopbackWithoutTls = true; options.Username = username;
        if (username.Length > 0) options.Password = "not-a-real-password";
        Assert.Equal(valid, SmtpEmailTransport.Valid(options, development));
    }

    [Theory]
    [InlineData(false, false, "alerts@example.test", null)]
    [InlineData(true, false, "alerts@example.test", null)]
    [InlineData(false, true, "noreply@example.test", "support@example.test")]
    [InlineData(true, true, "error@example.test", null)]
    public async Task Transport_sends_only_to_the_local_smtp_fixture_and_hides_multiple_recipients(
        bool incident, bool separateSenders, string expectedSender, string? expectedReplyTo)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var recipients = new List<string>(); var data = new StringBuilder();
        string? envelopeSender = null;
        var smtp = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation.Token);
            await using var stream = client.GetStream(); using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 local-fixture ESMTP");
            while (await reader.ReadLineAsync(cancellation.Token) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.Ordinal)) { await writer.WriteLineAsync("250-local-fixture"); await writer.WriteLineAsync("250 SIZE 100000"); }
                else if (line.StartsWith("MAIL FROM:", StringComparison.Ordinal)) { envelopeSender = line; await writer.WriteLineAsync("250 sender accepted"); }
                else if (line.StartsWith("RCPT TO:", StringComparison.Ordinal)) { recipients.Add(line); await writer.WriteLineAsync("250 recipient accepted"); }
                else if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 send data");
                    while (await reader.ReadLineAsync(cancellation.Token) is { } content && content != ".") data.AppendLine(content.StartsWith("..", StringComparison.Ordinal) ? content[1..] : content);
                    await writer.WriteLineAsync("250 queued locally");
                }
                else if (line == "QUIT") { await writer.WriteLineAsync("221 closing"); break; }
                else throw new InvalidOperationException("Unexpected SMTP fixture command.");
            }
        }, cancellation.Token);
        var settings = Settings(); settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port; settings.AllowLoopbackWithoutTls = true;
        if (separateSenders)
        {
            settings.FromAddress = "noreply@example.test";
            settings.IncidentFromAddress = "error@example.test";
            settings.CustomerReplyToAddress = "support@example.test";
        }
        var transport = new SmtpEmailTransport(Options.Create(settings));
        var id = Guid.NewGuid();
        await transport.SendAsync(id, new(["first@example.test", "second@example.test"], "Local fixture only", "Fixed incident reference: fixture")
            { IsIncident = incident }, cancellation.Token);
        await smtp;
        Assert.Equal(2, recipients.Count);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString())); using var message = await MimeMessage.LoadAsync(bytes, cancellation.Token);
        Assert.Equal("Local fixture only", message.Subject); Assert.Equal("Fixed incident reference: fixture", message.TextBody!.Trim());
        Assert.Equal(id.ToString("N") + "@example.test", message.MessageId);
        Assert.Equal(expectedSender, Assert.Single(message.From.Mailboxes).Address);
        Assert.Contains("<" + expectedSender + ">", envelopeSender);
        if (expectedReplyTo is null) Assert.Empty(message.ReplyTo);
        else Assert.Equal(expectedReplyTo, Assert.Single(message.ReplyTo.Mailboxes).Address);
        Assert.DoesNotContain("first@example.test", data.ToString()); Assert.DoesNotContain("second@example.test", data.ToString());
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("error@example.test", "support@example.test", true)]
    [InlineData("invalid", "support@example.test", false)]
    [InlineData("error@example.test", "invalid", false)]
    [InlineData("error@example.test\r\nBcc: victim@example.test", "", false)]
    [InlineData("", "support@example.test\r\nBcc: victim@example.test", false)]
    public void Optional_sender_and_reply_to_addresses_are_validated(string incidentSender, string replyTo, bool valid)
    {
        var settings = Settings(); settings.IncidentFromAddress = incidentSender; settings.CustomerReplyToAddress = replyTo;
        Assert.Equal(valid, SmtpEmailTransport.Valid(settings, development: true));
    }

    [Fact]
    public async Task Mandatory_starttls_never_falls_back_to_plaintext_when_the_server_does_not_offer_tls()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        string? greeting = null;
        var smtp = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation.Token);
            await using var stream = client.GetStream(); using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 local-fixture ESMTP"); greeting = await reader.ReadLineAsync(cancellation.Token);
            await writer.WriteLineAsync("250-local-fixture"); await writer.WriteLineAsync("250 SIZE 100000");
            Assert.Null(await reader.ReadLineAsync(cancellation.Token));
        }, cancellation.Token);
        var settings = Settings(); settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await Assert.ThrowsAsync<NotSupportedException>(() => new SmtpEmailTransport(Options.Create(settings))
            .SendAsync(Guid.NewGuid(), new(["nobody@example.test"], "Must not send", "Private fixture body"), cancellation.Token));
        await smtp; Assert.StartsWith("EHLO ", greeting);
    }

    private static EmailDeliveryOptions Settings() => new() { Enabled = true, Host = "127.0.0.1", FromAddress = "alerts@example.test", TimeoutSeconds = 5 };
}
