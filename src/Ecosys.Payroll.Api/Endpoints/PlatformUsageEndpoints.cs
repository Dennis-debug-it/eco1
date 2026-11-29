using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary>Usage across the platform and per organisation, from the daily snapshots. Counts only.</summary>
public static partial class PlatformEndpoints
{
    private static void MapUsage(this RouteGroupBuilder g)
    {
        g.MapGet("/usage", async (int? days, PayrollDbContext db, CancellationToken ct) =>
        {
            var window = Math.Clamp(days ?? 30, 7, 365);
            var from = BusinessClock.Today().AddDays(-window + 1);
            var rows = await db.TenantUsageSnapshots.Where(s => s.Day >= from).AsNoTracking().ToListAsync(ct);
            var names = await db.Tenants.Where(t => t.ArchivedAt == null).ToDictionaryAsync(t => t.Id, t => new { t.Name, t.Slug }, ct);
            var series = rows.GroupBy(r => r.Day).OrderBy(x => x.Key).Select(x => new
            {
                day = x.Key, employees = x.Sum(r => r.Employees), staffUsers = x.Sum(r => r.StaffUsers), selfServiceUsers = x.Sum(r => r.SelfServiceUsers),
                apiCalls = x.Sum(r => r.ApiCalls), messages = x.Sum(r => r.EmailsSent + r.SmsSent + r.WhatsAppSent), payrollRuns = x.Sum(r => r.PayrollRunsFinalised),
                storageBytes = x.Sum(r => r.StorageBytes), webhooks = x.Sum(r => r.WebhooksDelivered),
            });
            var organisations = rows.Where(r => names.ContainsKey(r.TenantId)).GroupBy(r => r.TenantId).Select(x =>
            {
                var ordered = x.OrderBy(r => r.Day).ToList();
                var last = ordered[^1];
                return new
                {
                    tenantId = x.Key, names[x.Key].Name, names[x.Key].Slug, last.Employees, employeesChange = last.Employees - ordered[0].Employees,
                    last.StaffUsers, last.SelfServiceUsers, last.ActiveUsers30d, last.StorageBytes,
                    apiCalls = x.Sum(r => r.ApiCalls), emails = x.Sum(r => r.EmailsSent), sms = x.Sum(r => r.SmsSent), whatsApp = x.Sum(r => r.WhatsAppSent),
                    payrollRuns = x.Sum(r => r.PayrollRunsFinalised), webhooks = x.Sum(r => r.WebhooksDelivered),
                };
            }).OrderByDescending(o => o.Employees).ToList();
            return Results.Ok(new { days = window, from, series, organisations });
        }).Need(PlatformPermissions.TenantsRead);

        g.MapGet("/tenants/{id:guid}/usage", async (Guid id, int? days, PayrollDbContext db, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            var from = BusinessClock.Today().AddDays(-Math.Clamp(days ?? 90, 7, 730) + 1);
            return Results.Ok(await db.TenantUsageSnapshots.Where(s => s.TenantId == id && s.Day >= from).OrderBy(s => s.Day).AsNoTracking().ToListAsync(ct));
        }).Need(PlatformPermissions.TenantsRead);

        // Subscription analytics: churn, cohorts, trial conversion and revenue per customer. Counts for anyone who reads
        // organisations; revenue only with platform.billing.read.
        g.MapGet("/analytics", async (int? months, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var window = Math.Clamp(months ?? 12, 3, 36);
            var today = BusinessClock.Today();
            var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);
            var headcounts = await Headcounts(db, ct);
            var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug).ToDictionaryAsync(t => t.Id, ct);
            var subs = await db.Subscriptions.AsNoTracking().ToListAsync(ct);
            var customers = subs.Where(s => tenants.ContainsKey(s.TenantId)).Select(s =>
            {
                var paying = !s.InTrialStage && s.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue;
                var tenant = tenants[s.TenantId];
                return new AnalyticsCustomer(s.TenantId, tenant.Name, plans[s.PlanId].Name, DateOnly.FromDateTime(BusinessClock.ToLocal(tenant.CreatedAt).DateTime), s.TrialEndsOn,
                    s.InTrialStage && s.Status == SubscriptionStatus.Trialing, paying,
                    paying ? InvoiceCalculator.MonthlyRecurring(plans[s.PlanId], headcounts.GetValueOrDefault(s.TenantId), s.Interval) : 0m,
                    tenant.IsArchived ? "Archived" : s.Status.ToString(),
                    s.Status == SubscriptionStatus.Cancelled && s.CancelledAt is { } c ? DateOnly.FromDateTime(BusinessClock.ToLocal(c).DateTime) : null, s.CancellationReason);
            }).ToList();
            var invoices = await db.SubscriptionInvoices.Where(i => i.Status != InvoiceStatus.Void)
                .Select(i => new AnalyticsInvoice(i.TenantId, i.Kind, i.PeriodStart, i.PeriodEnd, i.Subtotal)).ToListAsync(ct);
            var a = SaasAnalytics.Build(invoices, customers, today, window);
            decimal? M(decimal v) => money ? v : null;
            return Results.Ok(new
            {
                months = window, money, currency = plans.Values.FirstOrDefault()?.Currency ?? "KES",
                series = a.Months.Select(m => new
                {
                    month = m.Month, m.Provisional, m.Paying, m.New, m.Reactivated, m.Churned, m.SignUps, m.TrialConversions, m.LogoChurnPercent,
                    mrr = M(m.Mrr), newMrr = M(m.NewMrr), expansionMrr = M(m.ExpansionMrr), contractionMrr = M(m.ContractionMrr),
                    churnedMrr = M(m.ChurnedMrr), reactivatedMrr = M(m.ReactivatedMrr), revenueChurnPercent = money ? m.RevenueChurnPercent : null,
                }),
                trials = a.Trials, a.TrialConversionPercent,
                cohorts = a.Cohorts.Select(c => new { cohort = c.Cohort, c.Size, c.Retained, startingMrr = M(c.StartingMrr), revenueRetained = money ? c.RevenueRetained : null }),
                // Revenue per customer is money from end to end: without billing.read there is nothing left to show.
                customers = money ? a.Customers.Take(50) : null,
                arpa = M(a.Arpa), a.CancellationReasons,
            });
        }).Need(PlatformPermissions.TenantsRead);

        // The job does this every hour; this is for when you want today's figures now.
        g.MapPost("/usage/refresh", async (PayrollDbContext db, ApiCallMeter meter, UsageService usage, CancellationToken ct) =>
        {
            await meter.FlushAsync(db, ct);
            return Results.Ok(new { organisations = await usage.SnapshotAsync(BusinessClock.Today(), ct) });
        }).Need(PlatformPermissions.MonitorRead);
    }
}
