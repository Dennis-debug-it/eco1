using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Platform_settings_change_from_the_console_and_empty_means_the_server_default()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/settings")).StatusCode);
        var anon = app.CreateClient();
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/settings", new { trialDays = 0 }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/settings", new { defaultPlan = "enterprise" }, PayrollApiFixture.Json)).StatusCode); // private plan

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/settings", new { signupEnabled = false, trialDays = 30, supportEmail = "help@ecosys.example" }, PayrollApiFixture.Json)).StatusCode);
            Assert.False((await anon.GetJson($"{B}/signup/options"))["enabled"]!.GetValue<bool>());
            var view = await admin.GetJson($"{P}/settings");
            Assert.Equal(30, view["stored"]!["trialDays"]!.GetValue<int>());
            Assert.Equal(14, view["defaults"]!["trialDays"]!.GetValue<int>());
            Assert.Contains("platform.settings.updated", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
        }
        finally
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/settings", new { }, PayrollApiFixture.Json)).StatusCode);
        }
        Assert.True((await anon.GetJson($"{B}/signup/options"))["enabled"]!.GetValue<bool>()); // back to the configuration
    }

    [Fact]
    public async Task Maintenance_mode_pauses_changes_but_not_reading_or_signing_in()
    {
        var (customer, slug, _) = await SignUpAsync("Maintenance Window Ltd");
        var admin = await OperatorAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/maintenance", new { on = true, message = "" }, PayrollApiFixture.Json)).StatusCode);
        try
        {
            await admin.PostJson($"{P}/maintenance", new { on = true, message = "Database upgrade until 22:00 EAT." });
            var refused = await AddEmployeeAsync(customer, "MW1");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("MAINTENANCE", await Code(refused));
            Assert.Contains("22:00", await refused.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync($"{B}/employees")).StatusCode);
            Assert.Equal("Database upgrade until 22:00 EAT.", (await customer.GetJson($"{B}/billing/status"))["maintenance"]!["message"].Str());
            await LoginAsync(slug, "owner@maintenance-window-ltd.example", StrongPassword); // signing in still works
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{P}/tenants")).StatusCode); // the console is unaffected
        }
        finally
        {
            await admin.PostJson($"{P}/maintenance", new { on = false });
        }
        Assert.Equal(HttpStatusCode.Created, (await AddEmployeeAsync(customer, "MW1")).StatusCode);
        Assert.Null((await customer.GetJson($"{B}/billing/status"))["maintenance"]);
    }
}
