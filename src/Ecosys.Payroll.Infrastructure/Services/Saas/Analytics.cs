using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Engine.Rules;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>One issued (not void) subscription invoice: what it charged, ex VAT, and for which months.</summary>
public sealed record AnalyticsInvoice(Guid TenantId, InvoiceKind Kind, DateOnly PeriodStart, DateOnly PeriodEnd, decimal Subtotal);

/// <summary>
/// A customer's subscription as it is today. <paramref name="Paying"/>: past its trial and active or past due.
/// <paramref name="CurrentMrr"/>: what it is worth a month now, ex VAT, used for months not invoiced yet.
/// </summary>
public sealed record AnalyticsCustomer(Guid TenantId, string Name, string Plan, DateOnly SignedUp, DateOnly? TrialEndsOn, bool InTrial, bool Paying,
    decimal CurrentMrr, string Status, DateOnly? CancelledOn, string? CancellationReason);

public sealed record MonthFigures(DateOnly Month, bool Provisional, int Paying, int New, int Reactivated, int Churned, decimal Mrr, decimal NewMrr,
    decimal ExpansionMrr, decimal ContractionMrr, decimal ChurnedMrr, decimal ReactivatedMrr, decimal? LogoChurnPercent, decimal? RevenueChurnPercent,
    int SignUps, int TrialConversions);

public sealed record TrialMonth(DateOnly Month, int SignUps, int Converted, int Lapsed, int StillInTrial, decimal? ConversionPercent);

/// <summary>Customers who started paying in <see cref="Cohort"/>: the share still paying (and of the revenue) N months later.</summary>
public sealed record CohortRow(DateOnly Cohort, int Size, decimal StartingMrr, IReadOnlyList<decimal> Retained, IReadOnlyList<decimal> RevenueRetained);

public sealed record CustomerRevenue(Guid TenantId, string Name, string Plan, string Status, decimal Mrr, decimal Invoiced12Months, decimal Lifetime,
    DateOnly? PayingSince, int MonthsPaying);

public sealed record AnalyticsReport(IReadOnlyList<MonthFigures> Months, IReadOnlyList<TrialMonth> Trials, decimal? TrialConversionPercent,
    IReadOnlyList<CohortRow> Cohorts, IReadOnlyList<CustomerRevenue> Customers, decimal Arpa, IReadOnlyDictionary<string, int> CancellationReasons);

/// <summary>
/// Subscription analytics from invoice history. Subscriptions keep only their current state, so revenue is rebuilt from
/// what was invoiced: each invoice's subtotal is spread over the months it covers (a term invoice over three or twelve).
/// Months after a paying customer's last invoice (billing is in arrears) take its current monthly value and are
/// marked provisional. Pure: no database or clock.
/// </summary>
public static class SaasAnalytics
{
    private static DateOnly MonthOf(DateOnly d) => new(d.Year, d.Month, 1);

    public static AnalyticsReport Build(IReadOnlyList<AnalyticsInvoice> invoices, IReadOnlyList<AnalyticsCustomer> customers, DateOnly today, int months)
    {
        var r = RoundingRule.Default;
        var thisMonth = MonthOf(today);
        var first = thisMonth.AddMonths(-(months - 1));

        // Monthly revenue per customer, by month.
        var revenue = new Dictionary<Guid, SortedDictionary<DateOnly, decimal>>();
        void Add(Guid t, DateOnly m, decimal v)
        {
            if (!revenue.TryGetValue(t, out var byMonth)) revenue[t] = byMonth = [];
            byMonth[m] = byMonth.GetValueOrDefault(m) + v;
        }
        var lastInvoiced = new Dictionary<Guid, DateOnly>();
        foreach (var inv in invoices)
        {
            var start = MonthOf(inv.PeriodStart);
            var span = inv.Kind == InvoiceKind.Term ? Math.Max(1, (inv.PeriodEnd.Year - start.Year) * 12 + inv.PeriodEnd.Month - start.Month + 1) : 1;
            for (var k = 0; k < span; k++) Add(inv.TenantId, start.AddMonths(k), inv.Subtotal / span);
            var end = start.AddMonths(span - 1);
            // Only period invoices say a month was used: a term invoice is paid in advance, extras still come monthly.
            if (inv.Kind == InvoiceKind.Period && (!lastInvoiced.TryGetValue(inv.TenantId, out var l) || end > l)) lastInvoiced[inv.TenantId] = end;
        }
        var provisionalFrom = thisMonth;
        foreach (var c in customers.Where(c => c.Paying && c.CurrentMrr > 0))
        {
            // Billing is in arrears: fill from the month after the last period invoice (or the first paid month) to now.
            var from = lastInvoiced.TryGetValue(c.TenantId, out var l) ? l.AddMonths(1)
                : revenue.TryGetValue(c.TenantId, out var known) && known.Count > 0 ? known.Keys.Min() : MonthOf(c.TrialEndsOn?.AddDays(1) ?? c.SignedUp);
            // Paying today means paying this month, whatever the invoices say about later ones.
            if (from > thisMonth) from = thisMonth;
            for (var m = from; m <= thisMonth; m = m.AddMonths(1))
            {
                var invoiced = revenue.TryGetValue(c.TenantId, out var byMonth) ? byMonth.GetValueOrDefault(m) : 0m;
                // A term's base fee is already spread over the month; only add what a period invoice would bring.
                // (Less than a shilling apart is rounding between the spread term fee and today's monthly value.)
                if (c.CurrentMrr - invoiced < 1m) continue;
                Add(c.TenantId, m, c.CurrentMrr - invoiced);
                if (m < provisionalFrom) provisionalFrom = m;
            }
        }

        decimal At(Guid t, DateOnly m) => revenue.TryGetValue(t, out var b) ? b.GetValueOrDefault(m) : 0m;
        // History stops at this month: a term paid up front, or a period starting tomorrow, isn't revenue yet.
        var firstPaid = revenue.Where(x => x.Value.Any(v => v.Value > 0 && v.Key <= thisMonth))
            .ToDictionary(x => x.Key, x => x.Value.First(v => v.Value > 0).Key);

        var monthRows = new List<MonthFigures>();
        for (var m = first; m <= thisMonth; m = m.AddMonths(1))
        {
            var prev = m.AddMonths(-1);
            int paying = 0, added = 0, back = 0, lost = 0;
            decimal mrr = 0, newMrr = 0, expansion = 0, contraction = 0, churned = 0, reactivated = 0, startMrr = 0;
            var startCount = 0;
            foreach (var t in revenue.Keys)
            {
                var now = At(t, m); var before = At(t, prev);
                if (before > 0) { startCount++; startMrr += before; }
                if (now > 0) { paying++; mrr += now; }
                if (now > 0 && before <= 0)
                {
                    if (firstPaid[t] == m) { added++; newMrr += now; } else { back++; reactivated += now; }
                }
                else if (now <= 0 && before > 0) { lost++; churned += before; }
                else if (now > before) expansion += now - before;
                else if (now < before) contraction += before - now;
            }
            monthRows.Add(new MonthFigures(m, m >= provisionalFrom, paying, added, back, lost, r.Apply(mrr), r.Apply(newMrr), r.Apply(expansion), r.Apply(contraction),
                r.Apply(churned), r.Apply(reactivated),
                startCount == 0 ? null : Pct(lost, startCount), startMrr == 0 ? null : Pct(churned + contraction, startMrr),
                customers.Count(c => MonthOf(c.SignedUp) == m),
                customers.Count(c => c.TrialEndsOn is not null && firstPaid.TryGetValue(c.TenantId, out var f) && f == m)));
        }

        // Trials, by the month the organisation signed up. Converted: it went on to pay.
        var trials = new List<TrialMonth>();
        for (var m = first; m <= thisMonth; m = m.AddMonths(1))
        {
            var cohort = customers.Where(c => c.TrialEndsOn is not null && MonthOf(c.SignedUp) == m).ToList();
            var converted = cohort.Count(c => firstPaid.ContainsKey(c.TenantId) || c.Paying);
            var inTrial = cohort.Count(c => c.InTrial && !firstPaid.ContainsKey(c.TenantId));
            var lapsed = cohort.Count - converted - inTrial;
            trials.Add(new TrialMonth(m, cohort.Count, converted, lapsed, inTrial, converted + lapsed == 0 ? null : Pct(converted, converted + lapsed)));
        }
        var decided = trials.Sum(t => t.Converted + t.Lapsed);

        // Cohorts by first paid month: who is still paying at each later month, and their share of the starting revenue.
        var cohorts = firstPaid.Where(f => f.Value >= first).GroupBy(f => f.Value).OrderBy(g => g.Key).Select(g =>
        {
            var members = g.Select(x => x.Key).ToList();
            var startMrr = members.Sum(t => At(t, g.Key));
            var retained = new List<decimal>(); var revenueRetained = new List<decimal>();
            for (var m = g.Key; m <= thisMonth; m = m.AddMonths(1))
            {
                retained.Add(Pct(members.Count(t => At(t, m) > 0), members.Count));
                revenueRetained.Add(startMrr == 0 ? 0 : Pct(members.Sum(t => At(t, m)), startMrr));
            }
            return new CohortRow(g.Key, members.Count, r.Apply(startMrr), retained, revenueRetained);
        }).ToList();

        var yearAgo = thisMonth.AddMonths(-11);
        var perCustomer = customers.Where(c => revenue.ContainsKey(c.TenantId)).Select(c =>
        {
            var byMonth = revenue[c.TenantId];
            var invoicedOnly = invoices.Where(i => i.TenantId == c.TenantId).ToList();
            return new CustomerRevenue(c.TenantId, c.Name, c.Plan, c.Status, c.Paying ? r.Apply(c.CurrentMrr) : 0m,
                r.Apply(invoicedOnly.Where(i => MonthOf(i.PeriodStart) >= yearAgo).Sum(i => i.Subtotal)), r.Apply(invoicedOnly.Sum(i => i.Subtotal)),
                firstPaid.TryGetValue(c.TenantId, out var since) ? since : null, byMonth.Count(v => v.Value > 0 && v.Key <= thisMonth));
        }).OrderByDescending(c => c.Mrr).ThenByDescending(c => c.Lifetime).ToList();

        var payingNow = customers.Where(c => c.Paying).ToList();
        var reasons = customers.Where(c => c.CancelledOn is { } d && d >= first)
            .GroupBy(c => string.IsNullOrWhiteSpace(c.CancellationReason) ? "No reason given" : c.CancellationReason!.Trim())
            .OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());

        return new AnalyticsReport(monthRows, trials, decided == 0 ? null : Pct(trials.Sum(t => t.Converted), decided), cohorts, perCustomer,
            payingNow.Count == 0 ? 0 : r.Apply(payingNow.Sum(c => c.CurrentMrr) / payingNow.Count), reasons);
    }

    /// <summary>A percentage to one decimal place (a ratio, not money).</summary>
    private static decimal Pct(decimal part, decimal whole) => Math.Round(part * 100m / whole, 1, MidpointRounding.AwayFromZero);
}
