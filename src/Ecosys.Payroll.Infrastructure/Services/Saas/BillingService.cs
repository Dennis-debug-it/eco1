using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

public sealed record BillingCycleResult(int TrialsConverted, int TrialsExpired, int InvoicesIssued, int MarkedPastDue, int Suspended, int Cancelled, int RemindersQueued);

/// <summary>
/// Platform-side billing across all tenants: starting trials, the billing cycle (trial ends, monthly invoices in
/// arrears, dunning), payments and operator actions. Runs with the tenant filter off, so every method either
/// belongs to the platform operator (checked by the caller) or to a background job.
/// </summary>
public sealed class BillingService(PayrollDbContext db, ITenantContext tenant, SubscriptionService subscriptions, SaasOptions options, IConfiguration config, PlatformSettingsService settings, EmailTemplateService templates)
{
    private readonly SaasOptions _options = options;
    private string PortalUrl => config["Payroll:PortalUrl"] ?? "https://payroll.ecosys.example";

    /// <summary>Starts a trial for a newly created tenant. The caller saves.</summary>
    public async Task<Subscription> StartTrialAsync(Guid tenantId, string? planCode, string billingName, string billingEmail, DateOnly today, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var code = string.IsNullOrWhiteSpace(planCode) ? _options.DefaultPlan : planCode.Trim().ToLowerInvariant();
        var plan = await db.Plans.FirstOrDefaultAsync(p => p.Code == code && p.IsActive && p.IsPublic, ct) ?? throw new DomainException($"There is no plan '{planCode}'.", "VALIDATION");
        var sub = new Subscription
        {
            TenantId = tenantId, PlanId = plan.Id, Status = SubscriptionStatus.Trialing, TrialEndsOn = today.AddDays(_options.TrialDays),
            BillingName = billingName, BillingEmail = billingEmail,
        };
        db.Subscriptions.Add(sub);
        return sub;
    }

    // ------------------------------------------------------------------ Billing cycle

    /// <summary>Idempotent: safe to run many times a day and to catch up after downtime.</summary>
    public async Task<BillingCycleResult> RunCycleAsync(DateOnly today, CancellationToken ct = default)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        int converted = 0, expired = 0, issued = 0, pastDue = 0, suspended = 0, cancelled = 0, reminders = 0;
        var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);
        var subs = await db.Subscriptions.Where(s => s.Status != SubscriptionStatus.Cancelled).ToListAsync(ct);

        foreach (var sub in subs)
        {
            var plan = plans[sub.PlanId];
            if (sub.Status == SubscriptionStatus.Trialing && sub.TrialEndsOn is { } trialEnd)
            {
                if (trialEnd < today)
                {
                    if (sub.ActivatedAt is not null)
                    {
                        sub.Status = SubscriptionStatus.Active;
                        sub.CurrentPeriodStart = trialEnd.AddDays(1);
                        sub.CurrentPeriodEnd = trialEnd.AddDays(1).AddMonths(1).AddDays(-1);
                        Audit(sub.TenantId, "billing.trial.converted", sub.Id, new { plan = plan.Code, interval = sub.Interval.ToString() });
                        await NotifyAsync(sub, "billing.trial.converted", new Dictionary<string, string?>
                        {
                            ["plan"] = plan.Name, ["billing_terms"] = sub.Interval == BillingInterval.Monthly
                                ? $"Your first invoice will be issued on {sub.CurrentPeriodEnd.Value.AddDays(1):d MMM yyyy}."
                                : $"It is billed {sub.Interval.ToString().ToLowerInvariant()}: the invoice for the base fee is issued today; employees above the {plan.IncludedEmployees} included are invoiced monthly.",
                        }, ct);
                        converted++;
                        if (await StartTermAsync(sub, plan, sub.CurrentPeriodStart.Value, today, ct)) issued++;
                    }
                    else
                    {
                        Suspend(sub, Subscription.TrialEndedReason);
                        await NotifyAsync(sub, "billing.trial.ended", new Dictionary<string, string?> { ["link"] = $"{PortalUrl}/billing" }, ct);
                        expired++;
                    }
                }
                else if (sub.ActivatedAt is null && trialEnd <= today.AddDays(3) && !await AlreadyNotifiedAsync(sub, "billing.trial.ending", $"trial:{trialEnd:yyyy-MM-dd}", ct))
                {
                    // Once per trial end date, so an extended trial gets a fresh reminder.
                    await NotifyAsync(sub, "billing.trial.ending", new Dictionary<string, string?> { ["trial_end"] = trialEnd.ToString("d MMMM yyyy"), ["link"] = $"{PortalUrl}/billing" }, ct, $"trial:{trialEnd:yyyy-MM-dd}");
                    reminders++;
                }
            }

            // Monthly billing in arrears: invoice each period that has ended, then move to the next one. A month inside a
            // prepaid quarterly or annual term owes only for employees above the included number.
            while (sub.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue && sub.CurrentPeriodEnd is { } end && end < today)
            {
                var start = sub.CurrentPeriodStart ?? end.AddMonths(-1).AddDays(1);
                var prepaid = sub.Interval != BillingInterval.Monthly && sub.TermStart <= start && end <= sub.TermEnd;
                if (!await db.SubscriptionInvoices.AnyAsync(i => i.SubscriptionId == sub.Id && i.PeriodStart == start && i.Kind == InvoiceKind.Period, ct)
                    && await IssueInvoiceAsync(sub, plan, start, end, issuedOn: today, includeBaseFee: !prepaid, ct))
                    issued++;
                // A cancellation takes effect when what was paid for runs out: the month, or the prepaid term.
                if (sub.CancelAtPeriodEnd && (sub.Interval == BillingInterval.Monthly || sub.TermEnd is null || end >= sub.TermEnd))
                {
                    sub.Status = SubscriptionStatus.Cancelled; sub.CancelledAt = DateTimeOffset.UtcNow; sub.CancelAtPeriodEnd = false;
                    Audit(sub.TenantId, "billing.cancellation.effective", sub.Id, new { periodEnd = end });
                    await NotifyAsync(sub, "billing.cancelled", new Dictionary<string, string?>
                    {
                        ["details"] = $"Your subscription ended on {end:d MMM yyyy} as requested.", ["reopen_sentence"] = $", and reactivate at any time from {PortalUrl}/billing.",
                    }, ct);
                    cancelled++;
                    break;
                }
                sub.CurrentPeriodStart = end.AddDays(1);
                sub.CurrentPeriodEnd = end.AddDays(1).AddMonths(1).AddDays(-1);
                if (await RenewAsync(sub, plan, end.AddDays(1), today, ct)) issued++;
            }
        }
        await db.SaveChangesAsync(ct);

        // Dunning: overdue → past due; overdue beyond the grace period → read-only.
        var overdue = await db.SubscriptionInvoices.Where(i => i.Status == InvoiceStatus.Open && i.DueOn < today).ToListAsync(ct);
        foreach (var group in overdue.GroupBy(i => i.SubscriptionId))
        {
            var sub = subs.FirstOrDefault(s => s.Id == group.Key) ?? await db.Subscriptions.FirstAsync(s => s.Id == group.Key, ct);
            var oldest = group.OrderBy(i => i.DueOn).First();
            var grace = sub.GraceDaysOverride ?? _options.GraceDays;
            if (sub.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue && oldest.DueOn.AddDays(grace) < today)
            {
                Suspend(sub, $"Invoice {oldest.Number} overdue");
                await NotifyAsync(sub, "billing.suspended", new Dictionary<string, string?>
                {
                    ["reason_sentence"] = $"Invoice {oldest.Number} was due on {oldest.DueOn:d MMM yyyy} and is still unpaid, so your account is now read-only.",
                    ["next_step"] = $"It reopens as soon as payment is received. {_options.PaymentInstructions}",
                }, ct);
                suspended++;
            }
            else if (sub.Status == SubscriptionStatus.Active)
            {
                sub.Status = SubscriptionStatus.PastDue;
                Audit(sub.TenantId, "billing.past_due", sub.Id, new { invoice = oldest.Number });
                await NotifyAsync(sub, "billing.past_due", new Dictionary<string, string?>
                {
                    ["invoice"] = oldest.Number, ["amount"] = $"{oldest.Currency} {oldest.Balance:N2}", ["due"] = oldest.DueOn.ToString("d MMM yyyy"),
                    ["pay_by"] = oldest.DueOn.AddDays(grace).ToString("d MMM yyyy"), ["payment_instructions"] = _options.PaymentInstructions,
                }, ct);
                pastDue++;
            }
        }
        await db.SaveChangesAsync(ct);
        reminders += await RemindAsync(subs, today, ct);
        return new BillingCycleResult(converted, expired, issued, pastDue, suspended, cancelled, reminders);
    }

    /// <summary>
    /// Reminders on top of the invoice, past-due and read-only messages: one a few days before the due date, and a final
    /// notice a few days before an overdue account becomes read-only. Each goes once per invoice.
    /// </summary>
    private async Task<int> RemindAsync(List<Subscription> subs, DateOnly today, CancellationToken ct)
    {
        int sent = 0;
        var before = _options.PaymentReminderDays; var final = _options.FinalNoticeDays;
        if (before <= 0 && final <= 0) return 0;
        var open = await db.SubscriptionInvoices.Where(i => i.Status == InvoiceStatus.Open && i.Total > i.AmountPaid).OrderBy(i => i.DueOn).ToListAsync(ct);
        foreach (var inv in open)
        {
            var sub = subs.FirstOrDefault(s => s.Id == inv.SubscriptionId);
            if (sub is null || sub.Status is not (SubscriptionStatus.Active or SubscriptionStatus.PastDue)) continue;
            // Not on the day it was issued: the invoice email has just gone.
            if (before > 0 && inv.IssuedOn < today && inv.DueOn >= today && inv.DueOn <= today.AddDays(before))
            {
                if (!await AlreadyNotifiedAsync(sub, "billing.invoice.reminder", inv.Number, ct))
                {
                    await NotifyAsync(sub, "billing.invoice.reminder", new Dictionary<string, string?>
                    {
                        ["invoice"] = inv.Number, ["amount"] = $"{inv.Currency} {inv.Balance:N2}", ["due"] = inv.DueOn.ToString("d MMM yyyy"), ["link"] = $"{PortalUrl}/billing",
                        ["payment_instructions"] = _options.PaymentInstructions,
                    }, ct, inv.Number);
                    sent++;
                }
            }
            // The cycle makes the account read-only once the oldest overdue invoice is more than the grace period past due.
            var readOnlyOn = inv.DueOn.AddDays((sub.GraceDaysOverride ?? _options.GraceDays) + 1);
            if (final > 0 && inv.DueOn < today && readOnlyOn > today && readOnlyOn <= today.AddDays(final))
            {
                if (!await AlreadyNotifiedAsync(sub, "billing.final_notice", inv.Number, ct))
                {
                    await NotifyAsync(sub, "billing.final_notice", new Dictionary<string, string?>
                    {
                        ["invoice"] = inv.Number, ["amount"] = $"{inv.Currency} {inv.Balance:N2}", ["due"] = inv.DueOn.ToString("d MMM yyyy"), ["read_only_on"] = readOnlyOn.ToString("d MMM yyyy"),
                        ["link"] = $"{PortalUrl}/billing", ["payment_instructions"] = _options.PaymentInstructions,
                    }, ct, inv.Number);
                    Audit(sub.TenantId, "billing.final_notice", sub.Id, new { inv.Number, readOnlyOn });
                    sent++;
                }
            }
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }

    /// <summary>
    /// At a month boundary: applies a pending interval change once the prepaid term (if any) is over, then starts the next
    /// quarterly or annual term with its up-front invoice. Returns whether an invoice was issued.
    /// </summary>
    private async Task<bool> RenewAsync(Subscription sub, Plan plan, DateOnly nextStart, DateOnly today, CancellationToken ct)
    {
        var termOver = sub.TermEnd is null || nextStart > sub.TermEnd;
        if (sub.NextInterval is { } next && (sub.Interval == BillingInterval.Monthly || termOver))
        {
            Audit(sub.TenantId, "billing.interval.changed", sub.Id, new { from = sub.Interval.ToString(), to = next.ToString(), effectiveFrom = nextStart });
            sub.Interval = next; sub.NextInterval = null; sub.TermStart = null; sub.TermEnd = null;
            termOver = true;
        }
        if (sub.Interval == BillingInterval.Monthly || !termOver) return false;
        if (!plan.Offers(sub.Interval))
        {
            // The plan stopped offering this interval: carry on monthly rather than bill a term at a price nobody set.
            Audit(sub.TenantId, "billing.interval.changed", sub.Id, new { from = sub.Interval.ToString(), to = nameof(BillingInterval.Monthly), reason = "Plan no longer offers it" });
            sub.Interval = BillingInterval.Monthly; sub.TermStart = null; sub.TermEnd = null;
            return false;
        }
        return await StartTermAsync(sub, plan, nextStart, today, ct);
    }

    /// <summary>Starts a quarterly or annual term on <paramref name="start"/> and invoices its base fee in advance. Idempotent per term.</summary>
    private async Task<bool> StartTermAsync(Subscription sub, Plan plan, DateOnly start, DateOnly issuedOn, CancellationToken ct)
    {
        if (sub.Interval == BillingInterval.Monthly) return false;
        var end = start.AddMonths(sub.Interval.Months()).AddDays(-1);
        sub.TermStart = start; sub.TermEnd = end;
        if (await db.SubscriptionInvoices.AnyAsync(i => i.SubscriptionId == sub.Id && i.PeriodStart == start && i.Kind == InvoiceKind.Term, ct)) return false;
        var vatRate = settings.VatRateOn(issuedOn);
        var (lines, subtotal, vat, total) = InvoiceCalculator.Term(plan, sub.Interval, vatRate, start, end);
        var inv = new SubscriptionInvoice
        {
            TenantId = sub.TenantId, SubscriptionId = sub.Id, Kind = InvoiceKind.Term, Number = await db.NextInvoiceNumberAsync(ct), PlanCode = plan.Code, PlanName = plan.Name,
            PeriodStart = start, PeriodEnd = end, IssuedOn = issuedOn, DueOn = issuedOn.AddDays(_options.InvoiceDueDays), Currency = plan.Currency,
            Lines = lines, BillableEmployees = plan.IncludedEmployees, Subtotal = subtotal, VatRate = vatRate, Vat = vat, Total = total,
            BillingName = sub.BillingName, BillingTaxPin = sub.BillingTaxPin,
        };
        if (total == 0) { inv.Status = InvoiceStatus.Paid; inv.PaidAt = DateTimeOffset.UtcNow; }
        db.SubscriptionInvoices.Add(inv);
        Audit(sub.TenantId, "billing.invoice.issued", inv.Id, new { inv.Number, inv.Total, term = $"{start:yyyy-MM-dd}/{end:yyyy-MM-dd}", interval = sub.Interval.ToString() });
        if (total > 0)
            await NotifyAsync(sub, "billing.invoice.term", new Dictionary<string, string?>
            {
                ["invoice"] = inv.Number, ["amount"] = $"{inv.Currency} {inv.Total:N2}", ["plan"] = plan.Name, ["period"] = $"{start:d MMM yyyy} – {end:d MMM yyyy}",
                ["due"] = inv.DueOn.ToString("d MMM yyyy"), ["payment_instructions"] = _options.PaymentInstructions,
            }, ct);
        return true;
    }

    /// <summary>Invoices one ended month in arrears. Returns false (and issues nothing) when nothing is owed for it.</summary>
    private async Task<bool> IssueInvoiceAsync(Subscription sub, Plan plan, DateOnly start, DateOnly end, DateOnly issuedOn, bool includeBaseFee, CancellationToken ct)
    {
        var headcount = await db.Employees.CountAsync(e => e.TenantId == sub.TenantId && SubscriptionService.CountedStatuses.Contains(e.Status), ct);
        var vatRate = settings.VatRateOn(issuedOn); // the rate in force when the invoice is issued
        var usage = plan.UsagePrices.Count > 0 ? await UsageMeasure.ForPeriodAsync(db, sub.TenantId, start, end, ct) : null;
        var (lines, subtotal, vat, total) = InvoiceCalculator.Calculate(plan, headcount, vatRate, start, end, includeBaseFee, usage);
        if (!includeBaseFee && lines.Count == 0) return false; // a prepaid month with nobody above the included employees
        var inv = new SubscriptionInvoice
        {
            TenantId = sub.TenantId, SubscriptionId = sub.Id, Number = await db.NextInvoiceNumberAsync(ct), PlanCode = plan.Code, PlanName = plan.Name,
            PeriodStart = start, PeriodEnd = end, IssuedOn = issuedOn, DueOn = issuedOn.AddDays(_options.InvoiceDueDays), Currency = plan.Currency,
            Lines = lines, BillableEmployees = headcount, Subtotal = subtotal, VatRate = vatRate, Vat = vat, Total = total,
            BillingName = sub.BillingName, BillingTaxPin = sub.BillingTaxPin,
        };
        if (total == 0) { inv.Status = InvoiceStatus.Paid; inv.PaidAt = DateTimeOffset.UtcNow; }
        db.SubscriptionInvoices.Add(inv);
        Audit(sub.TenantId, "billing.invoice.issued", inv.Id, new { inv.Number, inv.Total, headcount });
        if (total > 0)
            await NotifyAsync(sub, "billing.invoice", new Dictionary<string, string?>
            {
                ["invoice"] = inv.Number, ["period"] = $"{start:d MMM} – {end:d MMM yyyy}", ["amount"] = $"{inv.Currency} {total:N2}", ["due"] = inv.DueOn.ToString("d MMM yyyy"),
                ["link"] = $"{PortalUrl}/billing", ["payment_instructions"] = _options.PaymentInstructions,
            }, ct);
        return true;
    }

    // ------------------------------------------------------------------ Payments

    public async Task<SubscriptionInvoice> RecordPaymentAsync(Guid invoiceId, decimal amount, BillingPaymentMethod method, string reference, DateTimeOffset? receivedAt, string? notes, DateOnly today, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var inv = await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException(nameof(SubscriptionInvoice), invoiceId);
        if (inv.Status != InvoiceStatus.Open) throw new InvalidStateException($"Invoice {inv.Number} is {inv.Status.ToString().ToLowerInvariant()}.");
        if (amount <= 0) throw new DomainException("Enter the amount received.", "VALIDATION");
        if (amount > inv.Balance) throw new DomainException($"That is more than the {inv.Currency} {inv.Balance:N2} outstanding on {inv.Number}.", "VALIDATION");
        if (string.IsNullOrWhiteSpace(reference)) throw new DomainException("Enter the payment reference (M-Pesa code, bank reference).", "VALIDATION");
        if (await db.SubscriptionPayments.AnyAsync(p => p.Reference == reference.Trim() && p.Method == method, ct))
            throw new DomainException($"A {method} payment with reference {reference.Trim()} is already recorded.", "DUPLICATE");

        db.SubscriptionPayments.Add(new SubscriptionPayment
        {
            TenantId = inv.TenantId, InvoiceId = inv.Id, Amount = amount, Method = method, Reference = reference.Trim(), ReceivedAt = receivedAt ?? DateTimeOffset.UtcNow,
            RecordedByName = tenant.UserName, Notes = notes,
        });
        inv.AmountPaid += amount;
        if (inv.AmountPaid >= inv.Total) { inv.Status = InvoiceStatus.Paid; inv.PaidAt = DateTimeOffset.UtcNow; }
        Audit(inv.TenantId, "billing.payment.recorded", inv.Id, new { inv.Number, amount, method = method.ToString(), reference = reference.Trim() });
        await db.SaveChangesAsync(ct);
        await ReconcileStandingAsync(inv.SubscriptionId, today, ct);
        return inv;
    }

    public async Task<SubscriptionInvoice> VoidInvoiceAsync(Guid invoiceId, string reason, DateOnly today, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var inv = await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException(nameof(SubscriptionInvoice), invoiceId);
        if (inv.Status != InvoiceStatus.Open) throw new InvalidStateException($"Only open invoices can be voided; {inv.Number} is {inv.Status}.");
        if (inv.AmountPaid > 0) throw new InvalidStateException("Payments have been recorded against this invoice. Refund them before voiding.");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Give a reason for voiding the invoice.", "VALIDATION");
        inv.Status = InvoiceStatus.Void; inv.VoidedAt = DateTimeOffset.UtcNow; inv.VoidReason = reason.Trim();
        Audit(inv.TenantId, "billing.invoice.voided", inv.Id, new { inv.Number, reason });
        await db.SaveChangesAsync(ct);
        await ReconcileStandingAsync(inv.SubscriptionId, today, ct);
        return inv;
    }

    /// <summary>After money comes in: an account held back only for non-payment returns to good standing once nothing is overdue.</summary>
    private async Task ReconcileStandingAsync(Guid subscriptionId, DateOnly today, CancellationToken ct)
    {
        var sub = await db.Subscriptions.FirstAsync(s => s.Id == subscriptionId, ct);
        var stillOverdue = await db.SubscriptionInvoices.AnyAsync(i => i.SubscriptionId == sub.Id && i.Status == InvoiceStatus.Open && i.DueOn < today, ct);
        if (stillOverdue) return;
        var heldForNonPayment = sub.Status == SubscriptionStatus.Suspended && sub.SuspensionReason?.Contains("overdue", StringComparison.OrdinalIgnoreCase) == true;
        if (sub.Status == SubscriptionStatus.PastDue || heldForNonPayment)
        {
            sub.Status = SubscriptionStatus.Active; sub.SuspendedAt = null; sub.SuspensionReason = null;
            if (sub.CurrentPeriodEnd is { } end && end < today) { sub.CurrentPeriodStart = today; sub.CurrentPeriodEnd = today.AddMonths(1).AddDays(-1); }
            Audit(sub.TenantId, "billing.reinstated", sub.Id);
            await NotifyAsync(sub, "billing.reinstated", new Dictionary<string, string?>(), ct);
            await db.SaveChangesAsync(ct);
        }
    }

    // ------------------------------------------------------------------ Operator actions

    public async Task<Subscription> ExtendTrialAsync(Guid tenantId, DateOnly until, DateOnly today, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var sub = await RequireAsync(tenantId, ct);
        if (until <= today) throw new DomainException("Choose a date after today.", "VALIDATION");
        // A trial, or an account made read-only during its trial (trial ended, suspended by the operator, cancelled).
        if (!sub.InTrialStage || sub.Status is not (SubscriptionStatus.Trialing or SubscriptionStatus.Suspended or SubscriptionStatus.Cancelled))
            throw new InvalidStateException("Only an account that is still in its free trial, or was made read-only during it, can have its trial extended.");
        var before = sub.TrialEndsOn;
        var status = sub.Status;
        sub.Status = SubscriptionStatus.Trialing; sub.TrialEndsOn = until;
        sub.SuspendedAt = null; sub.SuspensionReason = null; sub.CancelledAt = null; sub.CancellationReason = null; sub.CancelAtPeriodEnd = false;
        Audit(tenantId, "billing.trial.extended", sub.Id, new { before, until, from = status.ToString() });
        // The customer hears about it: otherwise a read-only account reopens, or the ending reminder is contradicted, unexplained.
        await NotifyAsync(sub, "billing.trial.extended", new Dictionary<string, string?> { ["trial_end"] = until.ToString("d MMMM yyyy"), ["link"] = $"{PortalUrl}/billing" }, ct);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    /// <summary>
    /// The operator ending a subscription. A trial, or <paramref name="immediately"/>, closes it now (read-only, data kept);
    /// otherwise it runs to the end of the paid period, is billed for it, and closes then. Unpaid invoices stay payable.
    /// </summary>
    public async Task<Subscription> CancelAsync(Guid tenantId, string reason, bool immediately, CancellationToken ct)
    {
        var sub = await RequireAsync(tenantId, ct);
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Give a reason for cancelling.", "VALIDATION");
        if (sub.Status == SubscriptionStatus.Cancelled) throw new InvalidStateException("The subscription is already cancelled.");
        sub.CancellationReason = reason.Trim();
        if (immediately || sub.InTrialStage || sub.CurrentPeriodEnd is null)
        {
            sub.Status = SubscriptionStatus.Cancelled; sub.CancelledAt = DateTimeOffset.UtcNow; sub.CancelAtPeriodEnd = false;
            Audit(tenantId, "billing.subscription.cancelled", sub.Id, new { reason = sub.CancellationReason, immediately = true });
            await NotifyAsync(sub, "billing.cancelled", new Dictionary<string, string?>
            {
                ["details"] = $"Your subscription was cancelled: {sub.CancellationReason}. The account is now read-only.", ["reopen_sentence"] = $". Contact {_options.SupportEmail ?? "support"} to reopen it.",
            }, ct);
        }
        else
        {
            sub.CancelAtPeriodEnd = true;
            Audit(tenantId, "billing.subscription.cancel_scheduled", sub.Id, new { reason = sub.CancellationReason, endsOn = sub.PaidThrough });
            await NotifyAsync(sub, "billing.cancel_scheduled", new Dictionary<string, string?> { ["ends_on"] = sub.PaidThrough?.ToString("d MMM yyyy"), ["reason"] = sub.CancellationReason }, ct);
        }
        await db.SaveChangesAsync(ct);
        return sub;
    }

    /// <summary>The operator changing how a customer's base fee is billed; same timing as the customer's own change.</summary>
    public async Task<(Subscription Sub, DateOnly? EffectiveFrom)> SetIntervalAsync(Guid tenantId, BillingInterval interval, CancellationToken ct)
    {
        var sub = await RequireAsync(tenantId, ct);
        var from = await subscriptions.ScheduleIntervalAsync(sub, interval, ct);
        Audit(tenantId, "billing.interval.scheduled", sub.Id, new { interval = interval.ToString(), from });
        await db.SaveChangesAsync(ct);
        return (sub, from);
    }

    public async Task<Subscription> SetGraceDaysAsync(Guid tenantId, int? days, string? reason, CancellationToken ct)
    {
        var sub = await RequireAsync(tenantId, ct);
        if (days is < 0 or > 90) throw new DomainException("Choose between 0 and 90 days, or none for the platform default.", "VALIDATION");
        if (days is not null && string.IsNullOrWhiteSpace(reason)) throw new DomainException("Give a reason, e.g. the payment terms agreed.", "VALIDATION");
        var before = sub.GraceDaysOverride;
        sub.GraceDaysOverride = days;
        Audit(tenantId, "billing.grace.changed", sub.Id, new { before, after = days, defaultDays = _options.GraceDays, reason = reason?.Trim() });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<Subscription> SuspendAsync(Guid tenantId, string reason, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var sub = await RequireAsync(tenantId, ct);
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Give a reason for suspending the account.", "VALIDATION");
        if (sub.IsReadOnly) throw new InvalidStateException("The account is already read-only.");
        Suspend(sub, reason.Trim());
        await NotifyAsync(sub, "billing.suspended", new Dictionary<string, string?>
        {
            ["reason_sentence"] = $"Your account has been made read-only: {reason.Trim()}.", ["next_step"] = $"Contact {_options.SupportEmail ?? "support"} if you have questions.",
        }, ct);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<Subscription> ReactivateAsync(Guid tenantId, DateOnly today, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var sub = await RequireAsync(tenantId, ct);
        if (!sub.IsReadOnly && sub.Status != SubscriptionStatus.PastDue) throw new InvalidStateException("The account is already active.");
        var before = sub.Status;
        if (sub.InTrialStage && sub.IsReadOnly)
        {
            // Back to the trial it was on, with the same end date. Billing starts only when that trial converts as usual.
            if (sub.TrialEndsOn < today)
                throw new InvalidStateException($"The free trial ended on {sub.TrialEndsOn:d MMM yyyy}, so there is no trial to return to. Use Extend trial to give it a new end date.");
            sub.Status = SubscriptionStatus.Trialing; sub.SuspendedAt = null; sub.SuspensionReason = null; sub.CancelledAt = null; sub.CancellationReason = null; sub.CancelAtPeriodEnd = false;
            Audit(tenantId, "billing.reactivated", sub.Id, new { before = before.ToString(), after = sub.Status.ToString(), sub.TrialEndsOn });
            await db.SaveChangesAsync(ct);
            return sub;
        }
        sub.Status = SubscriptionStatus.Active; sub.SuspendedAt = null; sub.SuspensionReason = null; sub.CancelledAt = null; sub.CancelAtPeriodEnd = false;
        sub.ActivatedAt ??= DateTimeOffset.UtcNow;
        if (sub.CurrentPeriodEnd is null || sub.CurrentPeriodEnd < today) { sub.CurrentPeriodStart = today; sub.CurrentPeriodEnd = today.AddMonths(1).AddDays(-1); }
        Audit(tenantId, "billing.reactivated", sub.Id, new { before = before.ToString(), after = sub.Status.ToString() });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<Subscription> AssignPlanAsync(Guid tenantId, string planCode, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var sub = await RequireAsync(tenantId, ct);
        var from = await db.Plans.IgnoreQueryFilters().Where(p => p.Id == sub.PlanId).Select(p => p.Code).FirstAsync(ct);
        await subscriptions.ApplyPlanAsync(sub, planCode, operatorAssigned: true, ct);
        Audit(tenantId, "billing.plan.assigned", sub.Id, new { from, to = planCode });
        await db.SaveChangesAsync(ct);
        return sub;
    }

    /// <summary>Puts an operator-managed tenant (no subscription yet) onto a plan, active from today.</summary>
    public async Task<Subscription> StartSubscriptionAsync(Guid tenantId, string planCode, DateOnly today, CancellationToken ct, BillingInterval interval = BillingInterval.Monthly)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        if (await db.Subscriptions.AnyAsync(s => s.TenantId == tenantId, ct)) throw new InvalidStateException("The organisation already has a subscription.");
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct)) throw new NotFoundException("Tenant", tenantId);
        var sub = new Subscription { TenantId = tenantId, Status = SubscriptionStatus.Active, ActivatedAt = DateTimeOffset.UtcNow, CurrentPeriodStart = today, CurrentPeriodEnd = today.AddMonths(1).AddDays(-1) };
        await subscriptions.ApplyPlanAsync(sub, planCode, operatorAssigned: true, ct);
        var plan = await db.Plans.IgnoreQueryFilters().FirstAsync(p => p.Id == sub.PlanId, ct);
        if (!plan.Offers(interval)) throw new DomainException($"The {plan.Name} plan isn't offered {interval.ToString().ToLowerInvariant()}.", "VALIDATION");
        sub.Interval = interval;
        db.Subscriptions.Add(sub);
        Audit(tenantId, "billing.subscription.started", sub.Id, new { plan = planCode, interval = interval.ToString() });
        await StartTermAsync(sub, plan, today, today, ct);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    private async Task<Subscription> RequireAsync(Guid tenantId, CancellationToken ct)
    {
        // Callers hold a SuppressTenantIsolation scope.
        return await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId, ct)
               ?? throw new DomainException("This organisation is operator-managed and has no subscription. Start one first.", "NOT_FOUND");
    }

    private void Suspend(Subscription sub, string reason)
    {
        sub.Status = SubscriptionStatus.Suspended; sub.SuspendedAt = DateTimeOffset.UtcNow; sub.SuspensionReason = reason;
        Audit(sub.TenantId, "billing.suspended", sub.Id, new { reason });
    }

    /// <summary>Operator and system actions are written to the customer's own audit log, so they can see what was done to their account.</summary>
    private void Audit(Guid tenantId, string action, Guid entityId, object? details = null) =>
        db.PayrollAuditLogs.Add(new PayrollAuditLog
        {
            TenantId = tenantId, ActorId = tenant.UserId, ActorName = tenant.UserName ?? "billing", Action = action, EntityType = nameof(Subscription), EntityId = entityId,
            Details = details is null ? null : System.Text.Json.JsonSerializer.Serialize(details, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            IpAddress = tenant.IpAddress,
        });

    /// <summary>Whether this reminder went already: by its dedupe key (the invoice, the trial's end date), never the subject, which a template can change.</summary>
    private Task<bool> AlreadyNotifiedAsync(Subscription sub, string template, string dedupeKey, CancellationToken ct) =>
        db.NotificationMessages.AnyAsync(m => m.TenantId == sub.TenantId && m.Template == template && m.EntityId == sub.Id && m.DedupeKey == dedupeKey, ct);

    /// <summary>Billing mail goes to the billing contact, or to the tenant administrators when none is set. Never contains payroll figures.</summary>
    private async Task NotifyAsync(Subscription sub, string key, Dictionary<string, string?> values, CancellationToken ct, string? dedupeKey = null)
    {
        var recipients = new List<(string Email, string? Name)>();
        if (!string.IsNullOrWhiteSpace(sub.BillingEmail)) recipients.Add((sub.BillingEmail, sub.BillingName));
        else
            recipients.AddRange((await db.Users.Where(u => u.TenantId == sub.TenantId && u.IsActive).ToListAsync(ct))
                .Where(u => u.Roles.Contains(Roles.TenantAdministrator)).Select(u => (u.Email, (string?)u.DisplayName)));
        foreach (var (email, name) in recipients)
        {
            var r = templates.Render(key, sub.TenantId, name, values);
            db.NotificationMessages.Add(new NotificationMessage
            {
                TenantId = sub.TenantId, Channel = NotificationChannel.Email, Recipient = email, RecipientName = name, Template = r.OutboxTemplate, Subject = r.Subject, Body = r.Body,
                EntityType = nameof(Subscription), EntityId = sub.Id, NextAttemptAt = DateTimeOffset.UtcNow, DedupeKey = dedupeKey,
                ReplyTo = _options.SupportEmail, // questions about an invoice or the account reach support
            });
        }
    }
}

/// <summary>Runs the billing cycle every few hours when SaaS mode is on.</summary>
public sealed class BillingJob(IServiceScopeFactory scopes, ILogger<BillingJob> log, JobMonitor monitor) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await monitor.RunAsync(JobMonitor.Billing, async () =>
                {
                    using var scope = scopes.CreateScope();
                    var ctx = scope.ServiceProvider.GetRequiredService<TenantContext>();
                    ctx.UserName = "billing"; ctx.IsSystem = true;
                    var r = await scope.ServiceProvider.GetRequiredService<BillingService>().RunCycleAsync(BusinessClock.Today(), stoppingToken);
                    if (r != new BillingCycleResult(0, 0, 0, 0, 0, 0, 0)) log.LogInformation("Billing cycle: {Result}", r);
                    return r.ToString();
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Billing cycle failed"); }
            try { await Task.Delay(TimeSpan.FromHours(6), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
