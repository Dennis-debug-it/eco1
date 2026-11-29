using Ecosys.Payroll.Domain.Identity;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Analytics_show_counts_to_operations_and_revenue_only_to_finance()
    {
        var (_, _, inv) = await OwingAsync("Analytics Customer Ltd");

        var finance = await (await OperatorAsync(Roles.PlatformFinance)).GetJson($"{P}/analytics?months=6");
        Assert.True(finance["money"]!.GetValue<bool>());
        Assert.Equal(6, finance["series"]!.AsArray().Count);
        Assert.True(finance["series"]!.AsArray()[^1]!["mrr"].Dec() > 0);
        var me = finance["customers"]!.AsArray().First(c => c!["name"].Str() == "Analytics Customer Ltd")!;
        Assert.Equal(inv.Subtotal, me["lifetime"].Dec());

        var ops = await (await OperatorAsync(Roles.PlatformOperations)).GetJson($"{P}/analytics?months=6");
        Assert.False(ops["money"]!.GetValue<bool>());
        Assert.True(ops["series"]!.AsArray()[^1]!["paying"]!.GetValue<int>() > 0);
        Assert.Null(ops["series"]!.AsArray()[^1]!["mrr"]);
        Assert.Null(ops["customers"]);
        Assert.Null(ops["arpa"]);
        Assert.DoesNotContain("Analytics Customer Ltd", ops.ToJsonString()); // no revenue table, so no names either
    }
}
