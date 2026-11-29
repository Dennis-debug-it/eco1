using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Ecosys support working inside a customer's account: approved, limited, time-boxed and recorded.</summary>
public partial class SaasTests
{
    private HttpClient WithToken(string token)
    {
        var c = app.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [Fact]
    public async Task Support_access_needs_the_organisations_approval_and_stays_inside_its_limits()
    {
        var (owner, _, tenantId) = await SignUpAsync("Needs Help Ltd");
        await AddEmployeeAsync(owner, "H1");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var url = $"{P}/tenants/{tenantId}/support-access";
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync(url, new { reason = "help", scope = "ReadOnly", includesPay = false, minutes = 60 }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsJsonAsync(url, new { reason = "Customer can't find the leave report", scope = "ReadOnly", includesPay = false, minutes = 60, breakGlass = true }, PayrollApiFixture.Json)).StatusCode);

        var grant = await ops.PostJson(url, new { reason = "Customer can't find the leave report", scope = "ReadOnly", includesPay = false, minutes = 60 });
        var grantId = grant["id"].Id();
        Assert.Equal("Requested", grant["status"].Str());
        Assert.Contains(await app.WithDbAsync(tenantId, db => db.NotificationMessages.Select(m => m.Template).ToListAsync()), t => t == "support.access.requested");
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsync($"{P}/support-access/{grantId}/session", null)).StatusCode); // not approved yet

        // The organisation decides.
        Assert.Single((await owner.GetJson($"{B}/support-access")).AsArray());
        await owner.PostJson($"{B}/support-access/{grantId}/approve", new { note = "Go ahead" });
        var token = (await ops.PostJson($"{P}/support-access/{grantId}/session"))["token"].Str();
        var support = WithToken(token);

        var me = await support.GetJson($"{B}/auth/me");
        Assert.Equal("ReadOnly", me["support"]!["scope"].Str());
        Assert.Contains("Ecosys support", me["displayName"].Str());
        Assert.Equal(HttpStatusCode.OK, (await support.GetAsync($"{B}/employees")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await support.GetAsync($"{B}/runs")).StatusCode);        // no pay figures
        var dashboard = await support.GetJson($"{B}/dashboard");                                       // headcounts, but no pay
        Assert.False(dashboard["payVisible"]!.GetValue<bool>());
        Assert.Equal(0m, dashboard["currentGross"].Dec());
        Assert.Equal("SUPPORT_ACCESS_READ_ONLY", await Code(await AddEmployeeAsync(support, "H2")));     // read-only
        Assert.Equal("SUPPORT_ACCESS_LIMIT", await Code(await support.GetAsync($"{B}/auth/users")));    // never accounts
        Assert.Equal("SUPPORT_ACCESS_LIMIT", await Code(await support.GetAsync($"{B}/billing")));       // never billing
        Assert.Equal(HttpStatusCode.Forbidden, (await support.GetAsync($"{P}/tenants")).StatusCode);    // not the console either

        // Every request is in the organisation's audit log, under the operator's name.
        var log = await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Where(a => a.Action == "support.request").ToListAsync());
        Assert.Contains(log, a => a.Details!.Contains("/api/payroll/employees") && a.ActorName!.StartsWith("Ecosys support"));
        Assert.Contains("support.session.started", await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));

        // Ending it stops the session at once.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{B}/support-access/{grantId}/end", null)).StatusCode);
        var ended = await support.GetAsync($"{B}/employees");
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Equal("SUPPORT_ACCESS_ENDED", await Code(ended));
    }

    [Fact]
    public async Task Emergency_access_opens_at_once_tells_the_organisation_and_never_approves_payroll()
    {
        var (owner, _, tenantId) = await SignUpAsync("Locked Payroll Ltd");
        var admin = await OperatorAsync();
        var grant = await admin.PostJson($"{P}/tenants/{tenantId}/support-access",
            new { reason = "Payroll due today and their only administrator is locked out", scope = "ReadWrite", includesPay = true, minutes = 30, breakGlass = true });
        Assert.Equal("Approved", grant["status"].Str());
        Assert.Contains(await app.WithDbAsync(tenantId, db => db.NotificationMessages.Select(m => m.Template).ToListAsync()), t => t == "support.access.breakglass");

        var support = WithToken((await admin.PostJson($"{P}/support-access/{grant["id"].Id()}/session"))["token"].Str());
        Assert.Equal(HttpStatusCode.OK, (await support.GetAsync($"{B}/runs")).StatusCode);              // pay figures granted
        Assert.Equal(HttpStatusCode.Created, (await AddEmployeeAsync(support, "E1")).StatusCode);       // changes allowed
        var me = await support.GetJson($"{B}/auth/me");
        Assert.DoesNotContain(me["permissions"]!.AsArray(), p => p.Str() is Permissions.PayrollApprove or Permissions.PaymentsManage or Permissions.PayrollFinalise);

        // Expiry ends it as surely as the organisation does.
        await app.WithDbAsync(tenantId, async db =>
        {
            var g = await db.SupportAccessGrants.FirstAsync();
            g.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            return await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await support.GetAsync($"{B}/employees")).StatusCode);
        Assert.Contains((await owner.GetJson($"{B}/support-access")).AsArray(), g => g!["grant"]!["status"].Str() == "Expired");
    }
}
