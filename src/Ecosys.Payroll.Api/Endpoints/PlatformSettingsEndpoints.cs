using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary>Empty (null) fields use the server configuration.</summary>
public sealed record PlatformSettingsBody(bool? SignupEnabled, bool? RequireEmailVerification, int? TrialDays, int? GraceDays, int? InvoiceDueDays,
    string? DefaultPlan, string? SellerName, string? SellerTaxPin, string? SellerAddress, string? PaymentInstructions, string? SupportEmail, int? DataRetentionDays = null,
    int? PaymentReminderDays = null, int? FinalNoticeDays = null);
public sealed record MaintenanceBody(bool On, string? Message);

/// <summary>Platform configuration: what the console can change, what only the server configuration sets, and maintenance mode.</summary>
public static partial class PlatformEndpoints
{
    private static void MapSettings(this RouteGroupBuilder g)
    {
        g.MapGet("/settings", async (PlatformSettingsService settings, PayrollDbContext db, IConfiguration config, CaptchaOptions captcha, CancellationToken ct) =>
        {
            var row = await db.PlatformSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, ct);
            var b = settings.Baseline;
            var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
            var messages = await db.NotificationMessages.Where(m => m.CreatedAt > dayAgo).GroupBy(m => new { m.Channel, m.Status })
                .Select(x => new { x.Key.Channel, x.Key.Status, n = x.Count() }).ToListAsync(ct);
            return Results.Ok(new
            {
                saasEnabled = b.Enabled,
                // What the console has set (null = not set), next to what the server configuration says.
                stored = row is null ? null : new
                {
                    row.SignupEnabled, row.RequireEmailVerification, row.TrialDays, row.GraceDays, row.InvoiceDueDays, row.DefaultPlan,
                    row.SellerName, row.SellerTaxPin, row.SellerAddress, row.PaymentInstructions, row.SupportEmail, row.DataRetentionDays, row.PaymentReminderDays, row.FinalNoticeDays, row.UpdatedAt,
                },
                defaults = new { b.SignupEnabled, b.RequireEmailVerification, b.TrialDays, b.GraceDays, b.InvoiceDueDays, b.DefaultPlan, b.SellerName, b.SellerTaxPin, b.SellerAddress, b.PaymentInstructions, b.SupportEmail, DataRetentionDays = DataRetention.DefaultDays, b.PaymentReminderDays, b.FinalNoticeDays },
                maintenance = settings.Maintenance(),
                // Set only in the server configuration.
                fixedSettings = new
                {
                    vatRate = b.VatRate, authMode = config["Auth:Mode"] ?? "Local",
                    notificationsEnabled = config.GetValue("Notifications:Enabled", true), notificationProvider = config["Notifications:Provider"] ?? "Log (development)",
                    webhooksEnabled = config.GetValue("Integrations:WebhooksEnabled", true), portalUrl = config["Payroll:PortalUrl"],
                    signupBotCheck = captcha.Enabled ? captcha.Provider : null,
                },
                jurisdictions = SupportedJurisdictions.All,
                channels = Enum.GetValues<NotificationChannel>().Select(c => new
                {
                    channel = c.ToString(),
                    sent24h = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Sent).Sum(m => m.n),
                    failed24h = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Failed).Sum(m => m.n),
                    pending = messages.Where(m => m.Channel == c && m.Status == NotificationStatus.Pending).Sum(m => m.n),
                }),
            });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPut("/settings", async (PlatformSettingsBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            if (b.TrialDays is < 1 or > 90) throw new DomainException("A trial is 1 to 90 days.", "VALIDATION");
            if (b.GraceDays is < 0 or > 90) throw new DomainException("Grace is 0 to 90 days.", "VALIDATION");
            if (b.DataRetentionDays is < 30 or > 3650) throw new DomainException("Keep records 30 to 3,650 days after an organisation leaves.", "VALIDATION");
            if (b.PaymentReminderDays is < 0 or > 30) throw new DomainException("Remind 0 to 30 days before the due date (0: no reminder).", "VALIDATION");
            if (b.FinalNoticeDays is < 0 or > 30) throw new DomainException("Send the final notice 0 to 30 days before read-only (0: none).", "VALIDATION");
            if (b.InvoiceDueDays is < 1 or > 90) throw new DomainException("Invoices fall due 1 to 90 days after issue.", "VALIDATION");
            if (!string.IsNullOrWhiteSpace(b.SupportEmail) && !b.SupportEmail.Contains('@')) throw new DomainException("Enter a valid support email.", "VALIDATION");
            var pin = string.IsNullOrWhiteSpace(b.SellerTaxPin) ? null : KenyaIdentifiers.NormalisePin(b.SellerTaxPin);
            if (pin is not null && !KenyaIdentifiers.IsValidPin(pin, individual: false)) throw new DomainException("The KRA PIN should look like P051234567A.", "VALIDATION");
            var plan = string.IsNullOrWhiteSpace(b.DefaultPlan) ? null : b.DefaultPlan.Trim().ToLowerInvariant();
            if (plan is not null && !await db.Plans.AnyAsync(p => p.Code == plan && p.IsActive && p.IsPublic, ct))
                throw new DomainException($"The default plan must be an available plan offered on sign-up; '{plan}' isn't.", "VALIDATION");

            var row = await RowAsync(db, ct);
            var before = Snapshot(row);
            row.SignupEnabled = b.SignupEnabled; row.RequireEmailVerification = b.RequireEmailVerification; row.TrialDays = b.TrialDays;
            row.GraceDays = b.GraceDays; row.InvoiceDueDays = b.InvoiceDueDays; row.DefaultPlan = plan; row.SellerName = Clean(b.SellerName);
            row.SellerTaxPin = pin; row.SellerAddress = Clean(b.SellerAddress); row.PaymentInstructions = Clean(b.PaymentInstructions); row.SupportEmail = Clean(b.SupportEmail);
            row.DataRetentionDays = b.DataRetentionDays; row.PaymentReminderDays = b.PaymentReminderDays; row.FinalNoticeDays = b.FinalNoticeDays;
            row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.settings.updated", new { before, after = Snapshot(row) });
            await db.SaveChangesAsync(ct);
            settings.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/maintenance", async (MaintenanceBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var row = await RowAsync(db, ct);
            if (b.On && string.IsNullOrWhiteSpace(b.Message)) throw new DomainException("Tell customers what is happening and when it should end.", "VALIDATION");
            if (b.On == row.MaintenanceMode && !b.On) return Results.NoContent();
            row.MaintenanceMode = b.On;
            row.MaintenanceMessage = b.On ? b.Message!.Trim() : null;
            row.MaintenanceSince = b.On ? row.MaintenanceSince ?? DateTimeOffset.UtcNow : null;
            row.MaintenanceBy = b.On ? ctx.UserName : null;
            OperatorAudit(db, ctx, b.On ? "platform.maintenance.on" : "platform.maintenance.off", new { message = row.MaintenanceMessage });
            await db.SaveChangesAsync(ct);
            settings.Invalidate();
            return Results.Ok(settings.Maintenance());
        }).Need(PlatformPermissions.ConfigManage);
    }

    private static async Task<PlatformSettings> RowAsync(PayrollDbContext db, CancellationToken ct)
    {
        var row = await db.PlatformSettings.FirstOrDefaultAsync(s => s.Id == PlatformSettings.SingletonId, ct);
        if (row is null) { row = new PlatformSettings { Id = PlatformSettings.SingletonId }; db.PlatformSettings.Add(row); }
        return row;
    }

    private static object Snapshot(PlatformSettings r) => new
    {
        r.SignupEnabled, r.RequireEmailVerification, r.TrialDays, r.GraceDays, r.InvoiceDueDays, r.DefaultPlan, r.SellerName, r.SellerTaxPin, r.SellerAddress, r.PaymentInstructions, r.SupportEmail, r.DataRetentionDays, r.PaymentReminderDays, r.FinalNoticeDays,
    };

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>A platform-level change, recorded in the platform organisation where operators' own actions live.</summary>
    private static void OperatorAudit(PayrollDbContext db, ITenantContext ctx, string action, object details, string entityType = nameof(PlatformSettings), Guid? entityId = null) =>
        db.PayrollAuditLogs.Add(new PayrollAuditLog
        {
            TenantId = ctx.RequireTenant(), ActorId = ctx.UserId, ActorName = ctx.UserName, Action = action, EntityType = entityType, EntityId = entityId ?? PlatformSettings.SingletonId,
            IpAddress = ctx.IpAddress, Details = System.Text.Json.JsonSerializer.Serialize(details, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
        });
}
