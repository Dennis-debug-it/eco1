using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>
/// The escalation paths from the November 2026 audit (AUTHZ-01/02/03, AUTH-01/02): an HR administrator manages the
/// organisation and employee accounts, but can never reach payroll authority, impersonate a colleague, or loosen payroll
/// approval; switching off a second factor ends the sessions that relied on it.
/// </summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class AccessControlTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    private async Task<Guid> UserIdAsync(string email) =>
        await app.WithDbAsync(null, db => db.Users.Where(u => u.Email == email).Select(u => u.Id).FirstAsync());

    private HttpClient With(string token)
    {
        var c = app.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static object UserBody(string[] roles, bool active = true, string name = "Amina Hassan") =>
        new { displayName = name, roles, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>(), isActive = active };

    [Fact]
    public async Task Hr_administrator_cannot_grant_payroll_or_admin_access()
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var me = await UserIdAsync("hr@demo.ecosys");
        var approver = await UserIdAsync("approver@demo.ecosys");

        // Self-promotion (AUTHZ-01), with or without keeping the current roles.
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PutAsJsonAsync($"{B}/auth/users/{me}", UserBody(["HrAdministrator", "Employee", "TenantAdministrator"]))).StatusCode);
        // A new administrator account, or promoting an employee.
        var create = await hr.PostAsJsonAsync($"{B}/auth/users", new { email = "sock.puppet@demo.ecosys", displayName = "Sock Puppet", password = "tana-river-delta-91", roles = new[] { "TenantAdministrator" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        var employee = (await hr.PostJson($"{B}/auth/users", new { email = "new.starter@demo.ecosys", displayName = "New Starter", password = "tana-river-delta-91", roles = new[] { "Employee" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() }, HttpStatusCode.Created))["id"].Id();
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PutAsJsonAsync($"{B}/auth/users/{employee}", UserBody(["Employee", "PayrollApprover"], name: "New Starter"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await hr.PutAsJsonAsync($"{B}/auth/users/{employee}", UserBody(["Employee"], name: "New Starter (Thika)"))).StatusCode);

        // No access to a privileged colleague's credentials (AUTHZ-02, AUTH-02), nor demoting them.
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsJsonAsync($"{B}/auth/users/{approver}/password", new { temporary = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsJsonAsync($"{B}/auth/users/{approver}/mfa/reset", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PutAsJsonAsync($"{B}/auth/users/{approver}", UserBody(["Employee"], name: "Otieno Odhiambo"))).StatusCode);
        Assert.True(await app.WithDbAsync(null, db => db.Users.Where(u => u.Id == approver).Select(u => u.Roles.Contains("PayrollApprover")).FirstAsync()));

        // The permission matrix is for people who assign roles.
        var brian = await app.LoginAsync("brian.mwangi@demo.ecosys");
        Assert.Equal(HttpStatusCode.Forbidden, (await brian.GetAsync($"{B}/auth/roles")).StatusCode);
    }

    [Fact]
    public async Task Operators_never_reach_tenant_payroll_data()
    {
        // A platform administrator account inside a customer's organisation (possible before this control existed).
        const string email = "legacy.operator@demo.ecosys";
        await app.WithDbAsync(await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == "demo").Select(t => (Guid?)t.Id).FirstAsync()), async db =>
        {
            db.Users.Add(new Ecosys.Payroll.Domain.Identity.User { Email = email, DisplayName = "Legacy Operator", PasswordHash = PasswordHasher.Hash(PayrollApiFixture.Password), Roles = ["PlatformAdministrator"] });
            return await db.SaveChangesAsync();
        });
        var op = await app.LoginAsync(email);
        var res = await op.GetAsync($"{B}/employees");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Contains("OPERATOR_CONSOLE_ONLY", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync($"{B}/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync($"{B}/auth/me")).StatusCode);
        Assert.DoesNotContain("salary.read", (await op.GetJson($"{B}/auth/me"))["permissions"]!.AsArray().Select(p => p.Str()));
        // And the role can't be handed out inside a customer's organisation: operators hold no tenant permission, and operator
        // roles are managed only in the operator console.
        var grant = await op.PostAsJsonAsync($"{B}/auth/users", new { email = "another.operator@demo.ecosys", displayName = "Another", password = "tana-river-delta-91", roles = new[] { "PlatformAdministrator" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, grant.StatusCode);
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var byAdmin = await admin.PostAsJsonAsync($"{B}/auth/users", new { email = "another.operator@demo.ecosys", displayName = "Another", password = "tana-river-delta-91", roles = new[] { "PlatformAdministrator" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, byAdmin.StatusCode);
    }

    [Fact]
    public async Task Administrators_cannot_change_their_own_roles()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var me = await UserIdAsync("admin@demo.ecosys");
        var res = await admin.PutAsJsonAsync($"{B}/auth/users/{me}", UserBody(["TenantAdministrator", "PayrollApprover"], name: "Tenant Administrator"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Only_a_tenant_administrator_changes_the_approval_workflow()
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var entity = (await admin.GetJson($"{B}/organisation/legal-entities"))[0]!.AsObject();
        var id = entity["id"].Id();
        JsonObject With(Action<JsonObject> change) { var copy = entity.DeepClone().AsObject(); change(copy["settings"]!.AsObject()); return copy; }

        // HR can still edit the organisation, but not loosen who approves payroll (AUTHZ-03).
        var solo = With(s => { s["allowPreparerToApprove"] = true; s["requireReviewBeforeApproval"] = false; });
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PutAsJsonAsync($"{B}/organisation/legal-entities/{id}", solo)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await hr.PutAsJsonAsync($"{B}/organisation/legal-entities/{id}", entity)).StatusCode);
        Assert.False(await app.WithDbAsync(null, db => db.LegalEntities.Where(e => e.Id == id).Select(e => e.Settings.AllowPreparerToApprove).FirstAsync()));

        // A tenant administrator can, and weakening stands out in the audit trail.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"{B}/organisation/legal-entities/{id}", solo)).StatusCode);
        Assert.True(await app.WithDbAsync(null, db => db.PayrollAuditLogs.AnyAsync(a => a.Action == "payroll.policy.weakened" && a.EntityId == id)));
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"{B}/organisation/legal-entities/{id}", entity)).StatusCode);
    }

    [Fact]
    public async Task Turning_off_two_step_needs_the_password_and_ends_sessions()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        const string email = "two.step@demo.ecosys", password = "lamu-island-dhow-58";
        await admin.PostJson($"{B}/auth/users", new { email, displayName = "Two Step", password, roles = new[] { "Employee" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() }, HttpStatusCode.Created);
        var first = await app.CreateClient().PostAsJsonAsync($"{B}/auth/login", new { tenant = "demo", email, password });
        var c = With((await first.Json())["token"].Str());
        var fresh = (await c.PostJson($"{B}/auth/password", new { currentPassword = password, newPassword = "lamu-island-dhow-59" }))["token"].Str();
        c = With(fresh);

        var secret = (await c.PostJson($"{B}/auth/mfa/setup"))["secret"].Str();
        var mfaToken = (await c.PostJson($"{B}/auth/mfa/enable", new { code = Totp.Code(secret, DateTimeOffset.UtcNow) }))["token"].Str();
        var session = With(mfaToken);

        // A stolen session with a code but without the password can't strip the second factor (AUTH-01).
        Assert.Equal(HttpStatusCode.BadRequest, (await session.PostAsJsonAsync($"{B}/auth/mfa/disable", new { code = Totp.Code(secret, DateTimeOffset.UtcNow), password = "wrong" })).StatusCode);
        var off = await session.PostJson($"{B}/auth/mfa/disable", new { code = Totp.Code(secret, DateTimeOffset.UtcNow), password = "lamu-island-dhow-59" });
        Assert.False(off["user"]!["mfaSatisfied"]!.GetValue<bool>());
        // The token that said "mfa" is dead.
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync($"{B}/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await With(off["token"].Str()).GetAsync($"{B}/auth/me")).StatusCode);
    }
}
