using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary><see cref="Password"/> null keeps the stored one; <see cref="ClearPassword"/> removes it.</summary>
public sealed record OrganisationEmailBody(string? FromName, string? ReplyTo, bool UseOwnServer, string? Host, int? Port, SmtpSecurity? Security, string? Username,
    string? Password, string? FromAddress, bool ClearPassword = false);

/// <summary>
/// The organisation's sender: its name and reply-to address on emails to its people, or its own mail server. Needs
/// <see cref="Permissions.OrganisationManage"/>. The SMTP password is write-only.
/// </summary>
public static class OrganisationEmailEndpoints
{
    public static void MapOrganisationEmail(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/organisation/email").RequireAuthorization();

        // The organisation's logo for its workspace header: anyone signed in to it, employees included. None: 204.
        api.MapGet("/organisation/logo", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
            await OrganisationMark.FindAsync(db, ctx.RequireTenant(), ct) is { Logo: { Length: > 0 } logo } mark
                ? Results.File(logo, mark.ContentType ?? "image/png")
                : Results.NoContent()).RequireAuthorization();

        g.MapGet("", async (ITenantContext ctx, PayrollDbContext db, PlatformSettingsService platform, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var s = await db.TenantEmailSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            var p = platform.Email();
            var weekAgo = DateTimeOffset.UtcNow.AddDays(-7);
            var failed = await db.NotificationMessages.CountAsync(m => m.Channel == NotificationChannel.Email && m.CreatedAt > weekAgo
                && (m.Status == NotificationStatus.Failed || (m.Status == NotificationStatus.Pending && m.Attempts > 0)), ct);
            return Results.Ok(new
            {
                settings = s is null ? null : new
                {
                    s.FromName, s.ReplyTo, s.UseOwnServer, host = s.SmtpHost, port = s.SmtpPort, security = s.SmtpSecurity, username = s.SmtpUsername,
                    passwordSet = !string.IsNullOrEmpty(s.SmtpPassword), s.FromAddress, s.VerifiedAt, s.VerifiedBy, s.LastTestError, s.UpdatedAt,
                },
                // What recipients see today.
                sending = s is { OwnServerReady: true }
                    ? new { via = "own", fromName = s.FromName ?? EmailSettings.DefaultFromName, fromAddress = s.FromAddress, replyTo = s.ReplyTo }
                    : new { via = "platform", fromName = s?.FromName ?? p.FromName, fromAddress = p.FromAddress, replyTo = s?.ReplyTo ?? p.ReplyTo },
                platformReady = p.Ready || (!p.SmtpEnabled && config["Notifications:Provider"] == "Ecosys"),
                allowedPorts = RoutingNotificationSender.AllowedPorts,
                failedLastWeek = failed,
            });
        });

        g.MapPut("", async (OrganisationEmailBody b, ITenantContext ctx, PayrollDbContext db, AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var fromName = Clean(b.FromName);
            if (fromName is { Length: > 80 }) throw new DomainException("Keep the sender name under 80 characters.", "VALIDATION");
            if (fromName is not null && fromName.IndexOfAny(['<', '>', '"', '@', '\r', '\n']) >= 0) throw new DomainException("The sender name can't contain <, >, quotes or @.", "VALIDATION");
            var replyTo = Address(b.ReplyTo, "reply-to address");
            var host = Clean(b.Host)?.ToLowerInvariant();
            var fromAddress = Address(b.FromAddress, "sender address");
            var port = b.Port ?? 587;
            if (b.UseOwnServer)
            {
                if (host is null) throw new DomainException("Enter your mail server.", "VALIDATION");
                if (host.Contains("://") || host.Contains('/') || host.Contains(' ')) throw new DomainException("Enter the mail server's host name only, e.g. smtp.office365.com.", "VALIDATION");
                if (fromAddress is null) throw new DomainException("Enter the address your emails come from.", "VALIDATION");
                if (!RoutingNotificationSender.AllowedPorts.Contains(port)) throw new DomainException($"Use a mail port: {string.Join(", ", RoutingNotificationSender.AllowedPorts)}.", "VALIDATION");
                try { await RoutingNotificationSender.EnsurePublicHostAsync(host, config, ct); }
                catch (InvalidOperationException ex) { throw new DomainException(ex.Message, "VALIDATION"); }
            }

            var s = await db.TenantEmailSettings.FirstOrDefaultAsync(ct);
            if (s is null) { s = new TenantEmailSettings(); db.TenantEmailSettings.Add(s); }
            var serverBefore = (s.UseOwnServer, s.SmtpHost, s.SmtpPort, s.SmtpSecurity, s.SmtpUsername, s.SmtpPassword, s.FromAddress);
            s.FromName = fromName; s.ReplyTo = replyTo; s.UseOwnServer = b.UseOwnServer;
            s.SmtpHost = host; s.SmtpPort = port; s.SmtpSecurity = b.Security ?? SmtpSecurity.StartTls; s.SmtpUsername = Clean(b.Username); s.FromAddress = fromAddress;
            var passwordChanged = false;
            if (b.ClearPassword) { passwordChanged = s.SmtpPassword is not null; s.SmtpPassword = null; }
            else if (!string.IsNullOrEmpty(b.Password)) { s.SmtpPassword = b.Password; passwordChanged = true; }
            if (s.UseOwnServer && s.SmtpSecurity == SmtpSecurity.None) throw new DomainException("Use STARTTLS or TLS: your mail server is reached over the internet.", "VALIDATION");
            // New server settings must be proven again before email goes through them.
            if (serverBefore != (s.UseOwnServer, s.SmtpHost, s.SmtpPort, s.SmtpSecurity, s.SmtpUsername, s.SmtpPassword, s.FromAddress)) { s.VerifiedAt = null; s.VerifiedBy = null; }
            s.UpdatedAt = DateTimeOffset.UtcNow; s.UpdatedBy = ctx.UserId;
            audit.Record("organisation.email.updated", nameof(TenantEmailSettings), s.Id, new
            {
                s.FromName, s.ReplyTo, s.UseOwnServer, s.SmtpHost, s.SmtpPort, security = s.SmtpSecurity.ToString(), s.SmtpUsername, s.FromAddress, passwordChanged,
            });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // Sends a test straight away. Through the organisation's own server, success switches it on (it is "verified").
        g.MapPost("/test", async (TestEmailBody b, ITenantContext ctx, PayrollDbContext db, AuditService audit, INotificationSender sender, SmtpEmailSender smtp,
            IConfiguration config, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var to = Address(b.To, "address to send the test to") ?? throw new DomainException("Enter the address to send the test to.", "VALIDATION");
            var s = await db.TenantEmailSettings.FirstOrDefaultAsync(ct);
            var message = new NotificationMessage
            {
                TenantId = ctx.RequireTenant(), Channel = NotificationChannel.Email, Recipient = to, RecipientName = ctx.UserName, Template = "organisation.email.test",
                Subject = "Test email from Ecosys Payroll",
                Body = $"This is a test sent by {ctx.UserName} from your organisation's email settings in Ecosys Payroll. If you can read it, emails to your people will arrive like this.",
            };
            string? error = null;
            var own = s is { UseOwnServer: true };
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(SmtpEmailSender.Timeout + TimeSpan.FromSeconds(5));
                try
                {
                    if (own)
                    {
                        var settings = RoutingNotificationSender.ForOrganisation(s!);
                        await RoutingNotificationSender.EnsurePublicHostAsync(settings.Host ?? "", config, timeout.Token);
                        await smtp.SendAsync(settings, message, timeout.Token);
                    }
                    else await sender.SendAsync(message, timeout.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    error = ex is OperationCanceledException ? "The mail server didn't answer in time." : ex.Message;
                }
            }
            if (own)
            {
                s!.VerifiedAt = error is null ? DateTimeOffset.UtcNow : null;
                s.VerifiedBy = error is null ? ctx.UserName : null;
                s.LastTestError = error is null ? null : error.Length > 500 ? error[..500] : error;
            }
            audit.Record("organisation.email.tested", nameof(TenantEmailSettings), s?.Id, new { to = FieldEncryptor.Mask(to), ownServer = own, ok = error is null, error });
            await db.SaveChangesAsync(ct);
            return error is null
                ? Results.Ok(new { sent = true, ownServer = own, verified = own })
                : throw new DomainException($"The test email wasn't sent: {error}", "EMAIL_FAILED");
        });
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Address(string? value, string label)
    {
        var a = Clean(value);
        if (a is not null && (!a.Contains('@') || !MimeKit.MailboxAddress.TryParse(a, out _))) throw new DomainException($"The {label} isn't a valid email address.", "VALIDATION");
        return a;
    }
}
