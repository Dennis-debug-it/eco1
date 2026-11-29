using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Users_and_licences_shows_seat_use_and_sign_in_trouble_as_counts_only()
    {
        var (admin, slug, tenantId) = await SignUpAsync("Seat Count Ltd");
        await admin.PostJson($"{B}/auth/users", new { email = "hr@seat-count.example", displayName = "Hr Person", password = StrongPassword, roles = new[] { Roles.HrAdministrator } }, HttpStatusCode.Created);
        await admin.PostJson($"{B}/auth/users", new { email = "worker@seat-count.example", displayName = "Shop Worker", password = StrongPassword, roles = new[] { Roles.Employee } }, HttpStatusCode.Created);
        await app.CreateClient().PostAsJsonAsync($"{B}/auth/login", new { tenant = slug, email = "hr@seat-count.example", password = "wrong-password-1" });

        var ops = await OperatorAsync(Roles.PlatformOperations);
        var res = await ops.GetAsync($"{P}/users");
        var text = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("seat-count.example", text); // no emails or names of people
        var row = (await res.Json())["organisations"]!.AsArray().First(o => o!["id"].Id() == tenantId)!;
        Assert.Equal(2, row["staffAccounts"]!.GetValue<int>());      // owner + HR
        Assert.Equal(1, row["selfServiceAccounts"]!.GetValue<int>()); // the employee
        Assert.Equal(2, row["staffWithoutAuthenticator"]!.GetValue<int>());
        Assert.Equal(1, row["failedSignIns24h"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"{P}/users")).StatusCode);
    }
}
