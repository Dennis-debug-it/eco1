using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Per-organisation feature and limit overrides, set by the operator over the plan.</summary>
public partial class SaasTests
{
    [Fact]
    public async Task Operators_switch_single_features_on_or_off_for_one_organisation()
    {
        var (admin, _, tenantId) = await SignUpAsync("Pilot Starter Ltd", plan: "starter");
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var feature = $"{P}/tenants/{tenantId}/features/{PlanFeatures.Recruitment}";
        Assert.Equal("FEATURE_NOT_IN_PLAN", await Code(await admin.GetAsync($"{B}/recruitment/requisitions")));

        // Commercial decisions need billing rights, a reason and a date that hasn't passed.
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PutAsJsonAsync(feature, new { enabled = true, reason = "Pilot" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync(feature, new { enabled = true, reason = "" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync(feature, new { enabled = true, reason = "Pilot", expiresOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2) }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync($"{P}/tenants/{tenantId}/features/hr_suite", new { enabled = true, reason = "Old code" }, PayrollApiFixture.Json)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await finance.PutAsJsonAsync(feature, new { enabled = true, reason = "Three-month recruitment pilot", expiresOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(90) }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{B}/recruitment/requisitions")).StatusCode);
        Assert.Equal("FEATURE_NOT_IN_PLAN", await Code(await admin.GetAsync($"{B}/learning/courses"))); // only that feature
        Assert.Contains(PlanFeatures.Recruitment, (await admin.GetJson($"{B}/billing/status"))["features"]!.AsArray().Select(f => f.Str()));

        var ent = await ops.GetJson($"{P}/tenants/{tenantId}/entitlements"); // anyone who can see the organisation can read them
        var row = ent["features"]!.AsArray().First(f => f!["feature"].Str() == PlanFeatures.Recruitment)!;
        Assert.False(row["inPlan"]!.GetValue<bool>());
        Assert.True(row["effective"]!.GetValue<bool>());

        // Removing the override puts the plan back in charge.
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PutAsJsonAsync(feature, new { enabled = (bool?)null }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal("FEATURE_NOT_IN_PLAN", await Code(await admin.GetAsync($"{B}/recruitment/requisitions")));
        Assert.Contains("billing.feature.override_set", await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));

        // A feature can be withdrawn from a plan that includes it.
        var (growthAdmin, _, growthId) = await SignUpAsync("Withdrawn Learning Ltd");
        Assert.Equal(HttpStatusCode.OK, (await growthAdmin.GetAsync($"{B}/learning/courses")).StatusCode);
        await finance.PutAsJsonAsync($"{P}/tenants/{growthId}/features/{PlanFeatures.Learning}", new { enabled = false, reason = "Module not in their contract" }, PayrollApiFixture.Json);
        Assert.Equal("FEATURE_NOT_IN_PLAN", await Code(await growthAdmin.GetAsync($"{B}/learning/courses")));
        Assert.Equal(HttpStatusCode.OK, (await growthAdmin.GetAsync($"{B}/recruitment/requisitions")).StatusCode);
    }

    [Fact]
    public async Task Staff_accounts_are_limited_but_self_service_accounts_never_are()
    {
        var (admin, _, tenantId) = await SignUpAsync("Seat Limit Ltd");
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var limits = $"{P}/tenants/{tenantId}/limits";
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync(limits, new { maxUsers = 1, reason = "" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PutAsJsonAsync(limits, new { maxUsers = 1, reason = "Single-seat agreement" }, PayrollApiFixture.Json)).StatusCode);

        async Task<HttpResponseMessage> AddUser(string email, string role) => await admin.PostAsJsonAsync($"{B}/auth/users",
            new { email, displayName = "Some One", password = role == Roles.Employee ? StrongPassword : null, roles = new[] { role } }, PayrollApiFixture.Json);
        var refused = await AddUser("hr@seat-limit.example", Roles.HrAdministrator);
        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal("PLAN_LIMIT", await Code(refused));
        Assert.Equal(HttpStatusCode.Created, (await AddUser("staff@seat-limit.example", Roles.Employee)).StatusCode); // self-service is free

        var users = (await finance.GetJson($"{P}/tenants/{tenantId}/entitlements"))["limits"]!.AsArray().First(l => l!["key"].Str() == "users")!;
        Assert.Equal(1, users["effective"]!.GetValue<int>());
        Assert.Equal(1, users["used"]!.GetValue<int>());

        // Back to the plan's limits.
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PutAsJsonAsync(limits, new { }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await AddUser("hr@seat-limit.example", Roles.HrAdministrator)).StatusCode);
    }
}
