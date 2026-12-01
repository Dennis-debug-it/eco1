using System.Net;
using System.Net.Http.Headers;
using Ecosys.Payroll.Domain.Employees;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Staff accounts (administrators, payroll, HR) using My workspace through their own employee record.</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class EmployeeLinkTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    private async Task<(Guid Admin, Guid AdminEmployee, Guid Ceo)> SeedAsync(string slug)
    {
        return await app.WithDbAsync(null, async db =>
        {
            var t = new Tenant { Name = $"Link {slug}", Slug = slug };
            var le = new LegalEntity { TenantId = t.Id, Name = $"Link {slug} Ltd", RegistrationNumber = $"PVT-{slug}", TaxPin = "P012345678Z" };
            var g = new PayrollGroup { TenantId = t.Id, LegalEntityId = le.Id, Code = "MTH", Name = "Monthly" };
            Employee Emp(string no, string first, string email) => new() { TenantId = t.Id, LegalEntityId = le.Id, EmployeeNumber = no, FirstName = first, LastName = "Test", Email = email, HireDate = new DateOnly(2020, 1, 1), PayrollGroupId = g.Id };
            var mine = Emp("L001", "Owner", $"Owner@{slug}.test");
            var ceo = Emp("L002", "Chief", $"ceo@{slug}.test");
            var hr = Emp("L003", "Helen", $"hr@{slug}.test");
            db.AddRange(t, le, g, mine, ceo, hr);
            var admin = new User { TenantId = t.Id, Email = $"owner@{slug}.test", DisplayName = "Owner", PasswordHash = PasswordHasher.Hash(PayrollApiFixture.Password), Roles = [Roles.TenantAdministrator] };
            db.Users.Add(admin);
            db.Users.Add(new User { TenantId = t.Id, Email = $"hr@{slug}.test", DisplayName = "Helen", PasswordHash = PasswordHasher.Hash(PayrollApiFixture.Password), Roles = [Roles.HrAdministrator] });
            await db.SaveChangesAsync();
            return (admin.Id, mine.Id, ceo.Id);
        });
    }

    [Fact]
    public async Task An_administrator_links_their_own_record_by_email_and_can_then_use_self_service()
    {
        var (adminId, adminEmployee, _) = await SeedAsync("link-own");
        var admin = await app.LoginAsync("owner@link-own.test", "link-own");
        Assert.Null((await admin.GetJson($"{B}/hr/me"))["employeeId"]);

        var candidate = await admin.GetJson($"{B}/auth/link-employee");
        Assert.True(candidate["canLink"]!.GetValue<bool>());
        Assert.Equal("L001", candidate["employee"]!["employeeNumber"].Str()); // matched case-insensitively, never the CEO's

        var linked = await admin.PostJson($"{B}/auth/link-employee");
        Assert.Equal(adminEmployee, linked["user"]!["employeeId"].Id());
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", linked["token"].Str());
        Assert.Equal(adminEmployee, (await admin.GetJson($"{B}/hr/me"))["employeeId"].Id()); // the new token carries the link

        Assert.False((await admin.GetJson($"{B}/auth/link-employee"))["canLink"]!.GetValue<bool>());
        await admin.PostJson($"{B}/auth/link-employee", expected: HttpStatusCode.BadRequest);
        Assert.True(await app.WithDbAsync(null, db => db.PayrollAuditLogs.AnyAsync(a => a.Action == "user.employee.linked" && a.EntityId == adminId)));
    }

    [Fact]
    public async Task Without_salary_read_or_a_matching_email_nothing_is_linked_and_an_employee_has_one_account()
    {
        var (_, adminEmployee, ceo) = await SeedAsync("link-rules");
        // HR administrators don't see pay, and self-service would show it: a tenant administrator links them.
        var hr = await app.LoginAsync("hr@link-rules.test", "link-rules");
        Assert.False((await hr.GetJson($"{B}/auth/link-employee"))["canLink"]!.GetValue<bool>());
        await hr.PostJson($"{B}/auth/link-employee", expected: HttpStatusCode.BadRequest);

        var admin = await app.LoginAsync("owner@link-rules.test", "link-rules");
        await admin.PostJson($"{B}/auth/link-employee");
        // The administrator's record can't be given to a second account.
        var users = (await admin.GetJson($"{B}/auth/users")).AsArray();
        var helen = users.First(u => u!["email"].Str() == "hr@link-rules.test")!;
        Assert.Contains("L001", users.First(u => u!["email"].Str() == "owner@link-rules.test")!["employee"].Str());
        await admin.PutJson($"{B}/auth/users/{helen["id"].Id()}", new { displayName = "Helen", roles = new[] { Roles.HrAdministrator }, employeeId = adminEmployee, isActive = true }, HttpStatusCode.Conflict);
        await admin.PostJson($"{B}/auth/users", new { email = "second@link-rules.test", displayName = "Second", password = "Correct-Horse-9-Battery", roles = new[] { Roles.Employee }, employeeId = adminEmployee }, HttpStatusCode.Conflict);
        Assert.NotEqual(adminEmployee, ceo);
    }
}
