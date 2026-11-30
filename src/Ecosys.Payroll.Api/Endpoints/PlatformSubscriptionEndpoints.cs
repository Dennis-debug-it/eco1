using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record CancelSubscriptionBody(string Reason, bool Immediately);
public sealed record GraceBody(int? Days, string? Reason);

/// <summary>The commercial side of each customer: every subscription in one list, cancellation, payment terms and receipts.</summary>
public static partial class PlatformEndpoints
{
    private static void MapSubscriptions(this RouteGroupBuilder g)
    {
        g.MapGet("/subscriptions", async (string? status, SaasOptions options, PayrollDbContext db, CancellationToken ct) =>
        {
            var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);
            var q = db.Subscriptions.AsQueryable();
            if (Enum.TryParse<SubscriptionStatus>(status, true, out var s)) q = q.Where(x => x.Status == s);
            var rows = await q.Join(db.Tenants.Where(t => t.ArchivedAt == null), x => x.TenantId, t => t.Id, (x, t) => new { x, t.Name, t.Slug }).ToListAsync(ct);
            var today = BusinessClock.Today();
            return Results.Ok(rows.Select(r => new
            {
                tenantId = r.x.TenantId, r.Name, r.Slug, plan = plans[r.x.PlanId].Name, status = r.x.Status.ToString(), r.x.TrialEndsOn, r.x.CurrentPeriodStart, r.x.CurrentPeriodEnd,
                r.x.CancelAtPeriodEnd, r.x.SuspensionReason, r.x.CreatedAt, interval = r.x.Interval.ToString(), nextInterval = r.x.NextInterval?.ToString(), r.x.TermEnd, graceDays = r.x.GraceDaysOverride ?? options.GraceDays, customGrace = r.x.GraceDaysOverride is not null,
                // The next date that matters commercially: trial end, or the end of the billed period.
                nextDate = r.x.Status == SubscriptionStatus.Trialing ? r.x.TrialEndsOn : r.x.IsReadOnly ? null : r.x.PaidThrough,
            }).OrderBy(r => r.nextDate ?? DateOnly.MaxValue).ThenBy(r => r.Name));
        }).Need(PlatformPermissions.BillingRead);

        g.MapPost("/tenants/{id:guid}/cancel", async (Guid id, CancelSubscriptionBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.CancelAsync(id, b.Reason, b.Immediately, ct))).Need(PlatformPermissions.BillingManage);

        g.MapPut("/tenants/{id:guid}/grace", async (Guid id, GraceBody b, BillingService billing, EntitlementCache cache, CancellationToken ct) =>
            Done(cache, id, await billing.SetGraceDaysAsync(id, b.Days, b.Reason, ct))).Need(PlatformPermissions.BillingManage);

        g.MapGet("/payments/{id:guid}/receipt", async (Guid id, PayrollDbContext db, SaasOptions options, PlatformDocumentService docs, CancellationToken ct) =>
        {
            var p = await db.SubscriptionPayments.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SubscriptionPayment), id);
            var inv = await db.SubscriptionInvoices.FirstAsync(i => i.Id == p.InvoiceId, ct);
            var name = await db.Tenants.Where(t => t.Id == p.TenantId).Select(t => t.Name).FirstAsync(ct);
            return Results.File(ReceiptRenderer.Render(p, inv, name, options, await docs.LookAsync(DocumentTemplateDefaults.Receipt, ct)), "application/pdf", $"{ReceiptRenderer.Number(p)}.pdf");
        }).Need(PlatformPermissions.BillingRead);
    }

    /// <summary>The customer's own copy, from their Billing page. Tenant filters keep it to their own payments.</summary>
    public static void MapCustomerReceipts(this RouteGroupBuilder billing) =>
        billing.MapGet("/payments/{id:guid}/receipt", async (Guid id, ITenantContext ctx, PayrollDbContext db, SaasOptions options, PlatformDocumentService docs, CancellationToken ct) =>
        {
            ctx.Require(Permissions.BillingManage);
            var p = await db.SubscriptionPayments.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SubscriptionPayment), id);
            var inv = await db.SubscriptionInvoices.FirstAsync(i => i.Id == p.InvoiceId, ct);
            var name = await db.Tenants.Where(t => t.Id == p.TenantId).Select(t => t.Name).FirstAsync(ct);
            return Results.File(ReceiptRenderer.Render(p, inv, name, options, await docs.LookAsync(DocumentTemplateDefaults.Receipt, ct)), "application/pdf", $"{ReceiptRenderer.Number(p)}.pdf");
        });
}
