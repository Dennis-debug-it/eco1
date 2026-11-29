using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Organisation administration from the operator console.</summary>
public partial class SaasTests
{
    [Fact]
    public async Task Operations_edit_an_organisations_details_within_supported_jurisdictions()
    {
        var (_, _, tenantId) = await SignUpAsync("Renamed Holdings");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PutAsJsonAsync($"{P}/tenants/{tenantId}", new { name = "Renamed Holdings Group", defaultJurisdiction = "ke", defaultCurrency = "kes" }, PayrollApiFixture.Json)).StatusCode);
        var detail = await ops.GetJson($"{P}/tenants/{tenantId}");
        Assert.Equal("Renamed Holdings Group", detail["tenant"]!["name"].Str());
        Assert.Equal("KE", detail["tenant"]!["defaultJurisdiction"].Str());

        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutAsJsonAsync($"{P}/tenants/{tenantId}", new { name = "X Ltd", defaultJurisdiction = "UG", defaultCurrency = "UGX" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutAsJsonAsync($"{P}/tenants/{tenantId}", new { name = "X Ltd", defaultJurisdiction = "KE", defaultCurrency = "USD" }, PayrollApiFixture.Json)).StatusCode);
        var finance = await OperatorAsync(Roles.PlatformFinance);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PutAsJsonAsync($"{P}/tenants/{tenantId}", new { name = "Y Ltd", defaultJurisdiction = "KE", defaultCurrency = "KES" }, PayrollApiFixture.Json)).StatusCode);
        // The platform's own organisation isn't a customer.
        var platformId = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == "platform").Select(t => t.Id).FirstAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await ops.PutAsJsonAsync($"{P}/tenants/{platformId}", new { name = "Mine", defaultJurisdiction = "KE", defaultCurrency = "KES" }, PayrollApiFixture.Json)).StatusCode);

        Assert.Contains("tenant.updated", await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
        Assert.Contains((await ops.GetJson($"{P}/tenants/{tenantId}"))["onboarding"]!.AsArray(), s => s!["key"].Str() == "admin_verified" && s["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task An_operator_adds_an_administrator_without_ever_seeing_a_password()
    {
        var (_, slug, tenantId) = await SignUpAsync("Locked Out Ltd");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var url = $"{P}/tenants/{tenantId}/administrators";
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync(url, new { email = "new.admin@locked-out.example", name = "New Admin", reason = "" }, PayrollApiFixture.Json)).StatusCode);

        var added = await ops.PostJson(url, new { email = "New.Admin@locked-out.example", name = "New Admin", reason = "Only admin left; director confirmed by phone" });
        Assert.True(added["invited"]!.GetValue<bool>());
        Assert.DoesNotContain("password", added.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        // The new administrator gets a link; the existing one is told.
        var mail = await app.WithDbAsync(tenantId, db => db.NotificationMessages.Where(m => m.Template.StartsWith("tenant.admin.added")).ToListAsync());
        var invite = Assert.Single(mail, m => m.Recipient == "new.admin@locked-out.example");
        Assert.Contains(mail, m => m.Recipient == "owner@locked-out-ltd.example" && m.Template == "tenant.admin.added.notice" && m.Body.Contains("director confirmed by phone"));

        var token = TokenRx().Match(invite.Body).Groups[1].Value;
        await app.CreateClient().PostJson($"{B}/auth/password/reset", new { token, newPassword = StrongPassword });
        var newAdmin = await LoginAsync(slug, "new.admin@locked-out.example", StrongPassword);
        Assert.Contains(Roles.TenantAdministrator, (await newAdmin.GetJson($"{B}/auth/me"))["roles"]!.AsArray().Select(r => r.Str()));

        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync(url, new { email = "new.admin@locked-out.example", name = "Again", reason = "x" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Contains("tenant.admin.added", await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public async Task Archiving_closes_an_organisation_without_deleting_it()
    {
        var (owner, _, tenantId) = await SignUpAsync("Closing Down Ltd");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var admin = await OperatorAsync();
        var archive = $"{P}/tenants/{tenantId}/archive";

        // A live trial must be ended first.
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsJsonAsync(archive, new { reason = "Never started" }, PayrollApiFixture.Json)).StatusCode);
        await admin.PostJson($"{P}/tenants/{tenantId}/suspend", new { reason = "Customer asked to close" });
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync(archive, new { reason = "Never started" }, PayrollApiFixture.Json)).StatusCode);

        Assert.Equal(SubscriptionStatus.Cancelled, (await SubscriptionAsync(tenantId)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync($"{B}/employees")).StatusCode); // signed out at once
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().PostAsJsonAsync($"{B}/auth/login", new { tenant = "closing-down-ltd", email = "owner@closing-down-ltd.example", password = StrongPassword })).StatusCode);
        Assert.DoesNotContain((await ops.GetJson($"{P}/tenants")).AsArray(), t => t!["id"].Id() == tenantId);
        Assert.Contains((await ops.GetJson($"{P}/tenants?status=Archived")).AsArray(), t => t!["id"].Id() == tenantId && t["status"].Str() == "Archived");
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsJsonAsync($"{P}/tenants/{tenantId}/access", new { enabled = true }, PayrollApiFixture.Json)).StatusCode);
        Assert.True(await app.WithDbAsync(tenantId, db => db.Users.AnyAsync())); // nothing deleted

        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync($"{P}/tenants/{tenantId}/restore", new { }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().PostAsJsonAsync($"{B}/auth/login", new { tenant = "closing-down-ltd", email = "owner@closing-down-ltd.example", password = StrongPassword })).StatusCode);
        var actions = await app.WithDbAsync(tenantId, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync());
        Assert.Contains("tenant.archived", actions); Assert.Contains("tenant.restored", actions);
    }
}
