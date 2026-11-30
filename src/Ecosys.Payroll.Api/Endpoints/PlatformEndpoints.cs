using System.Text.RegularExpressions;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record PlatformProvisionRequest(string OrganisationName, string Slug, string? LegalEntityName, string KraPin, string AdminEmail, string AdminName, string? PlanCode, bool Trial = true);
public sealed record PlanCodeBody(string PlanCode, BillingInterval? Interval = null);
public sealed record IntervalBody(BillingInterval Interval);
public sealed record ExtendTrialBody(DateOnly Until);
public sealed record ReasonBody(string Reason);
public sealed record RecordPaymentBody(decimal Amount, BillingPaymentMethod Method, string Reference, DateTimeOffset? ReceivedAt, string? Notes);
public sealed record PlanBody(string Code, string Name, string? Description, decimal MonthlyBaseFee, int IncludedEmployees, decimal PricePerAdditionalEmployee,
    int? MaxEmployees, int? MaxLegalEntities, List<string>? Features, bool IsPublic, bool IsActive, int SortOrder, string? Currency, int? MaxUsers = null,
    decimal? QuarterlyDiscountPercent = null, decimal? AnnualDiscountPercent = null, List<UsagePriceBody>? UsagePrices = null);
/// <summary>Null <see cref="PlanBody.UsagePrices"/> keeps a plan's usage prices; an empty list removes them.</summary>
public sealed record UsagePriceBody(string Meter, decimal Included, decimal UnitSize, decimal PricePerUnit);

/// <summary>
/// The operator console: customers, subscriptions, invoices, payments and the price list. Operators only (see
/// <see cref="Roles.Platform"/>), signed in to the platform organisation, and each endpoint checks its own
/// <see cref="PlatformPermissions"/>. Shows account and billing data, never payroll or employee records.
/// </summary>
public static partial class PlatformEndpoints
{
    public static void MapPlatform(this WebApplication app)
    {
        var g = app.MapGroup("/api/platform").RequireAuthorization().AddEndpointFilter(async (c, next) =>
        {
            var ctx = c.HttpContext.RequestServices.GetRequiredService<ITenantContext>();
            if (!ctx.IsOperator() || ctx.ApiClientId is not null) throw new ForbiddenException("Platform operators only.");
            var db = c.HttpContext.RequestServices.GetRequiredService<PayrollDbContext>();
            // Operator accounts live in the platform organisation; an operator role anywhere else grants nothing.
            if (!await db.Tenants.AnyAsync(t => t.Id == ctx.TenantId && t.Slug == PlatformAdminProvisioner.PlatformSlug, c.HttpContext.RequestAborted))
                throw new ForbiddenException("Platform operators only.");
            // The console works across organisations; isolation comes back on when the request is done.
            using var isolationOff = db.SuppressTenantIsolation();
            return await next(c);
        });

        // What the signed-in operator may do, so the console shows only what the server will allow.
        g.MapGet("/me", (ITenantContext ctx) => Results.Ok(new
        {
            ctx.UserId, ctx.UserName, roles = ctx.Roles.Where(Roles.IsPlatform).Order(),
            permissions = PlatformPermissions.All.Where(ctx.Has),
        }));

        g.MapGet("/overview", async (ITenantContext ctx, PayrollDbContext db, SaasOptions options, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var today = BusinessClock.Today();
            var subs = await db.Subscriptions.ToListAsync(ct);
            var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);
            var headcounts = await Headcounts(db, ct);
            var paying = subs.Where(s => s.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue).ToList();
            var mrr = paying.Sum(s => InvoiceCalculator.MonthlyRecurring(plans[s.PlanId], headcounts.GetValueOrDefault(s.TenantId), s.Interval));
            var open = await db.SubscriptionInvoices.Where(i => i.Status == InvoiceStatus.Open).Select(i => new { i.Total, i.AmountPaid, i.DueOn }).ToListAsync(ct);
            var attention = new Attention(
                TrialsEndingThisWeek: subs.Count(s => s.Status == SubscriptionStatus.Trialing && s.TrialEndsOn <= today.AddDays(7)),
                PastDue: subs.Count(s => s.Status == SubscriptionStatus.PastDue),
                ReadOnly: subs.Count(s => s.IsReadOnly && !s.InTrialStage),
                SignInBlocked: await db.Tenants.CountAsync(t => !t.IsActive && t.ArchivedAt == null && t.Slug != PlatformAdminProvisioner.PlatformSlug, ct),
                OverdueInvoices: money ? open.Count(i => i.DueOn < today) : null,
                OpenAlerts: await db.PlatformAlerts.CountAsync(a => a.AcknowledgedAt == null && a.Severity != AlertSeverity.Info, ct));
            return Results.Ok(new
            {
                saas = options.Enabled,
                tenants = await db.Tenants.CountAsync(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null, ct),
                managed = await db.Tenants.CountAsync(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null && !db.Subscriptions.Any(s => s.TenantId == t.Id), ct),
                archived = await db.Tenants.CountAsync(t => t.ArchivedAt != null, ct),
                byStatus = subs.GroupBy(s => s.Status).ToDictionary(x => x.Key.ToString(), x => x.Count()),
                // Revenue and balances need billing rights.
                mrrExVat = money ? mrr : (decimal?)null,
                currency = "KES",
                openBalance = money ? open.Sum(i => i.Total - i.AmountPaid) : (decimal?)null,
                overdueBalance = money ? open.Where(i => i.DueOn < today).Sum(i => i.Total - i.AmountPaid) : (decimal?)null,
                trialsEndingThisWeek = subs.Count(s => s.Status == SubscriptionStatus.Trialing && s.TrialEndsOn <= today.AddDays(7)),
                signupsLast30Days = subs.Count(s => s.CreatedAt >= DateTimeOffset.UtcNow.AddDays(-30)),
                employeesUnderManagement = headcounts.Values.Sum(),
                users = await UserCountsAsync(db, ct),
                attention,
                pendingActions = attention.Total,
                // Subscriptions whose billing period ends soon (the next invoice). Billing rights only.
                renewalsDue = money ? await RenewalsDueAsync(db, plans, today, ct) : null,
                recentSignups = await RecentSignupsAsync(db, ct),
                recentActivity = await OperatorActivityAsync(db, ctx, 15, ct),
                health = ctx.Has(PlatformPermissions.MonitorRead) ? await HealthSummaryAsync(db, ct) : null,
            });
        }).Need(PlatformPermissions.TenantsRead);

        g.MapGet("/tenants", async (string? status, string? q, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            // The operator's own organisation is not a customer.
            // Archived organisations are closed: listed only when asked for.
            var archived = string.Equals(status, "Archived", StringComparison.OrdinalIgnoreCase);
            var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && (t.ArchivedAt != null) == archived).OrderBy(t => t.Name).ToListAsync(ct);
            var subs = await db.Subscriptions.ToDictionaryAsync(s => s.TenantId, ct);
            var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);
            var headcounts = await Headcounts(db, ct);
            var balances = (await db.SubscriptionInvoices.Where(i => i.Status == InvoiceStatus.Open).Select(i => new { i.TenantId, i.Total, i.AmountPaid }).ToListAsync(ct))
                .GroupBy(i => i.TenantId).ToDictionary(x => x.Key, x => x.Sum(i => i.Total - i.AmountPaid));
            var lastLogin = (await db.Users.Where(u => u.LastLoginAt != null).Select(u => new { u.TenantId, u.LastLoginAt }).ToListAsync(ct))
                .GroupBy(u => u.TenantId).ToDictionary(x => x.Key, x => x.Max(u => u.LastLoginAt));
            var rows = tenants.Select(t =>
            {
                var s = subs.GetValueOrDefault(t.Id);
                var p = s is null ? null : plans[s.PlanId];
                return new
                {
                    t.Id, t.Name, t.Slug, t.IsActive, t.CreatedAt, status = t.IsArchived ? "Archived" : s?.Status.ToString() ?? "Managed", plan = p?.Name, planCode = p?.Code, trialEndsOn = s?.TrialEndsOn,
                    employees = headcounts.GetValueOrDefault(t.Id), balance = money ? balances.GetValueOrDefault(t.Id) : (decimal?)null, lastLoginAt = lastLogin.GetValueOrDefault(t.Id),
                    suspensionReason = s?.SuspensionReason, cancelAtPeriodEnd = s?.CancelAtPeriodEnd ?? false,
                };
            });
            if (!string.IsNullOrWhiteSpace(status)) rows = rows.Where(r => r.status.Equals(status, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(q)) rows = rows.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Slug.Contains(q, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(rows.ToList());
        }).Need(PlatformPermissions.TenantsRead);

        g.MapGet("/tenants/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var t = await db.Tenants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tenant", id);
            var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == id, ct);
            var plan = sub is null ? null : await db.Plans.IgnoreQueryFilters().FirstAsync(p => p.Id == sub.PlanId, ct);
            var users = (await db.Users.Where(u => u.TenantId == id).ToListAsync(ct));
            return Results.Ok(new
            {
                tenant = new { t.Id, t.Name, t.Slug, t.IsActive, t.CreatedAt, t.DefaultJurisdiction, t.DefaultCurrency, t.ArchivedAt, t.ArchivedBy, t.ArchiveReason },
                onboarding = await OnboardingAsync(db, t, sub, ct),
                jurisdictions = SupportedJurisdictions.All,
                // Where the customer is in moving off their previous payroll system. State only: no employee or payroll figures.
                migration = new { inMigration = t.InMigration, t.MigrationStartedAt, t.GoLiveSignedAt, t.GoLiveSignedBy, t.GoLiveFrom },
                subscription = sub, plan = plan is null ? null : money ? BillingEndpoints.PlanView(plan) : new { plan.Id, plan.Code, plan.Name },
                usage = new
                {
                    employees = await db.Employees.CountAsync(e => e.TenantId == id && SubscriptionService.CountedStatuses.Contains(e.Status), ct),
                    legalEntities = await db.LegalEntities.CountAsync(l => l.TenantId == id, ct),
                    users = users.Count(u => u.IsActive),
                    payrollRuns = await db.PayrollRuns.CountAsync(r => r.TenantId == id, ct),
                },
                // Contacts only: who to talk to about the account. No employee or payroll data.
                administrators = users.Where(u => u.IsActive && u.Roles.Contains(Roles.TenantAdministrator)).Select(u => new { u.Email, u.DisplayName, u.LastLoginAt, u.MfaEnabled, emailVerified = u.EmailVerificationTokenHash == null }),
                // Invoices, payments and billing history need billing rights.
                invoices = money ? await db.SubscriptionInvoices.Where(i => i.TenantId == id).OrderByDescending(i => i.PeriodStart).ToListAsync(ct) : [],
                payments = money ? await db.SubscriptionPayments.Where(p => p.TenantId == id).OrderByDescending(p => p.ReceivedAt).ToListAsync(ct) : [],
                history = await db.PayrollAuditLogs.Where(a => a.TenantId == id && (money && a.Action.StartsWith("billing.") || a.Action.StartsWith("tenant.")))
                    .OrderByDescending(a => a.OccurredAt).Take(50).Select(a => new { a.Action, a.ActorName, a.OccurredAt, a.Details }).ToListAsync(ct),
            });
        }).Need(PlatformPermissions.TenantsRead);

        g.MapPost("/tenants", async (PlatformProvisionRequest req, TenantProvisioner provisioner, BillingService billing, PayrollDbContext db, NotificationService notify,
            IConfiguration config, ILoggerFactory logs, IWebHostEnvironment env, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var r = await ProvisionFromConsoleAsync(req, provisioner, billing, db, notify, config, ct);
            await tx.CommitAsync(ct);
            LogInvitation(r, logs, env);
            return Results.Ok(new { tenantId = r.TenantId, slug = r.Slug, adminEmail = r.AdminEmail, invited = true });
        }).Need(PlatformPermissions.TenantsManage);

        g.MapPost("/tenants/{id:guid}/subscription", async (Guid id, PlanCodeBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.StartSubscriptionAsync(id, b.PlanCode, BusinessClock.Today(), ct, b.Interval ?? BillingInterval.Monthly))).Need(PlatformPermissions.BillingManage);
        g.MapPost("/tenants/{id:guid}/interval", async (Guid id, IntervalBody b, BillingService billing, CancellationToken ct) =>
        {
            var (sub, from) = await billing.SetIntervalAsync(id, b.Interval, ct);
            return Results.Ok(new { sub.Interval, sub.NextInterval, effectiveFrom = from });
        }).Need(PlatformPermissions.BillingManage);
        g.MapPost("/tenants/{id:guid}/plan", async (Guid id, PlanCodeBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.AssignPlanAsync(id, b.PlanCode, ct))).Need(PlatformPermissions.BillingManage);
        g.MapPost("/tenants/{id:guid}/extend-trial", async (Guid id, ExtendTrialBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.ExtendTrialAsync(id, b.Until, BusinessClock.Today(), ct))).Need(PlatformPermissions.BillingManage);
        g.MapPost("/tenants/{id:guid}/suspend", async (Guid id, ReasonBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.SuspendAsync(id, b.Reason, ct))).Need(PlatformPermissions.BillingManage);
        g.MapPost("/tenants/{id:guid}/reactivate", async (Guid id, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.ReactivateAsync(id, BusinessClock.Today(), ct))).Need(PlatformPermissions.BillingManage);

        // Blocks every sign-in to the organisation (abuse, legal hold). Billing suspension is the usual tool; this is the hard stop.
        g.MapPost("/tenants/{id:guid}/access", async (Guid id, AccessBody b, ITenantContext ctx, PayrollDbContext db, SessionValidator sessions, CancellationToken ct) =>
        {
            var t = await db.Tenants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tenant", id);
            if (t.Id == ctx.TenantId && !b.Enabled) throw new DomainException("You can't disable sign-in to your own organisation.", "VALIDATION");
            if (t.IsArchived) throw new InvalidStateException("The organisation is archived. Restore it to allow sign-in again.");
            if (!b.Enabled && string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give a reason for blocking sign-in.", "VALIDATION");
            t.IsActive = b.Enabled;
            var ended = b.Enabled ? new List<Guid>() : await EndSessionsAsync(db, id, ct);
            db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = id, ActorId = ctx.UserId, ActorName = ctx.UserName, Action = b.Enabled ? "tenant.access.enabled" : "tenant.access.disabled", EntityType = "Tenant", EntityId = id, Details = System.Text.Json.JsonSerializer.Serialize(new { reason = b.Reason }), IpAddress = ctx.IpAddress });
            await db.SaveChangesAsync(ct);
            foreach (var u in ended) sessions.Invalidate(u);
            return Results.NoContent();
        }).Need(PlatformPermissions.TenantsManage);

        g.MapGet("/invoices", async (string? status, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.SubscriptionInvoices.AsQueryable();
            if (Enum.TryParse<InvoiceStatus>(status, true, out var s)) q = q.Where(i => i.Status == s);
            var today = BusinessClock.Today();
            var rows = await q.OrderByDescending(i => i.IssuedOn).ThenByDescending(i => i.Number).Take(500)
                .Join(db.Tenants, i => i.TenantId, t => t.Id, (i, t) => new { i, tenant = t.Name, t.Slug }).ToListAsync(ct);
            return Results.Ok(rows.Select(r => new { r.i.Id, r.i.TenantId, r.tenant, r.Slug, r.i.Number, r.i.PlanName, r.i.PeriodStart, r.i.PeriodEnd, r.i.IssuedOn, r.i.DueOn, r.i.Currency, r.i.Total, r.i.AmountPaid, r.i.Balance, r.i.Status, overdue = r.i.Status == InvoiceStatus.Open && r.i.DueOn < today }));
        }).Need(PlatformPermissions.BillingRead);

        g.MapPost("/invoices/{id:guid}/payments", async (Guid id, RecordPaymentBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
        {
            var inv = await billing.RecordPaymentAsync(id, b.Amount, b.Method, b.Reference, b.ReceivedAt, b.Notes, BusinessClock.Today(), ct);
            cache.Invalidate(inv.TenantId);
            return Results.Ok(new { inv.Id, inv.Number, inv.Status, inv.AmountPaid, inv.Balance });
        }).Need(PlatformPermissions.BillingManage);

        g.MapPost("/invoices/{id:guid}/void", async (Guid id, ReasonBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
        {
            var inv = await billing.VoidInvoiceAsync(id, b.Reason, BusinessClock.Today(), ct);
            cache.Invalidate(inv.TenantId);
            return Results.Ok(new { inv.Id, inv.Number, inv.Status });
        }).Need(PlatformPermissions.BillingManage);

        g.MapGet("/invoices/{id:guid}/pdf", async (Guid id, PayrollDbContext db, SaasOptions options, PlatformDocumentService docs, CancellationToken ct) =>
        {
            var inv = await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw new NotFoundException(nameof(SubscriptionInvoice), id);
            var name = await db.Tenants.Where(t => t.Id == inv.TenantId).Select(t => t.Name).FirstAsync(ct);
            return Results.File(InvoiceRenderer.Render(inv, name, options, await docs.LookAsync(DocumentTemplateDefaults.Invoice, ct)), "application/pdf", $"{inv.Number}.pdf");
        }).Need(PlatformPermissions.BillingRead);

        // Runs the billing cycle now (it also runs every few hours in the background).
        g.MapPost("/billing/run", async (BillingService billing, CancellationToken ct) => Results.Ok(await billing.RunCycleAsync(BusinessClock.Today(), ct)))
            .Need(PlatformPermissions.BillingManage);

        g.MapGet("/plans", async (PayrollDbContext db, CancellationToken ct) =>
        {
            var counts = await db.Subscriptions.GroupBy(s => s.PlanId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok((await db.Plans.OrderBy(p => p.SortOrder).ToListAsync(ct)).Select(p => new { plan = BillingEndpoints.PlanView(p), subscribers = counts.GetValueOrDefault(p.Id) }));
        }).Need(PlatformPermissions.BillingRead, PlatformPermissions.TenantsManage);

        g.MapPost("/plans", async (PlanBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var code = (b.Code ?? "").Trim().ToLowerInvariant();
            if (!CodeRx().IsMatch(code)) throw new DomainException("Plan codes are 2–30 lowercase letters, digits, hyphens or underscores.", "VALIDATION");
            if (await db.Plans.IgnoreQueryFilters().AnyAsync(p => p.Code == code, ct)) throw new DomainException($"A plan with code '{code}' already exists.", "DUPLICATE");
            var p = new Plan { Code = code, Name = "" };
            Apply(p, b);
            db.Plans.Add(p);
            PlatformAudit(db, ctx, "platform.plan.created", p.Id, new { p.Code, p.MonthlyBaseFee, p.PricePerAdditionalEmployee });
            await db.SaveChangesAsync(ct);
            return Results.Ok(BillingEndpoints.PlanView(p));
        }).Need(PlatformPermissions.PlansManage);

        g.MapPut("/plans/{id:guid}", async (Guid id, PlanBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var p = await db.Plans.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(Plan), id);
            var before = BillingEndpoints.PlanView(p);
            Apply(p, b);
            PlatformAudit(db, ctx, "platform.plan.updated", p.Id, new { before, after = BillingEndpoints.PlanView(p) });
            await db.SaveChangesAsync(ct);
            return Results.Ok(BillingEndpoints.PlanView(p));
        }).Need(PlatformPermissions.PlansManage);

        g.MapTenantManagement();
        g.MapEntitlements();
        g.MapSubscriptions();
        g.MapUsers();
        g.MapSettings();
        g.MapEmailDelivery();
        g.MapCrm();
        g.MapFinance();
        g.MapDocuments();
        g.MapSecurity();
        g.MapMonitoring();
        g.MapReferenceData();
        g.MapOperatorSupportAccess();
        g.MapOperatorAnnouncements();
        g.MapUsage();
        g.MapTickets();
        g.MapDataManagement();
        g.MapOperatorMpesa();
        g.MapFeatureFlags();
        g.MapOperatorAccounts();
    }

    /// <summary>Requires any one of <paramref name="permissions"/>. The group filter has already checked the caller is an operator.</summary>
    public static RouteHandlerBuilder Need(this RouteHandlerBuilder b, params string[] permissions) => b.AddEndpointFilter(async (c, next) =>
    {
        var ctx = c.HttpContext.RequestServices.GetRequiredService<ITenantContext>();
        if (!permissions.Any(ctx.Has)) throw new ForbiddenException($"Permission '{permissions[0]}' is required.");
        return await next(c);
    });

    public sealed record AccessBody(bool Enabled, string? Reason);

    /// <summary>Things an operator should look at. <see cref="OverdueInvoices"/> is null without billing rights.</summary>
    public sealed record Attention(int TrialsEndingThisWeek, int PastDue, int ReadOnly, int SignInBlocked, int? OverdueInvoices, int OpenAlerts = 0)
    {
        public int Total => TrialsEndingThisWeek + PastDue + SignInBlocked + (OverdueInvoices ?? 0) + OpenAlerts;
    }

    /// <summary>People who can sign in to customer organisations (operators excluded).</summary>
    private static async Task<object> UserCountsAsync(PayrollDbContext db, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-30);
        var users = db.Users.Where(u => u.IsActive && !db.Tenants.Any(t => t.Id == u.TenantId && t.Slug == PlatformAdminProvisioner.PlatformSlug));
        return new { total = await users.CountAsync(ct), activeLast30Days = await users.CountAsync(u => u.LastLoginAt >= since, ct) };
    }

    private static async Task<object> RenewalsDueAsync(PayrollDbContext db, Dictionary<Guid, Plan> plans, DateOnly today, CancellationToken ct)
    {
        var until = today.AddDays(14);
        var due = await db.Subscriptions.Where(s => (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.PastDue) && s.CurrentPeriodEnd >= today && s.CurrentPeriodEnd <= until)
            .Join(db.Tenants, s => s.TenantId, t => t.Id, (s, t) => new { s.TenantId, t.Name, s.PlanId, s.CurrentPeriodEnd, s.CancelAtPeriodEnd, s.Status })
            .OrderBy(x => x.CurrentPeriodEnd).Take(20).ToListAsync(ct);
        return due.Select(x => new { x.TenantId, x.Name, plan = plans[x.PlanId].Name, periodEnd = x.CurrentPeriodEnd, x.CancelAtPeriodEnd, status = x.Status.ToString() });
    }

    private static async Task<object> RecentSignupsAsync(PayrollDbContext db, CancellationToken ct)
    {
        var rows = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug).OrderByDescending(t => t.CreatedAt).Take(5)
            .Select(t => new { t.Id, t.Name, t.Slug, t.CreatedAt, status = db.Subscriptions.Where(s => s.TenantId == t.Id).Select(s => (SubscriptionStatus?)s.Status).FirstOrDefault() })
            .ToListAsync(ct);
        return rows.Select(r => new { r.Id, r.Name, r.Slug, r.CreatedAt, status = r.status?.ToString() ?? "Managed" });
    }

    /// <summary>
    /// What operators did lately, wherever it was recorded. Action names only: details can hold amounts or reasons.
    /// Sign-ins and other security events are left out; they belong in the security view.
    /// </summary>
    internal static async Task<object> OperatorActivityAsync(PayrollDbContext db, ITenantContext ctx, int take, CancellationToken ct)
    {
        var operators = db.Users.Where(u => u.TenantId == ctx.TenantId).Select(u => (Guid?)u.Id);
        var rows = await db.PayrollAuditLogs.Where(a => operators.Contains(a.ActorId) && !a.Action.StartsWith("auth.")).OrderByDescending(a => a.OccurredAt).Take(take)
            .Select(a => new { a.Action, a.ActorName, a.OccurredAt, a.TenantId, a.EntityType, a.EntityId }).ToListAsync(ct);
        var ids = rows.Select(r => r.TenantId).Distinct().ToList();
        var names = await db.Tenants.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Slug == PlatformAdminProvisioner.PlatformSlug ? null : t.Name, ct);
        return rows.Select(r => new { r.Action, r.ActorName, r.OccurredAt, tenantId = names.GetValueOrDefault(r.TenantId) is null ? (Guid?)null : r.TenantId, tenant = names.GetValueOrDefault(r.TenantId) });
    }

    /// <summary>A quick health reading for the dashboard. The monitoring page has the detail.</summary>
    private static async Task<object> HealthSummaryAsync(PayrollDbContext db, CancellationToken ct)
    {
        var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
        return new
        {
            database = "ok",
            notificationsPending = await db.NotificationMessages.CountAsync(m => m.Status == Domain.Payroll.NotificationStatus.Pending, ct),
            notificationsFailed24h = await db.NotificationMessages.CountAsync(m => m.Status == Domain.Payroll.NotificationStatus.Failed && m.CreatedAt > dayAgo, ct),
            webhooksFailed24h = await db.WebhookDeliveries.CountAsync(w => w.Status == Domain.Integration.WebhookDeliveryStatus.Failed && w.CreatedAt > dayAgo, ct),
        };
    }

    private static IResult Done(EntitlementCache cache, Guid tenantId, Subscription sub)
    {
        cache.Invalidate(tenantId);
        return Results.Ok(new { sub.Id, sub.Status, sub.TrialEndsOn, sub.CurrentPeriodStart, sub.CurrentPeriodEnd, sub.SuspensionReason });
    }

    private static void Apply(Plan p, PlanBody b)
    {
        if (string.IsNullOrWhiteSpace(b.Name)) throw new DomainException("Enter a plan name.", "VALIDATION");
        if (b.MonthlyBaseFee < 0 || b.PricePerAdditionalEmployee < 0 || b.IncludedEmployees < 0) throw new DomainException("Prices and included employees cannot be negative.", "VALIDATION");
        if (b.MaxEmployees is < 1 || b.MaxLegalEntities is < 1 || b.MaxUsers is < 1) throw new DomainException("Limits must be at least 1, or empty for no limit.", "VALIDATION");
        if (b.QuarterlyDiscountPercent is < 0 or > 50 || b.AnnualDiscountPercent is < 0 or > 50) throw new DomainException("Discounts are 0 to 50%, or empty when the plan isn't offered that way.", "VALIDATION");
        if (b.MaxEmployees is { } max && max < b.IncludedEmployees) throw new DomainException("The employee limit cannot be lower than the included employees.", "VALIDATION");
        foreach (var u in b.UsagePrices ?? [])
        {
            if (!UsageMeters.Labels.ContainsKey(u.Meter)) throw new DomainException($"Unknown usage meter '{u.Meter}'. Use one of: {string.Join(", ", UsageMeters.All)}.", "VALIDATION");
            if (u.Included < 0 || u.PricePerUnit < 0) throw new DomainException("Usage allowances and prices cannot be negative.", "VALIDATION");
            if (u.UnitSize <= 0) throw new DomainException("Charge usage per 1 or more (e.g. per 1,000 API calls).", "VALIDATION");
        }
        if ((b.UsagePrices ?? []).GroupBy(u => u.Meter).Any(g => g.Count() > 1)) throw new DomainException("Price each kind of usage once.", "VALIDATION");
        var unknown = (b.Features ?? []).Except(PlanFeatures.All).ToList();
        if (unknown.Count > 0) throw new DomainException($"Unknown features: {string.Join(", ", unknown)}.", "VALIDATION");
        p.Name = b.Name.Trim(); p.Description = b.Description?.Trim(); p.MonthlyBaseFee = b.MonthlyBaseFee; p.IncludedEmployees = b.IncludedEmployees;
        p.PricePerAdditionalEmployee = b.PricePerAdditionalEmployee; p.MaxEmployees = b.MaxEmployees; p.MaxLegalEntities = b.MaxLegalEntities; p.MaxUsers = b.MaxUsers;
        p.QuarterlyDiscountPercent = b.QuarterlyDiscountPercent; p.AnnualDiscountPercent = b.AnnualDiscountPercent;
        if (b.UsagePrices is not null)
            p.UsagePrices = b.UsagePrices.Select(u => new UsagePrice { Meter = u.Meter, Included = u.Included, UnitSize = u.UnitSize, PricePerUnit = u.PricePerUnit }).ToList();
        p.Features = (b.Features ?? []).Distinct().ToList(); p.IsPublic = b.IsPublic; p.IsActive = b.IsActive; p.SortOrder = b.SortOrder;
        if (!string.IsNullOrWhiteSpace(b.Currency)) p.Currency = b.Currency.Trim().ToUpperInvariant();
    }

    private static void PlatformAudit(PayrollDbContext db, ITenantContext ctx, string action, Guid id, object details) =>
        db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = Guid.Empty, ActorId = ctx.UserId, ActorName = ctx.UserName, Action = action, EntityType = nameof(Plan), EntityId = id, Details = System.Text.Json.JsonSerializer.Serialize(details, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)), IpAddress = ctx.IpAddress });

    private static async Task<Dictionary<Guid, int>> Headcounts(PayrollDbContext db, CancellationToken ct) =>
        await db.Employees.Where(e => SubscriptionService.CountedStatuses.Contains(e.Status)).GroupBy(e => e.TenantId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);

    [GeneratedRegex("^[a-z0-9_-]{2,30}$")] private static partial Regex CodeRx();

    /// <summary>
    /// Opens an organisation from the console: provisions it, starts the plan, and emails its administrator a single-use
    /// link to choose a password. The operator never sees a password. The caller holds the transaction and saves.
    /// Note that provisioning switches the request's tenant context to the new organisation.
    /// </summary>
    private static async Task<ConsoleProvisioned> ProvisionFromConsoleAsync(PlatformProvisionRequest req, TenantProvisioner provisioner, BillingService billing, PayrollDbContext db,
        NotificationService notify, IConfiguration config, CancellationToken ct)
    {
        if (config["Auth:Mode"] == "Ecosys") throw new InvalidStateException("Accounts are managed in the shared Ecosys identity service on this server.");
        var r = await provisioner.ProvisionAsync(new TenantProvisionRequest(req.OrganisationName, req.Slug, string.IsNullOrWhiteSpace(req.LegalEntityName) ? req.OrganisationName : req.LegalEntityName,
            req.KraPin, req.AdminEmail, req.AdminName), ct);
        if (!string.IsNullOrWhiteSpace(req.PlanCode))
        {
            if (req.Trial) { await billing.StartTrialAsync(r.TenantId, req.PlanCode, req.OrganisationName.Trim(), r.AdminEmail, BusinessClock.Today(), ct); await db.SaveChangesAsync(ct); }
            else await billing.StartSubscriptionAsync(r.TenantId, req.PlanCode, BusinessClock.Today(), ct);
        }
        var admin = await db.Users.FirstAsync(u => u.Id == r.AdminUserId, ct);
        var link = PasswordResetEndpoints.IssueLink(admin, config, DateTimeOffset.UtcNow, PasswordResetEndpoints.InvitationLifetime);
        notify.Enqueue(NotificationChannel.Email, admin.Email, admin.DisplayName, "platform.welcome", $"Welcome to Ecosys Payroll: set up {req.OrganisationName.Trim()}",
            $"Hello {admin.DisplayName.Split(' ')[0]},\n\nYour organisation {req.OrganisationName.Trim()} is ready on Ecosys Payroll. Your organisation code is '{r.Slug}'.\n\n"
            + $"Choose your password here: {link}\n\nThe link works once, for {PasswordResetEndpoints.InvitationLifetime.TotalDays:0} days. After that you'll set up two-step verification and can start adding your company details and employees.",
            nameof(Domain.Identity.User), admin.Id, r.TenantId);
        await db.SaveChangesAsync(ct);
        return new ConsoleProvisioned(r.TenantId, r.Slug, r.AdminEmail, link);
    }

    private sealed record ConsoleProvisioned(Guid TenantId, string Slug, string AdminEmail, string Link);

    private static void LogInvitation(ConsoleProvisioned r, ILoggerFactory logs, IWebHostEnvironment env)
    {
        if (env.IsDevelopment()) logs.CreateLogger("Platform").LogInformation("Administrator invitation link for {Email} in {Slug}: {Link}", r.AdminEmail, r.Slug, r.Link);
    }
}
