using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Infrastructure.Services.Saas;

namespace Ecosys.Payroll.Tests.Engine;

public class SaasAnalyticsTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), D = Guid.NewGuid(), E = Guid.NewGuid(), F = Guid.NewGuid();
    private static DateOnly D8(int y, int m, int d) => new(y, m, d);

    private static AnalyticsInvoice Month(Guid t, int month, decimal amount) => new(t, InvoiceKind.Period, D8(2026, month, 10), D8(2026, month, 10).AddMonths(1).AddDays(-1), amount);

    private static AnalyticsReport Report() => SaasAnalytics.Build(
        [
            Month(A, 6, 10_000), Month(A, 7, 10_000), Month(A, 8, 12_000), Month(A, 9, 12_000), Month(A, 10, 12_000), // grows in August
            Month(B, 6, 5_000), Month(B, 7, 5_000),                                                                  // leaves after July
            new(C, InvoiceKind.Term, D8(2026, 7, 1), D8(2027, 6, 30), 120_000),                                      // a year up front
            Month(D, 6, 3_000), Month(D, 8, 3_000), Month(D, 9, 3_000), Month(D, 10, 3_000),                          // skips July
        ],
        [
            new(A, "Alpha", "Standard", D8(2026, 5, 1), D8(2026, 5, 31), false, true, 12_000, "Active", null, null),
            new(B, "Beta", "Starter", D8(2026, 5, 1), D8(2026, 5, 31), false, false, 0, "Cancelled", D8(2026, 8, 1), "Too expensive"),
            new(C, "Gamma", "Standard", D8(2026, 6, 3), D8(2026, 6, 30), false, true, 10_000, "Active", null, null),
            new(D, "Delta", "Starter", D8(2026, 4, 1), null, false, true, 3_000, "Active", null, null),
            new(E, "Epsilon", "Starter", D8(2026, 10, 2), D8(2026, 10, 31), false, false, 0, "Suspended", null, null), // trial lapsed
            new(F, "Zeta", "Starter", D8(2026, 11, 5), D8(2026, 11, 30), true, false, 0, "Trialing", null, null),
        ],
        today: D8(2026, 11, 15), months: 6);

    [Fact]
    public void Revenue_movements_come_from_invoice_history()
    {
        var m = Report().Months.ToDictionary(x => x.Month.Month);
        Assert.Equal([6, 7, 8, 9, 10, 11], m.Keys.Order());

        Assert.Equal((3, 3, 18_000m), (m[6].Paying, m[6].New, m[6].Mrr));
        // July: Gamma's year is spread at 10,000 a month; Delta pauses.
        Assert.Equal((3, 1, 1, 25_000m, 10_000m, 3_000m), (m[7].Paying, m[7].New, m[7].Churned, m[7].Mrr, m[7].NewMrr, m[7].ChurnedMrr));
        Assert.Equal(33.3m, m[7].LogoChurnPercent);
        // August: Alpha grows, Beta leaves, Delta comes back.
        Assert.Equal((2_000m, 5_000m, 1, 3_000m), (m[8].ExpansionMrr, m[8].ChurnedMrr, m[8].Reactivated, m[8].ReactivatedMrr));
        // November isn't invoiced yet (arrears): today's monthly values stand in, and the month says so.
        Assert.True(m[11].Provisional);
        Assert.False(m[10].Provisional);
        Assert.Equal((3, 25_000m), (m[11].Paying, m[11].Mrr));
    }

    [Fact]
    public void Trials_cohorts_and_customers()
    {
        var r = Report();
        var trials = r.Trials.ToDictionary(t => t.Month.Month);
        Assert.Equal((1, 1), (trials[6].SignUps, trials[6].Converted));
        Assert.Equal(1, trials[10].Lapsed);
        Assert.Equal(1, trials[11].StillInTrial);
        Assert.Equal(50m, r.TrialConversionPercent); // a trial still running isn't counted either way
        Assert.Equal(1, r.Months.Single(x => x.Month.Month == 7).TrialConversions);

        var june = r.Cohorts.Single(c => c.Cohort == D8(2026, 6, 1));
        Assert.Equal((3, 18_000m), (june.Size, june.StartingMrr));
        Assert.Equal([100m, 66.7m, 66.7m], june.Retained.Take(3));
        Assert.Equal(83.3m, june.RevenueRetained[1]);

        Assert.Equal("Alpha", r.Customers[0].Name);
        Assert.Equal(56_000m, r.Customers[0].Lifetime);
        Assert.Equal(8_333.33m, r.Arpa);
        Assert.Equal(1, r.CancellationReasons["Too expensive"]);
    }
}
