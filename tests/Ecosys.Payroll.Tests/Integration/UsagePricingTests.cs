using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Payroll;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    private static object MeteredPlan(object? usagePrices) => new
    {
        code = "usage-priced", name = "Usage priced", monthlyBaseFee = 2_000m, includedEmployees = 10, pricePerAdditionalEmployee = 100m, maxEmployees = (int?)null, maxLegalEntities = (int?)null,
        features = Array.Empty<string>(), isPublic = false, isActive = true, sortOrder = 20, usagePrices,
    };

    [Fact]
    public async Task Plans_can_charge_for_usage_above_an_allowance()
    {
        var ops = await OperatorAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync($"{P}/plans", MeteredPlan(new[] { new { meter = "faxes", included = 0, unitSize = 1, pricePerUnit = 1 } }), PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync($"{P}/plans", MeteredPlan(new[] { new { meter = "sms", included = 0, unitSize = 0, pricePerUnit = 1 } }), PayrollApiFixture.Json)).StatusCode);
        var plan = await ops.PostJson($"{P}/plans", MeteredPlan(new[]
        {
            new { meter = UsageMeters.ApiCalls, included = 1_000m, unitSize = 100m, pricePerUnit = 5m },
            new { meter = UsageMeters.Sms, included = 2m, unitSize = 1m, pricePerUnit = 3m },
        }));
        // Editing the plan without sending usage prices keeps them.
        var kept = await ops.PutAsJsonAsync($"{P}/plans/{plan["id"].Id()}", MeteredPlan(null), PayrollApiFixture.Json);
        Assert.Equal(2, (await kept.Json())["usagePrices"]!.AsArray().Count);

        var (admin, _, tenantId) = await SignUpAsync("Metered Customer Ltd");
        await ops.PostJson($"{P}/tenants/{tenantId}/plan", new { planCode = "usage-priced" });
        await ConvertToPaidAsync(admin, tenantId);
        var sub = await SubscriptionAsync(tenantId);
        var day = sub.CurrentPeriodStart!.Value;
        var noon = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), BusinessClock.Zone.GetUtcOffset(day.ToDateTime(new TimeOnly(12, 0))));
        await app.WithDbAsync(tenantId, async db =>
        {
            db.ApiCallCounts.Add(new ApiCallCount { TenantId = tenantId, Day = day, Calls = 1_250 });
            NotificationMessage Sms(string template) => new()
            {
                TenantId = tenantId, Channel = NotificationChannel.Sms, Recipient = "+254700000001", Template = template, Subject = "s", Body = "b",
                Status = NotificationStatus.Sent, SentAt = noon, NextAttemptAt = noon,
            };
            for (var i = 0; i < 4; i++) db.NotificationMessages.Add(Sms("payslip.issued"));
            for (var i = 0; i < 3; i++) db.NotificationMessages.Add(Sms("billing.invoice")); // ours: never charged
            return await db.SaveChangesAsync();
        });

        // The billing page shows usage so far against each allowance.
        var estimate = (await admin.GetJson($"{B}/billing"))["estimate"]!;
        var usage = estimate["usage"]!.AsArray();
        Assert.Equal(1_250m, usage.Single(u => u!["meter"].Str() == UsageMeters.ApiCalls)!["used"].Dec());
        Assert.Equal(4m, usage.Single(u => u!["meter"].Str() == UsageMeters.Sms)!["used"].Dec());

        await RunBillingAsync(sub.CurrentPeriodEnd!.Value.AddDays(1), tenantId);
        var inv = await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().SingleAsync(i => i.PeriodStart == day));
        var api = inv.Lines.Single(l => l.Description.StartsWith("Public API calls"));
        Assert.Equal((3m, 15m), (api.Quantity, api.Amount)); // 250 above, in blocks of 100
        var sms = inv.Lines.Single(l => l.Description.StartsWith("SMS"));
        Assert.Equal((2m, 6m), (sms.Quantity, sms.Amount));
        Assert.Equal(2_021m, inv.Subtotal);
    }
}
