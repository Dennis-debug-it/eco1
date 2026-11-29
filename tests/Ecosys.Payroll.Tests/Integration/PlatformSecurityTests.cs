using System.Net;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Platform_administrators_see_and_export_what_operators_did_everywhere()
    {
        var (_, _, tenantId) = await SignUpAsync("Audited Customer Ltd");
        var finance = await OperatorAsync(Roles.PlatformFinance);
        await finance.PostJson($"{P}/tenants/{tenantId}/extend-trial", new { until = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(40) });
        var admin = await OperatorAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.GetAsync($"{P}/audit")).StatusCode);

        var rows = (await admin.GetJson($"{P}/audit?tenantId={tenantId}")).AsArray();
        var row = Assert.Single(rows, r => r!["action"].Str() == "billing.trial.extended");
        Assert.Equal("Audited Customer Ltd", row!["organisation"].Str());
        Assert.DoesNotContain(rows, r => r!["action"].Str().StartsWith("auth.")); // sign-ins live on the security view

        var csv = await admin.GetAsync($"{P}/audit?tenantId={tenantId}&format=csv");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        Assert.Contains("billing.trial.extended", await csv.Content.ReadAsStringAsync());
        Assert.Contains("platform.audit.exported", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));

        var security = await admin.GetJson($"{P}/security");
        Assert.Contains(security["operatorSignIns"]!.AsArray(), s => s!["action"].Str() == "auth.login");
        Assert.True(security["operators"]!["active"]!.GetValue<int>() >= 2);
    }
}
