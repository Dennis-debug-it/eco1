using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>The operator's commercial tools: cancelling, payment terms and receipts.</summary>
public partial class SaasTests
{
    /// <summary>The customer confirms billing details and the trial runs out, so a paid period starts.</summary>
    private async Task ConvertToPaidAsync(HttpClient admin, Guid tenantId)
    {
        await admin.PostJson($"{B}/billing/activate", new { billingName = "Accounts Dept", billingEmail = "accounts@paid.example" });
        await RunBillingAsync((await SubscriptionAsync(tenantId)).TrialEndsOn!.Value.AddDays(1), tenantId);
        Assert.Equal(SubscriptionStatus.Active, (await SubscriptionAsync(tenantId)).Status);
    }

    [Fact]
    public async Task Operators_cancel_a_trial_at_once_and_a_paid_subscription_at_period_end()
    {
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var (_, _, trialId) = await SignUpAsync("Cancel Trial Ltd");
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsJsonAsync($"{P}/tenants/{trialId}/cancel", new { reason = "x" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostAsJsonAsync($"{P}/tenants/{trialId}/cancel", new { reason = "" }, PayrollApiFixture.Json)).StatusCode);
        await finance.PostJson($"{P}/tenants/{trialId}/cancel", new { reason = "Chose another vendor" });
        Assert.Equal(SubscriptionStatus.Cancelled, (await SubscriptionAsync(trialId)).Status);

        var (admin, _, paidId) = await SignUpAsync("Cancel Paid Ltd");
        await ConvertToPaidAsync(admin, paidId);
        await finance.PostJson($"{P}/tenants/{paidId}/cancel", new { reason = "Closing the Kenyan office", immediately = false });
        var sub = await SubscriptionAsync(paidId);
        Assert.Equal(SubscriptionStatus.Active, sub.Status); // runs to the end of what they've paid for
        Assert.True(sub.CancelAtPeriodEnd);
        Assert.Equal(HttpStatusCode.Created, (await AddEmployeeAsync(admin, "CP1")).StatusCode);

        await finance.PostJson($"{P}/tenants/{paidId}/cancel", new { reason = "Asked to stop now", immediately = true });
        Assert.Equal(SubscriptionStatus.Cancelled, (await SubscriptionAsync(paidId)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsJsonAsync($"{P}/tenants/{paidId}/cancel", new { reason = "Again" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Contains("billing.subscription.cancel_scheduled", await app.WithDbAsync(paidId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public async Task Agreed_payment_terms_change_when_an_overdue_account_turns_read_only_and_payments_get_receipts()
    {
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var (admin, _, tenantId) = await SignUpAsync("Grace Terms Ltd");
        await ConvertToPaidAsync(admin, tenantId);
        var periodEnd = (await SubscriptionAsync(tenantId)).CurrentPeriodEnd!.Value;
        await RunBillingAsync(periodEnd.AddDays(1), tenantId);
        var invoice = await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.FirstAsync());

        // With the platform's grace period the account is only past due the day after the due date...
        await RunBillingAsync(invoice.DueOn.AddDays(1), tenantId);
        Assert.Equal(SubscriptionStatus.PastDue, (await SubscriptionAsync(tenantId)).Status);
        // ...with no grace agreed, it turns read-only straight away.
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync($"{P}/tenants/{tenantId}/grace", new { days = 0, reason = "" }, PayrollApiFixture.Json)).StatusCode);
        await finance.PutJson($"{P}/tenants/{tenantId}/grace", new { days = 0, reason = "Repeated late payment" });
        await RunBillingAsync(invoice.DueOn.AddDays(1), tenantId);
        Assert.Equal(SubscriptionStatus.Suspended, (await SubscriptionAsync(tenantId)).Status);
        var row = (await finance.GetJson($"{P}/subscriptions")).AsArray().First(s => s!["tenantId"].Id() == tenantId)!;
        Assert.True(row["customGrace"]!.GetValue<bool>());
        Assert.Equal(0, row["graceDays"]!.GetValue<int>());

        // A recorded payment has a receipt for the operator and for the customer, and for nobody else.
        await finance.PostJson($"{P}/invoices/{invoice.Id}/payments", new { amount = invoice.Total, method = "MPesa", reference = "QWE123RTY", receivedAt = DateTimeOffset.UtcNow });
        var paymentId = await app.WithDbAsync(tenantId, db => db.SubscriptionPayments.Select(p => p.Id).FirstAsync());
        var receipt = await finance.GetAsync($"{P}/payments/{paymentId}/receipt");
        Assert.Equal("application/pdf", receipt.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{B}/billing/payments/{paymentId}/receipt")).StatusCode);
        var (other, _, _) = await SignUpAsync("Nosy Neighbour Ltd");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{B}/billing/payments/{paymentId}/receipt")).StatusCode);
    }
}
