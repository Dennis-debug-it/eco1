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

/// <summary>
/// Empty (null) fields use the server configuration. <see cref="Password"/> null keeps the stored password; set
/// <see cref="ClearPassword"/> to remove it.
/// </summary>
public sealed record EmailSettingsBody(bool? SmtpEnabled, string? Host, int? Port, SmtpSecurity? Security, string? Username, string? Password,
    string? FromAddress, string? FromName, string? ReplyTo, bool ClearPassword = false);
public sealed record TestEmailBody(string To);

/// <summary>
/// Outgoing email: the SMTP server every sign-in link, verification code, invitation and notice goes out through. The
/// password is write-only: responses say only whether one is set.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapEmailDelivery(this RouteGroupBuilder g)
    {
        g.MapGet("/email", async (PlatformSettingsService settings, PayrollDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var row = await db.PlatformSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, ct);
            var b = settings.EmailBaseline;
            var now = DateTimeOffset.UtcNow;
            var dayAgo = now.AddDays(-1);
            var messages = await db.NotificationMessages.Where(m => m.CreatedAt > dayAgo || m.Status == NotificationStatus.Pending).GroupBy(m => new { m.Channel, m.Status })
                .Select(x => new { x.Key.Channel, x.Key.Status, n = x.Count() }).ToListAsync(ct);
            var weekAgo = now.AddDays(-7);
            var failed = await db.NotificationMessages.Where(m => m.Channel == NotificationChannel.Email && m.CreatedAt > weekAgo && (m.Status == NotificationStatus.Failed || (m.Status == NotificationStatus.Pending && m.Attempts > 0)))
                .OrderByDescending(m => m.CreatedAt).Take(25)
                .Select(m => new { m.Id, m.TenantId, m.Recipient, m.Template, m.Status, m.Attempts, m.LastError, m.CreatedAt, m.NextAttemptAt }).ToListAsync(ct);
            var tenantIds = failed.Select(f => f.TenantId).Distinct().ToList();
            var names = await db.Tenants.Where(t => tenantIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
            return Results.Ok(new
            {
                stored = row is null ? null : new
                {
                    row.SmtpEnabled, host = row.SmtpHost, port = row.SmtpPort, security = row.SmtpSecurity, username = row.SmtpUsername,
                    passwordSet = !string.IsNullOrEmpty(row.SmtpPassword), fromAddress = row.EmailFromAddress, fromName = row.EmailFromName, replyTo = row.EmailReplyTo,
                },
                defaults = new { b.SmtpEnabled, b.Host, b.Port, b.Security, b.Username, b.PasswordSet, b.FromAddress, b.FromName, b.ReplyTo },
                effective = Describe(settings.Email(), config),
                provider = config["Notifications:Provider"] ?? "Log",
                sendingEnabled = config.GetValue("Notifications:Enabled", true),
                channels = Enum.GetValues<NotificationChannel>().Select(c => new
                {
                    channel = c.ToString(),
                    sent24h = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Sent).Sum(m => m.n),
                    failed24h = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Failed).Sum(m => m.n),
                    pending = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Pending).Sum(m => m.n),
                }),
                // Who and why, never what: the console never shows a customer's message bodies.
                problems = failed.Select(f => new
                {
                    f.Id, organisation = names.GetValueOrDefault(f.TenantId), recipient = FieldEncryptor.Mask(f.Recipient), f.Template,
                    status = f.Status.ToString(), f.Attempts, f.LastError, f.CreatedAt, nextAttemptAt = f.Status == NotificationStatus.Pending ? f.NextAttemptAt : null,
                }),
            });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPut("/email", async (EmailSettingsBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, IHostEnvironment env, CancellationToken ct) =>
        {
            var host = Clean(b.Host);
            if (host is not null && (host.Contains("://") || host.Contains(' ') || host.Contains('/')))
                throw new DomainException("Enter the mail server's host name only, e.g. smtp.office365.com.", "VALIDATION");
            if (b.Port is < 1 or > 65535) throw new DomainException("The port is 1 to 65,535 (usually 587, or 465 for TLS on connect).", "VALIDATION");
            foreach (var (label, value) in new[] { ("sender address", b.FromAddress), ("reply-to address", b.ReplyTo) })
                if (Clean(value) is { } a && (!a.Contains('@') || !MimeKit.MailboxAddress.TryParse(a, out _)))
                    throw new DomainException($"The {label} isn't a valid email address.", "VALIDATION");
            if (b.FromName is { Length: > 100 }) throw new DomainException("Keep the sender name under 100 characters.", "VALIDATION");

            var row = await RowAsync(db, ct);
            var before = EmailSnapshot(row);
            row.SmtpEnabled = b.SmtpEnabled; row.SmtpHost = host; row.SmtpPort = b.Port; row.SmtpSecurity = b.Security;
            row.SmtpUsername = Clean(b.Username); row.EmailFromAddress = Clean(b.FromAddress); row.EmailFromName = Clean(b.FromName); row.EmailReplyTo = Clean(b.ReplyTo);
            var passwordChanged = false;
            if (b.ClearPassword) { passwordChanged = row.SmtpPassword is not null; row.SmtpPassword = null; }
            else if (!string.IsNullOrEmpty(b.Password)) { row.SmtpPassword = b.Password; passwordChanged = true; }

            // Check what will be in force, configuration included, before saving.
            var effective = EmailSettings.Apply(settings.EmailBaseline, row);
            if (effective.SmtpEnabled)
            {
                if (effective.Host is null) throw new DomainException("Enter the mail server to switch SMTP on.", "VALIDATION");
                if (effective.FromAddress is null) throw new DomainException("Enter the address emails come from to switch SMTP on.", "VALIDATION");
            }
            // A password over a plain connection is readable by anyone on the path.
            if (effective.Security == SmtpSecurity.None && effective.PasswordSet && !env.IsDevelopment())
                throw new DomainException("Use STARTTLS or TLS on connect when the server needs a password; it would otherwise cross the network unencrypted.", "VALIDATION");

            row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.email.updated", new { before, after = EmailSnapshot(row), passwordChanged });
            await db.SaveChangesAsync(ct);
            settings.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        // Sends at once, outside the outbox, so the operator sees the server's answer straight away.
        g.MapPost("/email/test", async (TestEmailBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, INotificationSender sender, IConfiguration config, CancellationToken ct) =>
        {
            var to = Clean(b.To);
            if (to is null || !to.Contains('@') || !MimeKit.MailboxAddress.TryParse(to, out _)) throw new DomainException("Enter the address to send the test to.", "VALIDATION");
            var email = settings.Email();
            var message = new NotificationMessage
            {
                TenantId = ctx.RequireTenant(), Channel = NotificationChannel.Email, Recipient = to, RecipientName = ctx.UserName, Template = "platform.email.test",
                Subject = "Ecosys Payroll test email",
                Body = $"This is a test from the Ecosys Payroll operator console, sent by {ctx.UserName} at {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC. "
                       + "If you can read it, sign-in links, verification codes and notifications will reach your users.",
            };
            string? error = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(SmtpEmailSender.Timeout + TimeSpan.FromSeconds(5));
                try { await sender.SendAsync(message, timeout.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    error = ex is OperationCanceledException ? "The mail server didn't answer in time." : ex.Message;
                }
            }
            OperatorAudit(db, ctx, "platform.email.tested", new { to = FieldEncryptor.Mask(to), route = Describe(email, config).Route, ok = error is null, error });
            await db.SaveChangesAsync(ct);
            return error is null
                ? Results.Ok(new { sent = true, route = Describe(email, config).Route })
                : throw new DomainException($"The test email wasn't sent: {error}", "EMAIL_FAILED");
        }).Need(PlatformPermissions.ConfigManage);

        // After fixing the settings: send again what failed in the last week, and what is waiting for a retry, now.
        g.MapPost("/email/retry", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var weekAgo = DateTimeOffset.UtcNow.AddDays(-7);
            var now = DateTimeOffset.UtcNow;
            var n = await db.NotificationMessages
                .Where(m => m.Channel == NotificationChannel.Email && m.CreatedAt > weekAgo && (m.Status == NotificationStatus.Failed || (m.Status == NotificationStatus.Pending && m.Attempts > 0)))
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Status, NotificationStatus.Pending).SetProperty(m => m.Attempts, 0).SetProperty(m => m.NextAttemptAt, now), ct);
            OperatorAudit(db, ctx, "platform.email.retried", new { messages = n });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { requeued = n });
        }).Need(PlatformPermissions.ConfigManage);
    }

    /// <summary>Where email goes now, and whether it can be delivered.</summary>
    private sealed record EmailRoute(string Route, bool Ready, bool Smtp, string? FromAddress, string FromName);

    private static EmailRoute Describe(EmailSettings s, IConfiguration config)
    {
        var smtp = s.SmtpEnabled || config["Notifications:Provider"] == "Smtp";
        return new EmailRoute(s.Route(config), smtp ? s.Ready : config["Notifications:Provider"] == "Ecosys", smtp, s.FromAddress, s.FromName);
    }

    private static object EmailSnapshot(PlatformSettings r) => new
    {
        r.SmtpEnabled, r.SmtpHost, r.SmtpPort, r.SmtpSecurity, r.SmtpUsername, passwordSet = !string.IsNullOrEmpty(r.SmtpPassword), r.EmailFromAddress, r.EmailFromName, r.EmailReplyTo,
    };
}
