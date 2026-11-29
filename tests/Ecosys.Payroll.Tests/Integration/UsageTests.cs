using System.Net;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Usage_is_metered_daily_per_organisation()
    {
        var (admin, _, tenantId) = await SignUpAsync("Metered Usage Ltd");
        await AddEmployeeAsync(admin, "U1");
        await AddEmployeeAsync(admin, "U2");
        var meter = app.Services.GetRequiredService<ApiCallMeter>();
        for (var i = 0; i < 3; i++) meter.Count(tenantId); // three public-API calls

        var ops = await OperatorAsync(Roles.PlatformOperations);
        await ops.PostJson($"{P}/usage/refresh");
        await ops.PostJson($"{P}/usage/refresh"); // same day again: replaced, not doubled; the API count is kept
        var row = (await ops.GetJson($"{P}/usage?days=30"))["organisations"]!.AsArray().First(o => o!["tenantId"].Id() == tenantId)!;
        Assert.Equal(2, row["employees"]!.GetValue<int>());
        Assert.Equal(1, row["staffUsers"]!.GetValue<int>());
        Assert.Equal(3, row["apiCalls"]!.GetValue<long>());
        Assert.Single((await ops.GetJson($"{P}/tenants/{tenantId}/usage")).AsArray());

        var finance = await OperatorAsync(Roles.PlatformFinance);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsync($"{P}/usage/refresh", null)).StatusCode);
    }
}
