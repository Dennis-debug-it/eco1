using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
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

public sealed record TenantDetailsBody(string Name, string DefaultJurisdiction, string DefaultCurrency);
public sealed record AddTenantAdminBody(string Email, string Name, string Reason);

/// <summary>
/// Organisation administration from the operator console: details, administrators, archiving and the onboarding
/// checklist. Every change is audited in the customer's own organisation, so their administrators can see it.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapTenantManagement(this RouteGroupBuilder g)
    {
        g.MapPut("/tenants/{id:guid}", async (Guid id, TenantDetailsBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, id, ct);
            var name = (b.Name ?? "").Trim();
            if (name.Length is < 2 or > 200) throw new DomainException("Enter the organisation's name.", "VALIDATION");
            var j = SupportedJurisdictions.Find(b.DefaultJurisdiction)
                ?? throw new DomainException($"Payroll can be run for: {string.Join(", ", SupportedJurisdictions.All.Select(x => $"{x.Name} ({x.Code})"))}.", "VALIDATION");
            var currency = (b.DefaultCurrency ?? "").Trim().ToUpperInvariant();
            if (currency != j.Currency) throw new DomainException($"{j.Name} payroll is paid in {j.Currency}.", "VALIDATION");
            var before = new { t.Name, t.DefaultJurisdiction, t.DefaultCurrency };
            t.Name = name; t.DefaultJurisdiction = j.Code; t.DefaultCurrency = currency;
            TenantAudit(db, ctx, id, "tenant.updated", new { before, after = new { t.Name, t.DefaultJurisdiction, t.DefaultCurrency } });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.TenantsManage);

        // For a customer locked out of their own account (their only administrator left, say). The operator never sees a
        // password: the new administrator gets a single-use link to choose one, and every existing administrator is told.
        g.MapPost("/tenants/{id:guid}/administrators", async (Guid id, AddTenantAdminBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify,
            IConfiguration config, ILoggerFactory logs, IWebHostEnvironment env, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, id, ct);
            if (t.IsArchived) throw new InvalidStateException("Restore the organisation before adding an administrator.");
            if (config["Auth:Mode"] == "Ecosys") throw new InvalidStateException("Accounts are managed in the shared Ecosys identity service on this server.");
            var email = (b.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@') || email.Length > 254) throw new DomainException("Enter a valid email address.", "VALIDATION");
            if (string.IsNullOrWhiteSpace(b.Name)) throw new DomainException("Enter the administrator's name.", "VALIDATION");
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Say why the customer needs this, e.g. who asked and how you confirmed it.", "VALIDATION");

            var users = await db.Users.Where(u => u.TenantId == id).ToListAsync(ct);
            var u = users.FirstOrDefault(x => x.Email == email);
            var now = DateTimeOffset.UtcNow;
            string? link = null;
            if (u is null)
            {
                // A password nobody knows; the link replaces it.
                u = new User { TenantId = id, Email = email, DisplayName = b.Name.Trim(), PasswordHash = PasswordHasher.Hash(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))), Roles = [Roles.TenantAdministrator] };
                link = PasswordResetEndpoints.IssueLink(u, config, now, PasswordResetEndpoints.InvitationLifetime);
                db.Users.Add(u);
            }
            else if (!u.IsActive) throw new InvalidStateException($"{email} has a deactivated account here. Add a different person, or ask the organisation to reactivate it.");
            else if (u.Roles.Contains(Roles.TenantAdministrator)) throw new DomainException($"{email} is already an administrator.", "DUPLICATE");
            else { u.Roles = [.. u.Roles, Roles.TenantAdministrator]; u.RotateSecurityStamp(); }

            TenantAudit(db, ctx, id, "tenant.admin.added", new { email, existingAccount = link is null, reason = b.Reason.Trim() });
            notify.Enqueue(NotificationChannel.Email, email, u.DisplayName, "tenant.admin.added", $"You are now an administrator of {t.Name} on Ecosys Payroll",
                link is null
                    ? $"Ecosys support made you an administrator of {t.Name} (organisation code '{t.Slug}'). Sign in as usual; you'll be asked to set up an authenticator app if you haven't yet."
                    : $"Ecosys support opened an administrator account for you in {t.Name} (organisation code '{t.Slug}'). Choose your password here: {link} . The link works once, for {PasswordResetEndpoints.InvitationLifetime.TotalDays:0} days. You'll then set up an authenticator app.",
                nameof(User), u.Id, id);
            foreach (var admin in users.Where(x => x.IsActive && x.Id != u.Id && x.Roles.Contains(Roles.TenantAdministrator)))
                notify.Enqueue(NotificationChannel.Email, admin.Email, admin.DisplayName, "tenant.admin.added.notice", $"A new administrator was added to {t.Name}",
                    $"Ecosys support added {u.DisplayName} ({email}) as an administrator of {t.Name}. Reason given: {b.Reason.Trim()}. If your organisation didn't ask for this, remove their administrator role under Settings and contact Ecosys support.",
                    nameof(User), u.Id, id);
            await db.SaveChangesAsync(ct);
            if (link is not null && env.IsDevelopment()) logs.CreateLogger("Platform").LogInformation("Administrator invitation link for {Email} in {Slug}: {Link}", email, t.Slug, link);
            return Results.Ok(new { userId = u.Id, email, invited = link is not null });
        }).Need(PlatformPermissions.TenantsManage);

        g.MapPost("/tenants/{id:guid}/archive", async (Guid id, ReasonBody b, ITenantContext ctx, PayrollDbContext db, EntitlementCache cache, SessionValidator sessions, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, id, ct);
            if (t.IsArchived) throw new InvalidStateException("The organisation is already archived.");
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give a reason for archiving.", "VALIDATION");
            var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == id, ct);
            var lapsedTrial = sub is { Status: SubscriptionStatus.Suspended, InTrialStage: true };
            if (sub is not null && sub.Status != SubscriptionStatus.Cancelled && !lapsedTrial)
                throw new InvalidStateException("Only a cancelled subscription, a lapsed trial or an operator-managed organisation can be archived. Cancel the subscription first.");
            if (await db.SubscriptionInvoices.AnyAsync(i => i.TenantId == id && i.Status == InvoiceStatus.Open, ct))
                throw new InvalidStateException("The organisation has unpaid invoices. Settle or void them first.");
            if (lapsedTrial)
            {
                sub!.Status = SubscriptionStatus.Cancelled; sub.CancelledAt = DateTimeOffset.UtcNow; sub.CancellationReason = $"Archived: {b.Reason.Trim()}";
                TenantAudit(db, ctx, id, "billing.subscription.cancelled", new { reason = sub.CancellationReason });
            }
            t.ArchivedAt = DateTimeOffset.UtcNow; t.ArchivedBy = ctx.UserName; t.ArchiveReason = b.Reason.Trim();
            t.IsActive = false; // nobody signs in to an archived organisation
            var ended = await EndSessionsAsync(db, id, ct);
            TenantAudit(db, ctx, id, "tenant.archived", new { reason = t.ArchiveReason });
            await db.SaveChangesAsync(ct);
            foreach (var u in ended) sessions.Invalidate(u);
            cache.Invalidate(id);
            return Results.NoContent();
        }).Need(PlatformPermissions.TenantsManage);

        g.MapPost("/tenants/{id:guid}/restore", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, id, ct);
            if (!t.IsArchived) throw new InvalidStateException("The organisation isn't archived.");
            if (t.DataDeletedAt is not null) throw new InvalidStateException("This organisation's records were deleted; there is nothing to restore.");
            var was = new { t.ArchivedAt, t.ArchiveReason };
            t.ArchivedAt = null; t.ArchivedBy = null; t.ArchiveReason = null; t.IsActive = true;
            TenantAudit(db, ctx, id, "tenant.restored", was);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.TenantsManage);
    }

    /// <summary>Signs everyone in the organisation out: blocking sign-in must also stop sessions already open.</summary>
    internal static async Task<List<Guid>> EndSessionsAsync(PayrollDbContext db, Guid tenantId, CancellationToken ct)
    {
        var users = await db.Users.Where(u => u.TenantId == tenantId && u.IsActive).ToListAsync(ct);
        foreach (var u in users) u.RotateSecurityStamp();
        return users.Select(u => u.Id).ToList();
    }

    /// <summary>A customer organisation; never the platform's own.</summary>
    private static async Task<Tenant> CustomerAsync(PayrollDbContext db, Guid id, CancellationToken ct)
    {
        var t = await db.Tenants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tenant", id);
        if (t.Slug == Ecosys.Payroll.Infrastructure.Seed.PlatformAdminProvisioner.PlatformSlug) throw new NotFoundException("Tenant", id);
        return t;
    }

    private static void TenantAudit(PayrollDbContext db, ITenantContext ctx, Guid tenantId, string action, object details) =>
        db.PayrollAuditLogs.Add(new PayrollAuditLog
        {
            TenantId = tenantId, ActorId = ctx.UserId, ActorName = ctx.UserName, Action = action, EntityType = nameof(Tenant), EntityId = tenantId, IpAddress = ctx.IpAddress,
            Details = System.Text.Json.JsonSerializer.Serialize(details, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
        });

    /// <summary>How far the organisation has got with setting up. Yes/no answers only: no names, figures or payroll data.</summary>
    private static async Task<object> OnboardingAsync(PayrollDbContext db, Tenant t, Subscription? sub, CancellationToken ct)
    {
        var id = t.Id;
        var entities = await db.LegalEntities.Where(l => l.TenantId == id && l.IsActive).Select(l => new { l.NssfEmployerNumber, l.ShifEmployerNumber }).ToListAsync(ct);
        var admins = (await db.Users.Where(u => u.TenantId == id && u.IsActive).ToListAsync(ct)).Where(u => u.Roles.Contains(Roles.TenantAdministrator)).ToList();
        PayrollRunStatus[] calculated = [PayrollRunStatus.Calculated, PayrollRunStatus.UnderReview, PayrollRunStatus.Approved, PayrollRunStatus.PaymentProcessing, PayrollRunStatus.Paid, PayrollRunStatus.Finalised];
        PayrollRunStatus[] approved = [PayrollRunStatus.Approved, PayrollRunStatus.PaymentProcessing, PayrollRunStatus.Paid, PayrollRunStatus.Finalised];
        var items = new List<object>
        {
            Step("admin_verified", "An administrator has confirmed their email", admins.Any(a => a.EmailVerificationTokenHash == null)),
            Step("admin_mfa", "An administrator has set up an authenticator app", admins.Any(a => a.MfaEnabled)),
            Step("statutory_numbers", "Every company has its NSSF and SHA employer numbers", entities.Count > 0 && entities.All(e => !string.IsNullOrWhiteSpace(e.NssfEmployerNumber) && !string.IsNullOrWhiteSpace(e.ShifEmployerNumber))),
            Step("employees", "Employees are on the books", await db.Employees.AnyAsync(e => e.TenantId == id, ct)),
            Step("first_run", "A payroll has been calculated", await db.PayrollRuns.AnyAsync(r => r.TenantId == id && calculated.Contains(r.Status), ct)),
            Step("first_approval", "A payroll has been approved", await db.PayrollRuns.AnyAsync(r => r.TenantId == id && approved.Contains(r.Status), ct)),
        };
        if (t.MigrationStartedAt is not null) items.Add(Step("go_live", "Go-live signed after moving from the old system", t.GoLiveSignedAt is not null));
        if (sub is not null) items.Add(Step("billing", "Billing details confirmed", sub.ActivatedAt is not null || sub.CurrentPeriodStart is not null));
        return items;

        static object Step(string key, string label, bool done) => new { key, label, done };
    }
}
