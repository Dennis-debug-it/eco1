using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Operator roles: each sees and changes only its part of the console, and none can reach a tenant's records.</summary>
public partial class SaasTests
{
    [Fact]
    public void Operator_roles_carry_only_platform_permissions_and_need_mfa()
    {
        foreach (var role in Roles.Platform)
        {
            Assert.All(Permissions.ForRoles([role]), p => Assert.StartsWith("platform.", p));
            Assert.Contains(role, Roles.Privileged);
            Assert.DoesNotContain(role, Roles.Tenant);
        }
        Assert.DoesNotContain(Permissions.ForRoles([Roles.TenantAdministrator]), p => p.StartsWith("platform."));
    }

    [Fact]
    public async Task Each_operator_role_sees_and_changes_only_its_part_of_the_console()
    {
        var (_, _, tenantId) = await SignUpAsync("Role Split Ltd");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var finance = await OperatorAsync(Roles.PlatformFinance);

        // Operations: organisations and onboarding, but no money and no pricing.
        var opsMe = await ops.GetJson($"{P}/me");
        Assert.Contains(opsMe["permissions"]!.AsArray(), p => p.Str() == PlatformPermissions.TenantsManage);
        Assert.DoesNotContain(opsMe["permissions"]!.AsArray(), p => p.Str() == PlatformPermissions.BillingRead);
        Assert.Null((await ops.GetJson($"{P}/overview"))["mrrExVat"]);
        var row = (await ops.GetJson($"{P}/tenants")).AsArray().First(t => t!["id"].Id() == tenantId)!;
        Assert.Null(row["balance"]);
        Assert.Empty((await ops.GetJson($"{P}/tenants/{tenantId}"))["invoices"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsJsonAsync($"{P}/tenants/{tenantId}/suspend", new { reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsJsonAsync($"{P}/billing/run", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/operators")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ops.GetAsync($"{P}/plans")).StatusCode); // to choose a plan when onboarding

        // Finance: revenue, invoices and subscriptions, but not account administration or pricing.
        Assert.NotNull((await finance.GetJson($"{P}/overview"))["mrrExVat"]);
        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync($"{P}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/tenants/{tenantId}/access", new { enabled = false, reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/tenants", new { organisationName = "Nope Ltd", slug = "nope-ltd", kraPin = NextPin(), adminEmail = "a@nope.example", adminName = "A B" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/plans", new { code = "nope", name = "Nope", monthlyBaseFee = 1, includedEmployees = 1, pricePerAdditionalEmployee = 1, isPublic = false, isActive = true, sortOrder = 9 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.GetAsync($"{P}/operators")).StatusCode);
        await finance.PostJson($"{P}/tenants/{tenantId}/extend-trial", new { until = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30) });

        // The dashboard follows the same split: renewals for finance, system health for operations, activity for both.
        var financeView = await finance.GetJson($"{P}/overview");
        Assert.NotNull(financeView["renewalsDue"]);
        Assert.Null(financeView["health"]);
        Assert.True(financeView["users"]!["total"]!.GetValue<int>() >= 1);
        Assert.Contains(financeView["recentActivity"]!.AsArray(), r => r!["action"].Str() == "billing.trial.extended" && r["tenantId"].Id() == tenantId);
        var opsView = await ops.GetJson($"{P}/overview");
        Assert.Null(opsView["renewalsDue"]);
        Assert.Null(opsView["attention"]!["overdueInvoices"]);
        Assert.Equal("ok", opsView["health"]!["database"].Str());
        Assert.Contains(opsView["recentSignups"]!.AsArray(), s => s!["id"].Id() == tenantId);
        Assert.DoesNotContain(opsView["recentActivity"]!.AsArray(), r => r!["action"].Str().StartsWith("auth."));

        // An organisation created in the console is recorded as that operator's action.
        var made = await ops.PostJson($"{P}/tenants", new { organisationName = "Ops Made Ltd", slug = $"ops-made-{Guid.NewGuid():N}"[..20], kraPin = NextPin(), adminEmail = "boss@ops-made.example", adminName = "Boss Person" });
        var opsName = (await ops.GetJson($"{P}/me"))["userName"].Str();
        Assert.Contains((await ops.GetJson($"{P}/overview"))["recentActivity"]!.AsArray(),
            r => r!["action"].Str() == "tenant.provisioned" && r["tenantId"].Id() == made["tenantId"].Id() && r["actorName"].Str() == opsName);

        // No operator role holds a tenant permission, not even in the operator's own organisation.
        var admin = await OperatorAsync();
        foreach (var c in new[] { ops, finance, admin })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync($"{B}/employees")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync($"{B}/auth/users")).StatusCode);
        }
    }

    [Fact]
    public async Task An_operator_role_outside_the_platform_organisation_grants_nothing()
    {
        var (tenantAdmin, _, tenantId) = await SignUpAsync("Smuggled Role Ltd");
        // Tenant administrators can't hand out operator roles...
        Assert.Equal(HttpStatusCode.Forbidden, (await tenantAdmin.PostAsJsonAsync($"{B}/auth/users", new { email = "x@smuggled.example", displayName = "X Y", password = StrongPassword, roles = new[] { Roles.PlatformFinance } }, PayrollApiFixture.Json)).StatusCode);
        // ...and a role planted in a customer organisation's data doesn't open the console.
        var email = "planted@smuggled-role-ltd.example";
        await app.WithDbAsync(tenantId, async db =>
        {
            db.Users.Add(new User { TenantId = tenantId, Email = email, DisplayName = "Planted", PasswordHash = PasswordHasher.Hash(StrongPassword), Roles = [Roles.PlatformAdministrator] });
            return await db.SaveChangesAsync();
        });
        var slug = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Slug).FirstAsync());
        var planted = await LoginAsync(slug, email, StrongPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await planted.GetAsync($"{P}/tenants")).StatusCode);
    }

    [Fact]
    public async Task Platform_administrators_manage_operator_accounts()
    {
        var admin = await OperatorAsync();
        var adminId = (await admin.GetJson($"{P}/me"))["userId"].Id();

        // Invite: an emailed link to choose a password. No password is ever returned, so the inviter never knows it.
        var email = $"new{Guid.NewGuid():N}"[..11] + "@operator.example";
        var invited = await admin.PostJson($"{P}/operators", new { email, name = "New Finance", roles = new[] { Roles.PlatformFinance } });
        Assert.Equal(PlatformAdminProvisioner.PlatformSlug, invited["signInCode"].Str());
        Assert.Null(invited["temporaryPassword"]);
        var id = invited["operatorId"].Id();
        Assert.Equal("Pending", (await admin.GetJson($"{P}/operators")).AsArray().First(o => o!["id"].Id() == id)!["invitation"].Str());
        // An expired invitation can be sent again, replacing the first link.
        await app.WithDbAsync(null, async db => { var u = await db.Users.FirstAsync(x => x.Id == id); u.PasswordResetExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); return await db.SaveChangesAsync(); });
        Assert.Equal("Expired", (await admin.GetJson($"{P}/operators")).AsArray().First(o => o!["id"].Id() == id)!["invitation"].Str());
        Assert.Equal(email, (await admin.PostJson($"{P}/operators/{id}/invite"))["emailedTo"].Str());
        await app.AcceptInvitationAsync(id, StrongPassword, "platform.operator.invited");
        var newcomer = await LoginAsync(PlatformAdminProvisioner.PlatformSlug, email, StrongPassword);
        Assert.Equal(HttpStatusCode.OK, (await newcomer.GetAsync($"{P}/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{P}/operators/{id}/invite", new { }, PayrollApiFixture.Json)).StatusCode); // signed in now
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/operators", new { email, name = "Again", roles = new[] { Roles.PlatformFinance } }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/operators", new { email = "t@operator.example", name = "Tenant Role", roles = new[] { Roles.TenantAdministrator } }, PayrollApiFixture.Json)).StatusCode);
        Assert.Contains("platform.operator.invited", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Where(a => a.EntityId == id).Select(a => a.Action).ToListAsync()));

        // Changing roles takes effect at once.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/operators/{id}/roles", new { roles = new[] { Roles.PlatformOperations } }, PayrollApiFixture.Json)).StatusCode);
        var listed = (await admin.GetJson($"{P}/operators")).AsArray().First(o => o!["id"].Id() == id)!;
        Assert.Equal(Roles.PlatformOperations, listed["roles"]!.AsArray().Single().Str());

        // Nobody changes, deactivates or resets their own account here.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/operators/{adminId}/roles", new { roles = new[] { Roles.PlatformFinance } }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/operators/{adminId}/deactivate", new { reason = "x" }, PayrollApiFixture.Json)).StatusCode);

        // Deactivating ends the operator's sessions straight away.
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var financeId = (await finance.GetJson($"{P}/me"))["userId"].Id();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/operators/{financeId}/deactivate", new { reason = "" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/operators/{financeId}/deactivate", new { reason = "Left the company" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await finance.GetAsync($"{P}/invoices")).StatusCode);

        // A password reset emails the operator a link (no password in the response) and ends sessions too.
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var opsId = (await ops.GetJson($"{P}/me"))["userId"].Id();
        var reset = await admin.PostJson($"{P}/operators/{opsId}/password");
        Assert.Null(reset["temporaryPassword"]);
        Assert.False(string.IsNullOrEmpty(await app.EmailedTokenAsync(opsId, "platform.operator.password_reset")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ops.GetAsync($"{P}/tenants")).StatusCode);

        // Tenant user administration can't touch operators.
        var demoAdmin = await app.LoginAsync("admin@demo.ecosys");
        Assert.Equal(HttpStatusCode.NotFound, (await demoAdmin.PostAsJsonAsync($"{B}/auth/users/{id}/password", new { }, PayrollApiFixture.Json)).StatusCode);
    }
}
