using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Administrators_maintain_the_shared_bank_directory_from_the_console()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var (customer, _, _) = await SignUpAsync("Bank Reader Ltd");
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/banks")).StatusCode);

        // An organisation's own bank stays its own.
        await customer.PostJson($"{B}/organisation/banks", new { code = "9871", name = "Private Sacco" });
        Assert.DoesNotContain((await admin.GetJson($"{P}/banks"))["active"]!.AsArray(), b => b!["code"].Str() == "9871");

        await admin.PostJson($"{P}/banks", new { code = "9876", name = "Shared Test Bank", swiftCode = "stbkkena" });
        var import = await admin.PostJson($"{P}/banks/import-branches", new { csv = "bank_code,branch_code,branch_name\n9876,001,Head Office\n9871,001,Not shared\n" });
        Assert.Equal(1, import["added"]!.GetValue<int>()); // the private bank's code isn't in the shared list
        Assert.Single((await admin.GetJson($"{P}/banks/9876/branches")).AsArray());
        Assert.Contains((await customer.GetJson($"{B}/organisation/banks")).AsArray(), b => b!["code"].Str() == "9876" && b["swiftCode"].Str() == "STBKKENA");

        // Retired banks leave everyone's list but aren't deleted.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/banks/9876/active", new { active = false }, PayrollApiFixture.Json)).StatusCode);
        Assert.DoesNotContain((await customer.GetJson($"{B}/organisation/banks")).AsArray(), b => b!["code"].Str() == "9876");
        Assert.Contains((await admin.GetJson($"{P}/banks"))["retired"]!.AsArray(), b => b!["code"].Str() == "9876");
        await admin.PostJson($"{P}/banks", new { code = "9876", name = "Shared Test Bank" }); // re-adding reinstates it
    }
}
