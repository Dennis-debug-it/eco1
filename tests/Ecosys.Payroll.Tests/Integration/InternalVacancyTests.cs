using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Compensation;
using Ecosys.Payroll.Domain.Employees;
using Ecosys.Payroll.Domain.Hr;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>The internal vacancies board: who sees a job, who may apply, applying with the employee record, and internal moves.</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class InternalVacancyTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";
    private const string Careers = $"{B}/public/careers/demo";
    private static readonly DateOnly Today = BusinessClock.Today();

    /// <summary>An approved, posted job in the given (else the first) legal entity, with a salary range.</summary>
    private async Task<Guid> PostedAsync(string title, object audience, Guid? legalEntityId = null)
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var le = legalEntityId ?? (await hr.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var body = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(audience, PayrollApiFixture.Json))!.AsObject();
        foreach (var (k, v) in new Dictionary<string, JsonNode?>
        {
            ["legalEntityId"] = le, ["title"] = title, ["openings"] = 1, ["salaryMin"] = 80_000, ["salaryMax"] = 95_000, ["employmentType"] = "Permanent",
            ["isPublished"] = true, ["description"] = "Help the team make sense of its numbers.",
        }) body[k] = v;
        var id = (await hr.PostJson($"{B}/recruitment/requisitions", body, HttpStatusCode.Created))["id"].Id();
        await (await app.LoginAsync("approver@demo.ecosys")).PostJson($"{B}/recruitment/requisitions/{id}/approve");
        return id;
    }

    private async Task<string> PublicPageAsync()
    {
        var res = await app.CreateClient().GetAsync(Careers);
        return res.StatusCode == HttpStatusCode.NotFound ? "" : await res.Content.ReadAsStringAsync();
    }

    private static JsonNode Vacancy(JsonNode board, Guid id) => board["vacancies"]!.AsArray().First(v => v!["id"].Id() == id)!;
    private static bool Lists(JsonNode board, Guid id) => board["vacancies"]!.AsArray().Any(v => v!["id"].Id() == id);
    private Task<List<string>> TemplatesAsync(Guid applicationId) =>
        app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.EntityId == applicationId).Select(m => m.Template).ToListAsync());

    [Fact]
    public async Task Audience_decides_where_a_job_appears()
    {
        var staffOnly = await PostedAsync("Internal Data Analyst", new { audience = "Internal" });
        var staffFirst = await PostedAsync("Staff-first Route Planner", new { audience = "InternalFirst", publicFrom = Today.AddDays(5) });
        var page = await PublicPageAsync();
        Assert.DoesNotContain("Internal Data Analyst", page);
        Assert.DoesNotContain("Staff-first Route Planner", page);
        Assert.Equal(HttpStatusCode.NotFound, (await app.CreateClient().GetAsync($"{Careers}/jobs/{staffOnly}")).StatusCode);

        // Employees see both; only someone with salary.read sees the range.
        var brian = await app.LoginAsync("brian.mwangi@demo.ecosys");
        var board = await brian.GetJson($"{B}/recruitment/vacancies");
        Assert.True(Vacancy(board, staffOnly)["internalOnly"]!.GetValue<bool>());
        Assert.True(Vacancy(board, staffFirst)["internalOnly"]!.GetValue<bool>());
        Assert.Null(Vacancy(board, staffOnly)["salaryMin"]);
        Assert.Equal(80_000m, Vacancy(await (await app.LoginAsync("payroll@demo.ecosys")).GetJson($"{B}/recruitment/vacancies"), staffOnly)["salaryMin"].Dec());

        // Internal-first goes public on its date; HR can open an internal job to the public from the posting.
        await app.WithDbAsync(null, async db => { (await db.JobRequisitions.FirstAsync(r => r.Id == staffFirst)).PublicFrom = Today; return await db.SaveChangesAsync(); });
        Assert.Contains("Staff-first Route Planner", await PublicPageAsync());
        var hr = await app.LoginAsync("hr@demo.ecosys");
        await hr.PostJson($"{B}/recruitment/requisitions/{staffOnly}/posting", new { published = true, description = "Help the team make sense of its numbers.", audience = "Public" });
        Assert.Contains("Internal Data Analyst", await PublicPageAsync());

        // Internal-first needs its public date, and only this organisation's companies can be chosen.
        Assert.Equal(HttpStatusCode.BadRequest, (await hr.PostAsJsonAsync($"{B}/recruitment/requisitions/{staffOnly}/posting",
            new { published = true, description = "x", audience = "InternalFirst" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await hr.PostAsJsonAsync($"{B}/recruitment/requisitions/{staffOnly}/posting",
            new { published = true, description = "x", audience = "Internal", internalLegalEntityIds = new[] { app.RivalLegalEntityId } }, PayrollApiFixture.Json)).StatusCode);
    }

    [Fact]
    public async Task Eligibility_limits_who_may_apply()
    {
        var brian = await app.LoginAsync("brian.mwangi@demo.ecosys"); // SL006, in his role since June 2023
        var seniority = await PostedAsync("Senior Systems Lead", new { audience = "Internal", minimumMonthsInPost = 120 });
        var board = await brian.GetJson($"{B}/recruitment/vacancies");
        Assert.False(Vacancy(board, seniority)["canApply"]!.GetValue<bool>());
        Assert.Contains("120 months", Vacancy(board, seniority)["ineligibleReason"].Str());
        var refused = await brian.PostAsJsonAsync($"{B}/recruitment/vacancies/{seniority}/apply", new { }, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("NOT_ELIGIBLE", await refused.Content.ReadAsStringAsync());

        // A job open only to another company's staff isn't listed, and can't be applied for.
        var elsewhere = await PostedAsync("Depot Supervisor (other company)", new { audience = "Internal" });
        await app.WithDbAsync(null, async db => { (await db.JobRequisitions.FirstAsync(r => r.Id == elsewhere)).InternalLegalEntityIds = [Guid.NewGuid()]; return await db.SaveChangesAsync(); });
        Assert.False(Lists(await brian.GetJson($"{B}/recruitment/vacancies"), elsewhere));
        Assert.Equal(HttpStatusCode.NotFound, (await brian.PostAsJsonAsync($"{B}/recruitment/vacancies/{elsewhere}/apply", new { }, PayrollApiFixture.Json)).StatusCode);

        // Accounts without an employee record have no board.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await app.LoginAsync("auditor@demo.ecosys")).GetAsync($"{B}/recruitment/vacancies")).StatusCode);
    }

    [Fact]
    public async Task Employees_apply_with_their_record_and_managers_hear_only_if_the_company_chose_so()
    {
        var job = await PostedAsync("Internal Pricing Analyst", new { audience = "Internal" });
        var brian = await app.LoginAsync("brian.mwangi@demo.ecosys");
        var applied = await brian.PostJson($"{B}/recruitment/vacancies/{job}/apply", new { coverNote = "I've built our pricing reports for a year." });
        Assert.False(applied["managerNotified"]!.GetValue<bool>());
        var first = applied["applicationId"].Id();
        var again = await brian.PostAsJsonAsync($"{B}/recruitment/vacancies/{job}/apply", new { }, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Contains("DUPLICATE", await again.Content.ReadAsStringAsync());

        // HR sees who they are without retyping anything; no CV form was needed.
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var a = (await hr.GetJson($"{B}/recruitment/requisitions/{job}/applications")).AsArray().Single()!;
        Assert.True(a["isInternal"]!.GetValue<bool>());
        Assert.Equal("Internal", a["source"].Str());
        Assert.Equal("SL006", a["internalApplicant"]!["employeeNumber"].Str());
        Assert.True(a["internalApplicant"]!["sameCompany"]!.GetValue<bool>());
        var sent = await TemplatesAsync(first);
        Assert.Contains("recruitment.internal.received", sent);
        Assert.DoesNotContain("recruitment.internal.manager", sent); // off by default

        // Withdrawing shows on their board, and they may apply again.
        Assert.Equal(HttpStatusCode.NoContent, (await brian.PostAsync($"{B}/recruitment/vacancies/applications/{first}/withdraw", null)).StatusCode);
        Assert.Equal("Withdrawn", (await brian.GetJson($"{B}/recruitment/vacancies"))["applications"]!.AsArray().First(x => x!["id"].Id() == first)!["status"].Str());

        // The company turns on telling line managers.
        var (entityId, managerBefore) = await app.WithDbAsync(null, async db =>
        {
            var me = await db.Employees.FirstAsync(e => e.EmployeeNumber == "SL006");
            var before = me.ReportingManagerId;
            me.ReportingManagerId ??= await db.Employees.Where(e => e.EmployeeNumber == "SL002").Select(e => e.Id).FirstAsync();
            var le = await db.LegalEntities.FirstAsync(l => l.Id == me.LegalEntityId);
            le.Settings = Copy(le.Settings, notify: true);
            await db.SaveChangesAsync();
            return (le.Id, before);
        });
        try
        {
            var second = await brian.PostJson($"{B}/recruitment/vacancies/{job}/apply", new { });
            Assert.True(second["managerNotified"]!.GetValue<bool>());
            Assert.Contains("recruitment.internal.manager", await TemplatesAsync(second["applicationId"].Id()));
        }
        finally
        {
            await app.WithDbAsync(null, async db =>
            {
                var le = await db.LegalEntities.FirstAsync(l => l.Id == entityId);
                le.Settings = Copy(le.Settings, notify: false);
                (await db.Employees.FirstAsync(e => e.EmployeeNumber == "SL006")).ReportingManagerId = managerBefore;
                return await db.SaveChangesAsync();
            });
        }
    }

    private static PayrollSettings Copy(PayrollSettings s, bool notify)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<PayrollSettings>(System.Text.Json.JsonSerializer.Serialize(s))!;
        copy.NotifyManagerOfInternalApplications = notify;
        return copy;
    }

    /// <summary>A company of its own, so the move's new salary can't touch other tests' payroll runs.</summary>
    private async Task<(Guid LegalEntity, Guid PayrollGroup, Guid Employee)> MoverAsync()
    {
        return await app.WithDbAsync(null, async db =>
        {
            var tenant = await db.Tenants.FirstAsync(t => t.Slug == "demo");
            var le = new LegalEntity { TenantId = tenant.Id, Name = "Zz Internal Moves Ltd", RegistrationNumber = "PVT-ZZMOVE", TaxPin = "P051777888Z" };
            var group = new PayrollGroup { TenantId = tenant.Id, LegalEntityId = le.Id, Code = "MTH", Name = "Monthly" };
            var e = new Employee { TenantId = tenant.Id, LegalEntityId = le.Id, EmployeeNumber = "ZM001", FirstName = "Wairimu", LastName = "Kariuki", Email = "wairimu.move@demo.ecosys",
                HireDate = new DateOnly(2024, 1, 1), JobTitle = "Accounts Clerk", PayrollGroupId = group.Id };
            var u = new User { TenantId = tenant.Id, Email = "wairimu.move@demo.ecosys", DisplayName = "Wairimu Kariuki", PasswordHash = PasswordHasher.Hash(PayrollApiFixture.Password), Roles = [Roles.Employee], EmployeeId = e.Id };
            e.UserId = u.Id;
            db.AddRange(le, group, e, u);
            db.EmploymentRecords.Add(new EmploymentRecord { TenantId = tenant.Id, LegalEntityId = le.Id, EmployeeId = e.Id, EffectiveFrom = e.HireDate, JobTitle = e.JobTitle, PayrollGroupId = group.Id, ChangeReason = "Hired" });
            db.EmployeeSalaryAssignments.Add(new EmployeeSalaryAssignment { TenantId = tenant.Id, LegalEntityId = le.Id, EmployeeId = e.Id, BasicSalary = 60_000m, EffectiveFrom = e.HireDate, ChangeReason = "Initial appointment" });
            await db.SaveChangesAsync();
            return (le.Id, group.Id, e.Id);
        });
    }

    [Fact]
    public async Task Hiring_an_internal_applicant_moves_them_instead_of_creating_a_second_employee()
    {
        var (le, group, employee) = await MoverAsync();
        var job = await PostedAsync("Assistant Accountant", new { audience = "Internal" }, le);
        var applicant = await app.LoginAsync("wairimu.move@demo.ecosys");
        var application = (await applicant.PostJson($"{B}/recruitment/vacancies/{job}/apply", new { }))["applicationId"].Id();

        var admin = await app.LoginAsync("admin@demo.ecosys");
        var hire = new { employeeNumber = "ZM001", payrollGroupId = group };
        // Not before the start date: until then the record shows the job they do now.
        await admin.PostJson($"{B}/recruitment/applications/{application}/offer", new { basic = 75_000, startDate = Today.AddDays(10), status = "Accepted" });
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{B}/recruitment/applications/{application}/hire", hire, PayrollApiFixture.Json)).StatusCode);
        await admin.PostJson($"{B}/recruitment/applications/{application}/offer", new { basic = 75_000, startDate = Today, status = "Accepted" });
        var moved = await admin.PostJson($"{B}/recruitment/applications/{application}/hire", hire);
        Assert.Equal(employee, moved["employeeId"].Id());

        var state = await app.WithDbAsync(null, async db => new
        {
            Count = await db.Employees.CountAsync(e => e.EmployeeNumber == "ZM001"),
            Title = await db.Employees.Where(e => e.Id == employee).Select(e => e.JobTitle).FirstAsync(),
            Pay = await db.EmployeeSalaryAssignments.Where(a => a.EmployeeId == employee).OrderBy(a => a.EffectiveFrom).ToListAsync(),
            History = await db.EmploymentRecords.Where(r => r.EmployeeId == employee).OrderBy(r => r.EffectiveFrom).ToListAsync(),
            App = await db.JobApplications.FirstAsync(a => a.Id == application),
            Audit = await db.PayrollAuditLogs.Where(a => a.EntityId == application).Select(a => a.Action).ToListAsync(),
        });
        Assert.Equal(1, state.Count);
        Assert.Equal("Assistant Accountant", state.Title);
        Assert.Equal(Today.AddDays(-1), state.Pay[0].EffectiveTo);
        Assert.Equal(75_000m, state.Pay[1].BasicSalary);
        Assert.Equal(Today, state.Pay[1].EffectiveFrom);
        Assert.Equal(Today.AddDays(-1), state.History[0].EffectiveTo);
        Assert.Equal("Assistant Accountant", state.History[1].JobTitle);
        Assert.Equal(ApplicationStage.Hired, state.App.Stage);
        Assert.Equal(employee, state.App.HiredEmployeeId);
        Assert.Contains("recruitment.moved_internally", state.Audit);
        Assert.Contains("recruitment.application.internal", state.Audit);
    }
}
