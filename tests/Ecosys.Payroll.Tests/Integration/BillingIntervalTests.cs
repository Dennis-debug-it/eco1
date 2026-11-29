using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Quarterly and annual billing: the base fee for the term up front, extra employees monthly in arrears.</summary>
public partial class SaasTests
{
    /// <summary>KES 3,000 a month for 5 employees, KES 100 each above that; 10% off a quarter paid up front; not offered annually.</summary>
    private async Task EnsureQuarterlyPlanAsync()
    {
        var admin = await OperatorAsync();
        if ((await admin.GetJson($"{P}/plans")).AsArray().Any(p => p!["plan"]!["code"].Str() == "quarterly")) return;
        await admin.PostJson($"{P}/plans", new { code = "quarterly", name = "Quarterly Test", monthlyBaseFee = 3000m, includedEmployees = 5, pricePerAdditionalEmployee = 100m,
            maxEmployees = 100, maxLegalEntities = 1, features = Array.Empty<string>(), isPublic = true, isActive = true, sortOrder = 9, quarterlyDiscountPercent = 10m });
    }

    /// <summary>Records payment of every open invoice, as finance would when the money arrives.</summary>
    private async Task PayAllAsync(Guid tenantId)
    {
        var finance = await OperatorAsync(Domain.Identity.Roles.PlatformFinance);
        foreach (var inv in (await InvoicesAsync(tenantId)).Where(i => i.Status == InvoiceStatus.Open))
            await finance.PostJson($"{P}/invoices/{inv.Id}/payments", new { amount = inv.Balance, method = "MPesa", reference = $"T{Guid.NewGuid():N}"[..10].ToUpperInvariant(), receivedAt = DateTimeOffset.UtcNow });
    }

    private Task<List<SubscriptionInvoice>> InvoicesAsync(Guid tenantId) =>
        app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().OrderBy(i => i.PeriodStart).ThenBy(i => i.Kind).ToListAsync());

    [Fact]
    public async Task Quarterly_billing_invoices_the_base_fee_up_front_and_extra_employees_monthly()
    {
        await EnsureQuarterlyPlanAsync();
        var (admin, _, tenantId) = await SignUpAsync("Quarterly Payer", plan: "quarterly");
        var activate = new { billingName = "Quarterly Payer Ltd", billingEmail = "accounts@quarterly.example", interval = "Annual" };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{B}/billing/activate", activate, PayrollApiFixture.Json)).StatusCode); // not offered
        await admin.PostJson($"{B}/billing/activate", activate with { interval = "Quarterly" });
        foreach (var n in Enumerable.Range(1, 7)) Assert.Equal(HttpStatusCode.Created, (await AddEmployeeAsync(admin, $"Q{n}")).StatusCode); // 2 above the 5 included

        var trialEnd = (await SubscriptionAsync(tenantId)).TrialEndsOn!.Value;
        await RunBillingAsync(trialEnd.AddDays(1), tenantId);
        var sub = await SubscriptionAsync(tenantId);
        Assert.Equal(BillingInterval.Quarterly, sub.Interval);
        Assert.Equal(trialEnd.AddDays(1), sub.TermStart);
        Assert.Equal(trialEnd.AddDays(1).AddMonths(3).AddDays(-1), sub.TermEnd);

        // Up front: 3 × 3,000 = 9,000, less 10% = 8,100; VAT 16% = 1,296; total 9,396.
        var term = Assert.Single(await InvoicesAsync(tenantId));
        Assert.Equal(InvoiceKind.Term, term.Kind);
        Assert.Equal(8100m, term.Subtotal); Assert.Equal(1296m, term.Vat); Assert.Equal(9396m, term.Total);
        Assert.Equal(-900m, term.Lines.Single(l => l.Amount < 0).Amount);
        await PayAllAsync(tenantId);

        // Each month: only the 2 extra employees, 2 × 100 = 200 before VAT.
        await RunBillingAsync(sub.CurrentPeriodEnd!.Value.AddDays(1), tenantId);
        var month = (await InvoicesAsync(tenantId)).Single(i => i.Kind == InvoiceKind.Period);
        Assert.Equal(200m, month.Subtotal);
        Assert.DoesNotContain(month.Lines, l => l.Description.Contains("base fee") || l.UnitPrice == 3000m);
        await PayAllAsync(tenantId);

        // Mid-term: no plan change by the customer; a cancellation runs to the end of the paid term.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{B}/billing/plan", new { planCode = "growth" }, PayrollApiFixture.Json)).StatusCode);
        await admin.PostJson($"{B}/billing/cancel", new { reason = "Moving to another provider" });
        sub = await SubscriptionAsync(tenantId);
        await RunBillingAsync(sub.CurrentPeriodEnd!.Value.AddDays(1), tenantId);
        Assert.Equal(SubscriptionStatus.Active, (await SubscriptionAsync(tenantId)).Status);
        await PayAllAsync(tenantId);
        await RunBillingAsync(sub.TermEnd!.Value.AddDays(1), tenantId);
        Assert.Equal(SubscriptionStatus.Cancelled, (await SubscriptionAsync(tenantId)).Status);
        var all = await InvoicesAsync(tenantId);
        Assert.Single(all, i => i.Kind == InvoiceKind.Term); // no renewal after cancelling
        Assert.Equal(3, all.Count(i => i.Kind == InvoiceKind.Period));
    }

    [Fact]
    public async Task Switching_back_to_monthly_takes_effect_when_the_paid_term_ends()
    {
        await EnsureQuarterlyPlanAsync();
        var (admin, _, tenantId) = await SignUpAsync("Back To Monthly", plan: "quarterly");
        await admin.PostJson($"{B}/billing/activate", new { billingName = "Back To Monthly Ltd", billingEmail = "accounts@monthly.example", interval = "Quarterly" });
        await RunBillingAsync((await SubscriptionAsync(tenantId)).TrialEndsOn!.Value.AddDays(1), tenantId);
        var termEnd = (await SubscriptionAsync(tenantId)).TermEnd!.Value;
        await PayAllAsync(tenantId);

        var change = await admin.PostJson($"{B}/billing/interval", new { interval = "Monthly" });
        Assert.Equal(termEnd.AddDays(1).ToString("yyyy-MM-dd"), change["effectiveFrom"].Str());
        Assert.Equal(BillingInterval.Quarterly, (await SubscriptionAsync(tenantId)).Interval); // not yet

        await RunBillingAsync(termEnd.AddDays(1), tenantId);
        var sub = await SubscriptionAsync(tenantId);
        Assert.Equal(BillingInterval.Monthly, sub.Interval);
        Assert.Null(sub.NextInterval);
        Assert.DoesNotContain(await InvoicesAsync(tenantId), i => i.Kind == InvoiceKind.Period); // nobody above the included 5 during the term

        // The first monthly period after the term carries the base fee again, in arrears.
        await RunBillingAsync(sub.CurrentPeriodEnd!.Value.AddDays(1), tenantId);
        var monthly = (await InvoicesAsync(tenantId)).Single(i => i.Kind == InvoiceKind.Period);
        Assert.Equal(3000m, monthly.Subtotal);
        Assert.Single(await InvoicesAsync(tenantId), i => i.Kind == InvoiceKind.Term);
    }
}
