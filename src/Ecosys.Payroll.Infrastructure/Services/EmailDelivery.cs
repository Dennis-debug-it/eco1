using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>
/// The outgoing-email settings in force: the server configuration (<c>Notifications:Smtp:*</c>) with the operator's
/// console changes (<see cref="PlatformSettings"/>) laid over it, field by field.
/// </summary>
public sealed record EmailSettings(bool SmtpEnabled, string? Host, int Port, SmtpSecurity Security, string? Username, string? Password,
    string? FromAddress, string FromName, string? ReplyTo)
{
    public const string DefaultFromName = "Ecosys Payroll";

    /// <summary>SMTP is switched on and has what it needs to send.</summary>
    public bool Ready => SmtpEnabled && !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
    public bool PasswordSet => !string.IsNullOrEmpty(Password);

    public static EmailSettings FromConfig(IConfiguration config)
    {
        var s = config.GetSection("Notifications:Smtp");
        var host = Text(s["Host"]);
        return new EmailSettings(
            SmtpEnabled: s.GetValue("Enabled", host is not null || config["Notifications:Provider"] == "Smtp"),
            Host: host, Port: s.GetValue("Port", 587), Security: s.GetValue("Security", SmtpSecurity.StartTls),
            Username: Text(s["Username"]), Password: Text(s["Password"]),
            FromAddress: Text(s["FromAddress"]), FromName: Text(s["FromName"]) ?? DefaultFromName, ReplyTo: Text(s["ReplyTo"]));
    }

    public static EmailSettings Apply(EmailSettings b, PlatformSettings? r) => r is null ? b : new EmailSettings(
        r.SmtpEnabled ?? b.SmtpEnabled, Text(r.SmtpHost) ?? b.Host, r.SmtpPort ?? b.Port, r.SmtpSecurity ?? b.Security,
        Text(r.SmtpUsername) ?? b.Username, Text(r.SmtpPassword) ?? b.Password,
        Text(r.EmailFromAddress) ?? b.FromAddress, Text(r.EmailFromName) ?? b.FromName, Text(r.EmailReplyTo) ?? b.ReplyTo);

    /// <summary>Where email goes, in words for the console: "SMTP (smtp.example.com:587)", "Ecosys Notifications" or the log.</summary>
    public string Route(IConfiguration config) =>
        Ready ? $"SMTP ({Host}:{Port})"
        : SmtpEnabled || config["Notifications:Provider"] == "Smtp" ? "SMTP, not finished: emails wait until the server and sender address are set"
        : config["Notifications:Provider"] == "Ecosys" ? "Ecosys Notifications service"
        : "Application log only (development): nothing is delivered";

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Sends one email through an SMTP server.</summary>
public sealed class SmtpEmailSender(ILogger<SmtpEmailSender> log)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Returns the message id; throws with the server's reason on failure.</summary>
    public async Task<string> SendAsync(EmailSettings s, NotificationMessage m, CancellationToken ct)
    {
        if (!s.Ready) throw new InvalidOperationException("Email isn't set up: add the SMTP server and sender address under Settings > Email delivery in the operator console.");
        var msg = Build(s, m);
        using var client = new MailKit.Net.Smtp.SmtpClient { Timeout = (int)Timeout.TotalMilliseconds };
        var security = s.Security switch
        {
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };
        await client.ConnectAsync(s.Host!, s.Port, security, ct);
        if (!string.IsNullOrEmpty(s.Username)) await client.AuthenticateAsync(s.Username, s.Password ?? "", ct);
        await client.SendAsync(new MailKit.SendRequest(msg), ct);
        await client.DisconnectAsync(true, ct);
        log.LogInformation("Email {Template} sent to {Recipient} via {Host}", m.Template, FieldEncryptor.Mask(m.Recipient), s.Host);
        return msg.MessageId ?? m.Id.ToString("N");
    }

    public static MimeMessage Build(EmailSettings s, NotificationMessage m)
    {
        var msg = new MimeMessage { Subject = m.Subject };
        msg.From.Add(new MailboxAddress(s.FromName, s.FromAddress!));
        msg.To.Add(new MailboxAddress(m.RecipientName ?? "", m.Recipient));
        if (!string.IsNullOrWhiteSpace(s.ReplyTo)) msg.ReplyTo.Add(MailboxAddress.Parse(s.ReplyTo));
        // The outbox id makes the message id stable, so a retried send is recognisable as the same message.
        msg.MessageId = $"{m.Id:N}@{(s.FromAddress!.Split('@') is [_, var domain] ? domain : "ecosys-payroll")}";
        var body = new BodyBuilder { TextBody = m.Body };
        if (m.AttachmentContent is not null && m.AttachmentName is not null)
        {
            var bytes = m.AttachmentIsBase64 ? Convert.FromBase64String(m.AttachmentContent) : System.Text.Encoding.UTF8.GetBytes(m.AttachmentContent);
            body.Attachments.Add(m.AttachmentName, bytes, ContentType.Parse(m.AttachmentContentType ?? "application/octet-stream"));
        }
        msg.Body = body.ToMessageBody();
        return msg;
    }
}

/// <summary>
/// The sender the outbox uses. Email goes through SMTP when it is switched on (in the console or the configuration);
/// otherwise, and for WhatsApp and SMS, through the configured provider (<c>Notifications:Provider</c>: Ecosys, or the
/// log in development). With <c>Notifications:Provider=Smtp</c> and SMTP not yet set up, emails fail and retry, so they
/// show under Email delivery instead of vanishing into the log.
/// </summary>
public sealed class RoutingNotificationSender(PlatformSettingsService settings, SmtpEmailSender smtp, IServiceProvider services, IConfiguration config) : INotificationSender
{
    public Task<string?> SendAsync(NotificationMessage m, CancellationToken ct)
    {
        if (m.Channel == NotificationChannel.Email)
        {
            var email = settings.Email();
            if (email.SmtpEnabled || config["Notifications:Provider"] == "Smtp") return SendSmtpAsync(email, m, ct);
        }
        INotificationSender fallback = config["Notifications:Provider"] == "Ecosys"
            ? services.GetRequiredService<EcosysNotificationSender>()
            : services.GetRequiredService<LogNotificationSender>();
        return fallback.SendAsync(m, ct);
    }

    private async Task<string?> SendSmtpAsync(EmailSettings s, NotificationMessage m, CancellationToken ct) => await smtp.SendAsync(s, m, ct);
}
