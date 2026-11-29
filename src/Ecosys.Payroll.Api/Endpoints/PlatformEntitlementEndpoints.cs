using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record FeatureOverrideBody(bool? Enabled, string? Reason, DateOnly? ExpiresOn);
public sealed record LimitsOverrideBody(int? MaxEmployees, int? MaxLegalEntities, int? MaxUsers, string? Reason);

/// <summary>
/// One organisation's entitlements: what its plan gives, what the operator has switched on or off for it, and the
/// limits agreed with it. Changing them is a commercial decision, so it needs billing rights.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapEntitlements(this RouteGroupBuilder g)
    {
        g.MapGet("/tenants/{id:guid}/entitlements", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == id, ct);
            if (sub is null) return Results.Ok(new { managed = true, features = Array.Empty<object>(), limits = Array.Empty<object>() });
            var plan = await db.Plans.IgnoreQueryFilters().FirstAsync(p => p.Id == sub.PlanId, ct);
            var today = BusinessClock.Today();
            var overrides = await db.TenantFeatureOverrides.Where(o => o.TenantId == id).ToListAsync(ct);
            var staff = (await db.Users.Where(u => u.TenantId == id && u.IsActive).Select(u => u.Roles).ToListAsync(ct)).Count(r => r.Any(x => x != Roles.Employee));
            return Results.Ok(new
            {
                managed = false, plan = new { plan.Code, plan.Name },
                features = PlanFeatures.All.Select(f =>
                {
                    var o = overrides.FirstOrDefault(x => x.Feature == f);
                    var live = o is not null && o.AppliesOn(today);
                    return new
                    {
                        feature = f, label = PlanFeatures.Labels[f], inPlan = plan.Has(f), effective = live ? o!.Enabled : plan.Has(f),
                        @override = o is null ? null : new { o.Enabled, o.Reason, o.ExpiresOn, o.SetByName, expired = !live },
                    };
                }),
                limitsReason = sub.LimitsOverrideReason,
                limits = new[]
                {
                    Limit("employees", "Employees", plan.MaxEmployees, sub.MaxEmployeesOverride, await db.Employees.CountAsync(e => e.TenantId == id && SubscriptionService.CountedStatuses.Contains(e.Status), ct)),
                    Limit("legalEntities", "Companies", plan.MaxLegalEntities, sub.MaxLegalEntitiesOverride, await db.LegalEntities.CountAsync(l => l.TenantId == id, ct)),
                    Limit("users", "Staff accounts", plan.MaxUsers, sub.MaxUsersOverride, staff),
                },
            });
        }).Need(PlatformPermissions.TenantsRead);

        g.MapPut("/tenants/{id:guid}/features/{feature}", async (Guid id, string feature, FeatureOverrideBody b, ITenantContext ctx, PayrollDbContext db, EntitlementCache cache, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            if (!PlanFeatures.All.Contains(feature)) throw new DomainException($"There is no feature '{feature}'.", "VALIDATION");
            if (!await db.Subscriptions.AnyAsync(s => s.TenantId == id, ct)) throw new InvalidStateException("The organisation is operator-managed and already has every feature.");
            var o = await db.TenantFeatureOverrides.FirstOrDefaultAsync(x => x.TenantId == id && x.Feature == feature, ct);
            if (b.Enabled is null)
            {
                // Back to whatever the plan says.
                if (o is null) return Results.NoContent();
                db.TenantFeatureOverrides.Remove(o);
                TenantAudit(db, ctx, id, "billing.feature.override_removed", new { feature, was = o.Enabled });
            }
            else
            {
                if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give a reason, e.g. the agreement or pilot this is for.", "VALIDATION");
                if (b.ExpiresOn is { } end && end < BusinessClock.Today()) throw new DomainException("Choose an end date from today on, or none.", "VALIDATION");
                if (o is null) { o = new TenantFeatureOverride { TenantId = id, Feature = feature, Reason = "" }; db.TenantFeatureOverrides.Add(o); }
                o.Enabled = b.Enabled.Value; o.Reason = b.Reason.Trim(); o.ExpiresOn = b.ExpiresOn; o.SetByName = ctx.UserName;
                TenantAudit(db, ctx, id, "billing.feature.override_set", new { feature, enabled = o.Enabled, reason = o.Reason, o.ExpiresOn });
            }
            await db.SaveChangesAsync(ct);
            cache.Invalidate(id);
            return Results.NoContent();
        }).Need(PlatformPermissions.BillingManage);

        // Nulls keep the plan's limits. A lower limit than current usage is allowed: it stops further additions, never removes anything.
        g.MapPut("/tenants/{id:guid}/limits", async (Guid id, LimitsOverrideBody b, ITenantContext ctx, PayrollDbContext db, EntitlementCache cache, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == id, ct)
                ?? throw new InvalidStateException("The organisation is operator-managed and has no limits.");
            if (b.MaxEmployees is < 1 || b.MaxLegalEntities is < 1 || b.MaxUsers is < 1) throw new DomainException("Limits must be at least 1, or empty to use the plan's.", "VALIDATION");
            var any = b.MaxEmployees is not null || b.MaxLegalEntities is not null || b.MaxUsers is not null;
            if (any && string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give a reason, e.g. the agreement these limits come from.", "VALIDATION");
            var before = new { sub.MaxEmployeesOverride, sub.MaxLegalEntitiesOverride, sub.MaxUsersOverride };
            sub.MaxEmployeesOverride = b.MaxEmployees; sub.MaxLegalEntitiesOverride = b.MaxLegalEntities; sub.MaxUsersOverride = b.MaxUsers;
            sub.LimitsOverrideReason = any ? b.Reason!.Trim() : null;
            TenantAudit(db, ctx, id, "billing.limits.override_set", new { before, after = new { b.MaxEmployees, b.MaxLegalEntities, b.MaxUsers }, reason = sub.LimitsOverrideReason });
            await db.SaveChangesAsync(ct);
            cache.Invalidate(id);
            return Results.NoContent();
        }).Need(PlatformPermissions.BillingManage);
    }

    private static object Limit(string key, string label, int? plan, int? @override, int used) =>
        new { key, label, plan, @override, effective = @override ?? plan, used };
}
