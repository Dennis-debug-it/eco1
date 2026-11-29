using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Employees;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Engine.Rules;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>What the caller's tenant may do under its plan. <see cref="Managed"/> tenants (no subscription, or SaaS off) are unrestricted.</summary>
/// <remarks><see cref="Features"/> and the limits are effective values: the plan's, adjusted by the operator's overrides.</remarks>
public sealed record Entitlements(bool Managed, SubscriptionStatus? Status, string? PlanCode, string? PlanName, IReadOnlyList<string> Features,
    int? MaxEmployees, int? MaxLegalEntities, DateOnly? TrialEndsOn, bool Activated, bool CancelAtPeriodEnd, string? SuspensionReason, int? MaxUsers = null)
{
    public static readonly Entitlements Unrestricted = new(true, null, null, null, PlanFeatures.All, null, null, null, true, false, null);
    public bool ReadOnly => Status is SubscriptionStatus.Suspended or SubscriptionStatus.Cancelled;
    public bool Has(string feature) => Managed || Features.Contains(feature);
}

/// <summary>Pure invoice arithmetic, so prices can be checked by hand: base fee covers the included employees, each one above is charged, then VAT.</summary>
public static class InvoiceCalculator
{
    /// <summary>
    /// One month in arrears. <paramref name="includeBaseFee"/> is false for a month inside a prepaid quarterly or annual
    /// term, whose base fee was invoiced up front: only employees above the included number are charged.
    /// </summary>
    public static (List<InvoiceLine> Lines, decimal Subtotal, decimal Vat, decimal Total) Calculate(Plan plan, int headcount, decimal vatRate, DateOnly periodStart, DateOnly periodEnd, bool includeBaseFee = true,
        IReadOnlyDictionary<string, decimal>? usage = null)
    {
        var r = RoundingRule.Default;
        var lines = new List<InvoiceLine>();
        if (includeBaseFee)
            lines.Add(new() { Description = $"{plan.Name} plan, {periodStart:d MMM yyyy} – {periodEnd:d MMM yyyy} (includes {plan.IncludedEmployees} employees)", Quantity = 1, UnitPrice = plan.MonthlyBaseFee, Amount = r.Apply(plan.MonthlyBaseFee) });
        var extra = Math.Max(0, headcount - plan.IncludedEmployees);
        if (extra > 0)
            lines.Add(new InvoiceLine { Description = $"Additional employees ({headcount} on the books)", Quantity = extra, UnitPrice = plan.PricePerAdditionalEmployee, Amount = r.Apply(extra * plan.PricePerAdditionalEmployee) });
        if (usage is not null) lines.AddRange(UsageLines(plan, usage));
        var subtotal = lines.Sum(l => l.Amount);
        var vat = r.Apply(subtotal * vatRate);
        return (lines, subtotal, vat, subtotal + vat);
    }

    /// <summary>Usage above each allowance, in whole units (a part unit counts as one). Nothing for usage within the allowance.</summary>
    public static IEnumerable<InvoiceLine> UsageLines(Plan plan, IReadOnlyDictionary<string, decimal> usage)
    {
        var r = RoundingRule.Default;
        foreach (var price in plan.UsagePrices.Where(p => p.PricePerUnit > 0 && p.UnitSize > 0))
        {
            var used = usage.GetValueOrDefault(price.Meter);
            var units = Math.Ceiling(Math.Max(0, used - price.Included) / price.UnitSize);
            if (units <= 0) continue;
            var label = UsageMeters.Labels.GetValueOrDefault(price.Meter, price.Meter);
            var per = price.UnitSize == 1 ? "each" : $"per {price.UnitSize:#,0.##}";
            yield return new InvoiceLine
            {
                Description = $"{label}: {used:#,0.##} used, {price.Included:#,0.##} included; charged {per} above that",
                Quantity = units, UnitPrice = price.PricePerUnit, Amount = r.Apply(units * price.PricePerUnit),
            };
        }
    }

    /// <summary>
    /// A quarter's or year's base fee, invoiced at the start of the term: the monthly base fee for each month, less the
    /// plan's up-front discount, shown as its own line so the customer sees what they saved.
    /// </summary>
    public static (List<InvoiceLine> Lines, decimal Subtotal, decimal Vat, decimal Total) Term(Plan plan, BillingInterval interval, decimal vatRate, DateOnly termStart, DateOnly termEnd)
    {
        var r = RoundingRule.Default;
        var months = interval.Months();
        var pct = plan.DiscountPercent(interval) ?? 0m;
        var gross = r.Apply(plan.MonthlyBaseFee * months);
        var lines = new List<InvoiceLine>
        {
            new() { Description = $"{plan.Name} plan, {interval.ToString().ToLowerInvariant()} {termStart:d MMM yyyy} – {termEnd:d MMM yyyy}: base fee for {months} months, paid in advance (includes {plan.IncludedEmployees} employees)", Quantity = months, UnitPrice = plan.MonthlyBaseFee, Amount = gross },
        };
        if (pct > 0 && gross > 0)
        {
            var discount = r.Apply(gross * pct / 100m);
            lines.Add(new InvoiceLine { Description = $"{interval} payment discount ({pct:0.##}%)", Quantity = 1, UnitPrice = -discount, Amount = -discount });
        }
        var subtotal = lines.Sum(l => l.Amount);
        var vat = r.Apply(subtotal * vatRate);
        return (lines, subtotal, vat, subtotal + vat);
    }

    /// <summary>Monthly recurring revenue before VAT: the base fee spread over the term, after any discount, plus extra employees.</summary>
    public static decimal MonthlyRecurring(Plan plan, int headcount, BillingInterval interval)
    {
        var r = RoundingRule.Default;
        var pct = interval == BillingInterval.Monthly ? 0m : plan.DiscountPercent(interval) ?? 0m;
        return r.Apply(plan.MonthlyBaseFee * (1 - pct / 100m)) + r.Apply(Math.Max(0, headcount - plan.IncludedEmployees) * plan.PricePerAdditionalEmployee);
    }
}

/// <summary>
/// The caller's own subscription: entitlement checks used by the API, and the customer's billing actions
/// (activate, change plan, cancel). Cross-tenant work (billing runs, payments, operator actions) is in <see cref="BillingService"/>.
/// </summary>
public sealed class SubscriptionService(PayrollDbContext db, ITenantContext tenant, AuditService audit, SaasOptions options, PlatformSettingsService settings)
{
    private readonly SaasOptions _options = options;

    /// <summary>Employees that count towards plan limits and per-employee pricing: everyone on the books who has not left.</summary>
    public static readonly EmploymentStatus[] CountedStatuses = [EmploymentStatus.Active, EmploymentStatus.OnLeave, EmploymentStatus.Suspended];

    public async Task<Entitlements> GetEntitlementsAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (!_options.Enabled) return Entitlements.Unrestricted;
        var was = db.IgnoreTenantFilter;
        db.IgnoreTenantFilter = true;
        try
        {
            var row = await db.Subscriptions.Where(s => s.TenantId == tenantId)
                .Join(db.Plans.IgnoreQueryFilters(), s => s.PlanId, p => p.Id, (s, p) => new { s, p }).AsNoTracking().FirstOrDefaultAsync(ct);
            if (row is null) return Entitlements.Unrestricted;
            var today = BusinessClock.Today();
            var overrides = (await db.TenantFeatureOverrides.Where(o => o.TenantId == tenantId).AsNoTracking().ToListAsync(ct)).Where(o => o.AppliesOn(today)).ToList();
            var features = row.p.Features.Except(overrides.Where(o => !o.Enabled).Select(o => o.Feature))
                .Union(overrides.Where(o => o.Enabled).Select(o => o.Feature)).Where(PlanFeatures.All.Contains).ToList();
            return new Entitlements(false, row.s.Status, row.p.Code, row.p.Name, features, row.s.MaxEmployeesOverride ?? row.p.MaxEmployees,
                row.s.MaxLegalEntitiesOverride ?? row.p.MaxLegalEntities, row.s.TrialEndsOn, row.s.ActivatedAt is not null, row.s.CancelAtPeriodEnd,
                row.s.SuspensionReason, row.s.MaxUsersOverride ?? row.p.MaxUsers);
        }
        finally { db.IgnoreTenantFilter = was; }
    }

    public Task<int> HeadcountAsync(CancellationToken ct = default) => db.Employees.CountAsync(e => CountedStatuses.Contains(e.Status), ct);

    /// <summary>Staff accounts: active users with any role besides Employee. Self-service-only accounts are free.</summary>
    public static bool IsCountedUser(User u) => u.IsActive && u.Roles.Any(r => r != Roles.Employee);

    public async Task<int> StaffUsersAsync(CancellationToken ct = default) =>
        (await db.Users.Where(u => u.IsActive).Select(u => u.Roles).ToListAsync(ct)).Count(r => r.Any(x => x != Roles.Employee));

    /// <summary>Call before an account starts counting as staff: created with a staff role, given one, or reactivated with one.</summary>
    public async Task EnsureCanAddUsersAsync(int adding = 1, CancellationToken ct = default)
    {
        var ent = await GetEntitlementsAsync(tenant.RequireTenant(), ct);
        if (ent.Managed || ent.MaxUsers is not { } max) return;
        var now = await StaffUsersAsync(ct);
        if (now + adding > max)
            throw new PlanLimitException($"Your {ent.PlanName} plan covers {max} staff accounts and you have {now}. Employees' self-service accounts don't count. Upgrade your plan under Billing, or deactivate an account you no longer need.");
    }

    /// <summary>Call before adding employees (or returning a leaver to the books).</summary>
    public async Task EnsureCanAddEmployeesAsync(int adding = 1, CancellationToken ct = default)
    {
        var ent = await GetEntitlementsAsync(tenant.RequireTenant(), ct);
        if (ent.Managed || ent.MaxEmployees is not { } max) return;
        var now = await HeadcountAsync(ct);
        if (now + adding > max)
            throw new PlanLimitException($"Your {ent.PlanName} plan covers up to {max} employees and you have {now}. Upgrade your plan under Billing to add more.");
    }

    public async Task EnsureCanAddLegalEntityAsync(CancellationToken ct = default)
    {
        var ent = await GetEntitlementsAsync(tenant.RequireTenant(), ct);
        if (ent.Managed || ent.MaxLegalEntities is not { } max) return;
        var now = await db.LegalEntities.CountAsync(ct);
        if (now + 1 > max)
            throw new PlanLimitException($"Your {ent.PlanName} plan covers {max} {(max == 1 ? "company" : "companies")}. Upgrade your plan under Billing to add another.");
    }

    // ------------------------------------------------------------------ Customer actions

    public async Task<Subscription> RequireOwnAsync(CancellationToken ct)
    {
        if (!_options.Enabled) throw new DomainException("Billing is not enabled on this server.", "NOT_FOUND");
        return await db.Subscriptions.FirstOrDefaultAsync(ct)
            ?? throw new DomainException("Your organisation is on a managed contract. Contact your account manager about billing.", "NOT_FOUND");
    }

    /// <summary>
    /// Confirms billing details. During a trial, billing starts when the trial ends. A suspended (trial ended, or
    /// manually suspended with nothing overdue) or cancelled account is reactivated at once and a new period starts today.
    /// </summary>
    public async Task<Subscription> ActivateAsync(string billingName, string billingEmail, string? taxPin, string? address, string? planCode, DateOnly today, CancellationToken ct, BillingInterval? interval = null)
    {
        tenant.Require(Permissions.BillingManage);
        var sub = await RequireOwnAsync(ct);
        if (string.IsNullOrWhiteSpace(billingName)) throw new DomainException("Enter the name to put on invoices.", "VALIDATION");
        if (string.IsNullOrWhiteSpace(billingEmail) || !billingEmail.Contains('@')) throw new DomainException("Enter an email address for invoices.", "VALIDATION");
        var pin = string.IsNullOrWhiteSpace(taxPin) ? null : KenyaIdentifiers.NormalisePin(taxPin);
        if (pin is not null && !KenyaIdentifiers.IsValidPin(pin, individual: false) && !KenyaIdentifiers.IsValidPin(pin, individual: true))
            throw new DomainException("The KRA PIN should look like P051234567A.", "VALIDATION");
        if (!string.IsNullOrWhiteSpace(planCode)) await ApplyPlanAsync(sub, planCode, operatorAssigned: false, ct);
        if (interval is { } chosen) await ScheduleIntervalAsync(sub, chosen, ct);

        if (sub.Status == SubscriptionStatus.Suspended && await db.SubscriptionInvoices.Where(i => i.SubscriptionId == sub.Id && i.Status == InvoiceStatus.Open).OrderBy(i => i.DueOn).FirstOrDefaultAsync(ct) is { } unpaid)
            throw new InvalidStateException($"Pay invoice {unpaid.Number} first. The account reopens as soon as the payment is recorded.");
        if (sub.Status == SubscriptionStatus.Suspended && sub.SuspensionReason != Subscription.TrialEndedReason)
            throw new InvalidStateException($"The account was suspended by Ecosys ({sub.SuspensionReason}). Contact {_options.SupportEmail ?? "support"} to reopen it.");

        sub.BillingName = billingName.Trim(); sub.BillingEmail = billingEmail.Trim().ToLowerInvariant(); sub.BillingTaxPin = pin; sub.BillingAddress = address?.Trim();
        var before = sub.Status;
        sub.ActivatedAt ??= DateTimeOffset.UtcNow;
        if (sub.Status is SubscriptionStatus.Suspended or SubscriptionStatus.Cancelled)
        {
            sub.ActivatedAt = DateTimeOffset.UtcNow;
            sub.Status = SubscriptionStatus.Active;
            sub.SuspendedAt = null; sub.SuspensionReason = null; sub.CancelledAt = null; sub.CancellationReason = null; sub.CancelAtPeriodEnd = false;
            sub.CurrentPeriodStart = today; sub.CurrentPeriodEnd = today.AddMonths(1).AddDays(-1);
        }
        audit.Record("billing.activated", nameof(Subscription), sub.Id, new { before = before.ToString(), after = sub.Status.ToString(), sub.BillingEmail });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<Subscription> ChangePlanAsync(string planCode, CancellationToken ct)
    {
        tenant.Require(Permissions.BillingManage);
        var sub = await RequireOwnAsync(ct);
        if (sub.IsReadOnly) throw new InvalidStateException("Reactivate the account before changing plan.");
        if (sub.Interval != BillingInterval.Monthly && sub.TermEnd is { } termEnd && termEnd >= BusinessClock.Today())
            throw new InvalidStateException($"Your {sub.Interval.ToString().ToLowerInvariant()} term is paid up to {termEnd:d MMM yyyy}. You can change plan for the next term, or contact {_options.SupportEmail ?? "support"} to change sooner.");
        var from = await db.Plans.IgnoreQueryFilters().Where(p => p.Id == sub.PlanId).Select(p => p.Code).FirstAsync(ct);
        await ApplyPlanAsync(sub, planCode, operatorAssigned: false, ct);
        audit.Record("billing.plan.changed", nameof(Subscription), sub.Id, new { from, to = planCode });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    /// <summary>Validates the plan and that the tenant fits inside its limits, then switches. The next invoice uses the new prices.</summary>
    internal async Task ApplyPlanAsync(Subscription sub, string planCode, bool operatorAssigned, CancellationToken ct)
    {
        var code = planCode.Trim().ToLowerInvariant();
        var plan = await db.Plans.FirstOrDefaultAsync(p => p.Code == code && p.IsActive, ct) ?? throw new DomainException($"There is no plan '{planCode}'.", "VALIDATION");
        if (!plan.IsPublic && !operatorAssigned) throw new DomainException($"The {plan.Name} plan is arranged with our sales team.", "VALIDATION");
        foreach (var i in new[] { sub.Interval, sub.NextInterval ?? BillingInterval.Monthly }.Where(i => i != BillingInterval.Monthly && !plan.Offers(i)))
            throw new DomainException($"The {plan.Name} plan isn't offered {i.ToString().ToLowerInvariant()}. Switch to monthly billing first.", "VALIDATION");
        var was = db.IgnoreTenantFilter;
        db.IgnoreTenantFilter = true;
        try
        {
            // Limits agreed for this customer stay with them when the plan changes.
            var headcount = await db.Employees.CountAsync(e => e.TenantId == sub.TenantId && CountedStatuses.Contains(e.Status), ct);
            var entities = await db.LegalEntities.CountAsync(e => e.TenantId == sub.TenantId, ct);
            var staff = (await db.Users.Where(u => u.TenantId == sub.TenantId && u.IsActive).Select(u => u.Roles).ToListAsync(ct)).Count(r => r.Any(x => x != Roles.Employee));
            if ((sub.MaxEmployeesOverride ?? plan.MaxEmployees) is { } maxE && headcount > maxE)
                throw new PlanLimitException($"The {plan.Name} plan covers up to {maxE} employees and you have {headcount}.");
            if ((sub.MaxLegalEntitiesOverride ?? plan.MaxLegalEntities) is { } maxL && entities > maxL)
                throw new PlanLimitException($"The {plan.Name} plan covers {maxL} {(maxL == 1 ? "company" : "companies")} and you have {entities}.");
            if ((sub.MaxUsersOverride ?? plan.MaxUsers) is { } maxU && staff > maxU)
                throw new PlanLimitException($"The {plan.Name} plan covers {maxU} staff accounts and you have {staff}.");
        }
        finally { db.IgnoreTenantFilter = was; }
        sub.PlanId = plan.Id;
    }

    /// <summary>The customer choosing how the base fee is billed. See <see cref="ScheduleIntervalAsync"/> for when it applies.</summary>
    public async Task<(Subscription Sub, DateOnly? EffectiveFrom)> ChangeIntervalAsync(BillingInterval interval, CancellationToken ct)
    {
        tenant.Require(Permissions.BillingManage);
        var sub = await RequireOwnAsync(ct);
        if (sub.IsReadOnly) throw new InvalidStateException("Reactivate the account before changing how it is billed.");
        var from = await ScheduleIntervalAsync(sub, interval, ct);
        audit.Record("billing.interval.scheduled", nameof(Subscription), sub.Id, new { interval = interval.ToString(), from });
        await db.SaveChangesAsync(ct);
        return (sub, from);
    }

    /// <summary>
    /// Sets the billing interval: at once during the trial (it applies when billing starts), otherwise at the next renewal:
    /// the end of a prepaid term, or the next month for monthly billing. Choosing the current interval drops a pending change.
    /// Returns the date it takes effect. The caller audits and saves.
    /// </summary>
    internal async Task<DateOnly?> ScheduleIntervalAsync(Subscription sub, BillingInterval interval, CancellationToken ct)
    {
        var plan = await db.Plans.IgnoreQueryFilters().FirstAsync(p => p.Id == sub.PlanId, ct);
        if (!plan.Offers(interval)) throw new DomainException($"The {plan.Name} plan isn't offered {interval.ToString().ToLowerInvariant()}.", "VALIDATION");
        if (sub.InTrialStage || sub.CurrentPeriodStart is null)
        {
            sub.Interval = interval; sub.NextInterval = null;
            return sub.TrialEndsOn?.AddDays(1);
        }
        if (interval == sub.Interval) { sub.NextInterval = null; return null; }
        sub.NextInterval = interval;
        return (sub.Interval != BillingInterval.Monthly && sub.TermEnd is { } t ? t : sub.CurrentPeriodEnd)?.AddDays(1);
    }

    public async Task<Subscription> CancelAsync(string? reason, CancellationToken ct)
    {
        tenant.Require(Permissions.BillingManage);
        var sub = await RequireOwnAsync(ct);
        if (sub.IsReadOnly) throw new InvalidStateException("The account is already closed for changes.");
        if (sub.Status == SubscriptionStatus.Trialing)
        {
            // Nothing to bill: close now.
            sub.Status = SubscriptionStatus.Cancelled; sub.CancelledAt = DateTimeOffset.UtcNow;
        }
        else sub.CancelAtPeriodEnd = true;
        sub.CancellationReason = reason?.Trim();
        audit.Record("billing.cancelled", nameof(Subscription), sub.Id, new { reason, atPeriodEnd = sub.CancelAtPeriodEnd, sub.CurrentPeriodEnd });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<Subscription> ResumeAsync(CancellationToken ct)
    {
        tenant.Require(Permissions.BillingManage);
        var sub = await RequireOwnAsync(ct);
        if (!sub.CancelAtPeriodEnd) throw new InvalidStateException("The subscription is not set to cancel.");
        sub.CancelAtPeriodEnd = false; sub.CancellationReason = null;
        audit.Record("billing.resumed", nameof(Subscription), sub.Id);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    /// <summary>What the next invoice would be if it were issued now.</summary>
    public async Task<object?> EstimateAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.IsReadOnly) return null;
        var plan = await db.Plans.IgnoreQueryFilters().FirstAsync(p => p.Id == sub.PlanId, ct);
        var start = sub.CurrentPeriodStart ?? sub.TrialEndsOn?.AddDays(1) ?? BusinessClock.Today();
        var end = sub.CurrentPeriodEnd ?? start.AddMonths(1).AddDays(-1);
        var headcount = await HeadcountAsync(ct);
        var vatRate = settings.VatRateOn(end.AddDays(1));
        var prepaid = sub.Interval != BillingInterval.Monthly && sub.TermStart <= start && end <= sub.TermEnd;
        // Usage so far this period, against each allowance: the invoice counts the whole period when it ends.
        var usage = plan.UsagePrices.Count > 0 ? await UsageMeasure.ForPeriodAsync(db, sub.TenantId, start, end, ct) : null;
        var (lines, subtotal, vat, total) = InvoiceCalculator.Calculate(plan, headcount, vatRate, start, end, includeBaseFee: !prepaid, usage);
        var usageSoFar = usage is null ? null : plan.UsagePrices.Select(p => new
        {
            p.Meter, label = UsageMeters.Labels.GetValueOrDefault(p.Meter, p.Meter), used = usage.GetValueOrDefault(p.Meter), p.Included, p.UnitSize, p.PricePerUnit,
        }).ToList();
        // The next up-front invoice for quarterly and annual billing: at the end of the current term, or when the trial ends.
        object? nextTerm = null;
        var interval = sub.NextInterval ?? sub.Interval;
        if (interval != BillingInterval.Monthly && plan.Offers(interval))
        {
            var termStart = sub.TermEnd?.AddDays(1) ?? sub.CurrentPeriodStart ?? sub.TrialEndsOn?.AddDays(1) ?? BusinessClock.Today();
            var termEnd = termStart.AddMonths(interval.Months()).AddDays(-1);
            var t = InvoiceCalculator.Term(plan, interval, settings.VatRateOn(termStart), termStart, termEnd);
            nextTerm = new { interval = interval.ToString(), termStart, termEnd, t.Lines, t.Subtotal, t.Vat, t.Total };
        }
        return new { periodStart = start, periodEnd = end, invoiceOn = end.AddDays(1), headcount, lines, subtotal, vatRate, vat, total, currency = plan.Currency, prepaid, nextTerm, usage = usageSoFar };
    }

}
