using System.Net;
using System.Net.Sockets;
using System.Text;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecosys.Payroll.Tests.Engine;

public class EmailDeliveryTests
{
    [Fact]
    public async Task Smtp_sender_delivers_the_message_with_its_pdf_attachment()
    {
        await using var server = FakeSmtpServer.Start();
        var settings = new EmailSettings(true, "127.0.0.1", server.Port, SmtpSecurity.None, null, null, "noreply@ecosys.example", "Ecosys Payroll", "sales@ecosys.example");
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 test");
        var m = Message("Your sign-in code is 123456.");
        m.AttachmentName = "Q-001001.pdf"; m.AttachmentContentType = "application/pdf"; m.AttachmentContent = Convert.ToBase64String(pdf); m.AttachmentIsBase64 = true;

        var id = await new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance).SendAsync(settings, m, default);

        var data = await server.NextMessageAsync();
        Assert.Contains($"{m.Id:N}@ecosys.example", id);
        Assert.Contains("RCPT TO:<amina@example.test>", server.Commands);
        Assert.Contains("MAIL FROM:<noreply@ecosys.example>", server.Commands);
        Assert.Contains("Subject: Sign-in code", data);
        Assert.Contains("Reply-To: sales@ecosys.example", data);
        Assert.Contains("Your sign-in code is 123456.", data);
        Assert.Contains("Q-001001.pdf", data);
        Assert.Contains(Convert.ToBase64String(pdf), data); // the bytes, not the base64 text encoded a second time
    }

    [Fact]
    public void A_message_that_invites_a_reply_names_its_own_reply_address()
    {
        var settings = new EmailSettings(true, "mail.example", 587, SmtpSecurity.StartTls, null, null, "noreply@ecosys.example", "Ecosys Payroll", null);
        // Without one, replies fall to the sender settings (here none: the no-reply sender).
        Assert.Empty(SmtpEmailSender.Build(settings, Message("Your code")).ReplyTo);
        var invite = Message("Please reply to confirm you can attend."); invite.ReplyTo = "hr@savanna.example";
        Assert.Equal("hr@savanna.example", SmtpEmailSender.Build(settings, invite).ReplyTo.Mailboxes.Single().Address);
        // It wins over the settings' own reply-to, and a malformed address is left out rather than failing the send.
        Assert.Equal("hr@savanna.example", SmtpEmailSender.Build(settings with { ReplyTo = "sales@ecosys.example" }, invite).ReplyTo.Mailboxes.Single().Address);
        invite.ReplyTo = "not an address";
        Assert.Empty(SmtpEmailSender.Build(settings, invite).ReplyTo);
    }

    [Fact]
    public async Task Unfinished_smtp_settings_fail_so_the_outbox_retries_instead_of_dropping_the_email()
    {
        var settings = new EmailSettings(true, null, 587, SmtpSecurity.StartTls, null, null, null, "Ecosys Payroll", null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance).SendAsync(settings, Message("x"), default));
        Assert.Contains("Email delivery", ex.Message);
    }

    [Fact]
    public async Task Email_goes_through_smtp_when_it_is_configured_and_other_channels_through_the_provider()
    {
        await using var server = FakeSmtpServer.Start();
        var router = Router(new()
        {
            ["Notifications:Smtp:Host"] = "127.0.0.1", ["Notifications:Smtp:Port"] = server.Port.ToString(), ["Notifications:Smtp:Security"] = "None",
            ["Notifications:Smtp:FromAddress"] = "noreply@ecosys.example",
        });
        await router.SendAsync(Message("By SMTP"), default);
        Assert.Contains("By SMTP", await server.NextMessageAsync());

        var whatsapp = Message("By provider"); whatsapp.Channel = NotificationChannel.WhatsApp;
        Assert.Equal("log", await router.SendAsync(whatsapp, default));
        Assert.Equal(1, server.Messages);
    }

    [Fact]
    public async Task Without_smtp_email_falls_back_to_the_configured_provider_unless_smtp_is_required()
    {
        Assert.Equal("log", await Router(new()).SendAsync(Message("x"), default));
        // Provider=Smtp promises email by SMTP: until the console sets it up, sending fails (and is retried) rather than logging.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Router(new() { ["Notifications:Provider"] = "Smtp" }).SendAsync(Message("x"), default));
    }

    [Fact]
    public void Console_settings_override_the_configuration_field_by_field()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Smtp:Host"] = "smtp.config.example", ["Notifications:Smtp:Password"] = "from-config", ["Notifications:Smtp:FromAddress"] = "a@config.example",
        }).Build();
        var baseline = EmailSettings.FromConfig(config);
        Assert.True(baseline.Ready);
        var applied = EmailSettings.Apply(baseline, new PlatformSettings { SmtpHost = "smtp.console.example", SmtpPort = 465, SmtpSecurity = SmtpSecurity.SslOnConnect, EmailFromName = " " });
        Assert.Equal("smtp.console.example", applied.Host);
        Assert.Equal(465, applied.Port);
        Assert.Equal("from-config", applied.Password); // not set in the console: the configuration's
        Assert.Equal(EmailSettings.DefaultFromName, applied.FromName); // blank means "not set"
        Assert.False(EmailSettings.Apply(baseline, new PlatformSettings { SmtpEnabled = false }).Ready);
    }

    [Fact]
    public void Quotations_price_a_plan_for_the_term_with_its_discount()
    {
        var plan = new Plan { Code = "growth", Name = "Growth", MonthlyBaseFee = 10_000m, IncludedEmployees = 50, PricePerAdditionalEmployee = 150m, AnnualDiscountPercent = 10m };
        var annual = QuotationCalculator.FromPlan(plan, 80, BillingInterval.Annual);
        Assert.Equal(108_000m, annual[0].Amount); // 12 × 10,000 less 10%
        Assert.Equal(30, annual[1].Quantity);
        Assert.Equal(4_500m, annual[1].Amount);
        Assert.Single(QuotationCalculator.FromPlan(plan, 20, BillingInterval.Monthly));
        Assert.Throws<Domain.Common.DomainException>(() => QuotationCalculator.FromPlan(plan, 80, BillingInterval.Quarterly)); // not offered

        var q = new Quotation { Number = "Q-1", Lines = [new() { Description = "Setup", Quantity = 3, UnitPrice = 333.335m }, new() { Description = "Discount", Quantity = 1, UnitPrice = -100m }] };
        QuotationCalculator.Price(q, 0.16m);
        Assert.Equal(1_000.01m - 100m, q.Subtotal);
        Assert.Equal(144.00m, q.Vat);
        Assert.Equal(1_044.01m, q.Total);
    }

    private static NotificationMessage Message(string body) => new()
    {
        TenantId = Guid.NewGuid(), Channel = NotificationChannel.Email, Recipient = "amina@example.test", RecipientName = "Amina Wanjiru", Template = "auth.code",
        Subject = "Sign-in code", Body = body,
    };

    private static RoutingNotificationSender Router(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection().AddLogging().AddScoped<LogNotificationSender>().BuildServiceProvider();
        // No database here: the settings service falls back to the configuration.
        var settings = new PlatformSettingsService(config, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PlatformSettingsService>.Instance);
        return new RoutingNotificationSender(settings, new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance), services, config);
    }
}

/// <summary>Just enough SMTP to accept messages without TLS or authentication.</summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly System.Threading.Channels.Channel<string> _messages = System.Threading.Channels.Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _stop = new();
    public System.Collections.Concurrent.ConcurrentBag<string> Commands { get; } = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Messages { get; private set; }

    public static FakeSmtpServer Start()
    {
        var s = new FakeSmtpServer();
        s._listener.Start();
        _ = s.AcceptAsync();
        return s;
    }

    public async Task<string> NextMessageAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await _messages.Reader.ReadAsync(timeout.Token);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 fake ESMTP");
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    Commands.Add(line);
                    var verb = line.Split(' ')[0].ToUpperInvariant();
                    if (verb is "EHLO" or "HELO") { await writer.WriteLineAsync("250-fake"); await writer.WriteLineAsync("250 8BITMIME"); }
                    else if (verb == "DATA")
                    {
                        await writer.WriteLineAsync("354 go ahead");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(_stop.Token) is { } l && l != ".") data.AppendLine(l);
                        Messages++;
                        await _messages.Writer.WriteAsync(data.ToString());
                        await writer.WriteLineAsync("250 queued");
                    }
                    else if (verb == "QUIT") { await writer.WriteLineAsync("221 bye"); break; }
                    else await writer.WriteLineAsync("250 ok");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
