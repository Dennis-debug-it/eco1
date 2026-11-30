using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>The statutory sign-off gate (PAY-03) and the segregation-of-duties report (PAY-02).</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class StatutoryVerificationTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    private async Task<Guid> RunUnderReviewAsync()
    {
        var payroll = await app.LoginAsync("payroll@demo.ecosys");
        var le = (await payroll.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var group = (await payroll.GetJson($"{B}/organisation/payroll-groups?legalEntityId={le}"))[0]!["id"].Id();
        var period = (await payroll.GetJson($"{B}/organisation/payroll-groups/{group}/periods")).AsArray().First(p => p!["name"].Str() == "January 2026")!["id"].Id();
        var run = (await payroll.PostJson($"{B}/runs", new { legalEntityId = le, payrollGroupId = group, payrollPeriodId = period, runType = "Supplementary" }, HttpStatusCode.Created))["id"].Id();
        await payroll.PostJson($"{B}/runs/{run}/calculate");
        await payroll.PostJson($"{B}/runs/{run}/submit", new { text = "supplementary" });
        await (await app.LoginAsync("reviewer@demo.ecosys")).PostJson($"{B}/runs/{run}/review", new { text = "checked" });
        return run;
    }

    [Fact]
    public async Task A_run_on_unverified_statutory_parameters_cannot_be_approved()
    {
        var config = app.Services.GetRequiredService<IConfiguration>();
        config["Payroll:RequireStatutoryVerification"] = "true";
        try
        {
            var run = await RunUnderReviewAsync();
            var approver = await app.LoginAsync("approver@demo.ecosys");
            var used = (await app.WithDbAsync(null, db => db.PayrollRunEmployees.Where(e => e.PayrollRunId == run).Select(e => e.StatutoryRuleVersionIds).ToListAsync())).SelectMany(x => x).Distinct().ToList();
            Assert.NotEmpty(used);

            var status = await approver.GetJson($"{B}/statutory-rules/verifications");
            Assert.True(status["enforced"]!.GetValue<bool>());
            var unverified = status["rules"]!.AsArray().Where(r => used.Contains(r!["ruleVersionId"].Id()) && r["verification"] is null).Select(r => r!["ruleVersionId"].Id()).ToList();
            Assert.NotEmpty(unverified); // a fresh test database has no verifications
            {
                var blocked = await approver.PostAsJsonAsync($"{B}/runs/{run}/approve", new { text = "ok" });
                Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
                Assert.Contains("not been verified", await blocked.Content.ReadAsStringAsync());
            }

            // Evidence is required; then a qualified person records each check.
            var bare = new MultipartFormDataContent { { new StringContent("CPA, ICPAK 12345"), "capacity" }, { new StringContent("Finance Act 2023"), "source" } };
            Assert.Equal(HttpStatusCode.BadRequest, (await approver.PostAsync($"{B}/statutory-rules/{unverified[0]}/verify", bare)).StatusCode);
            foreach (var id in unverified)
            {
                var form = new MultipartFormDataContent { { new StringContent("Certified Public Accountant, ICPAK member 12345"), "capacity" }, { new StringContent("Finance Act 2023; KRA and NSSF published rates"), "source" } };
                form.Add(new ByteArrayContent("%PDF-1.4\n%evidence\n"u8.ToArray()), "evidence", "gazette.pdf");
                await (await approver.PostAsync($"{B}/statutory-rules/{id}/verify", form)).Json();
            }
            Assert.Equal("Approved", (await approver.PostJson($"{B}/runs/{run}/approve", new { text = "ok" }))["status"].Str());
            Assert.True(await app.WithDbAsync(null, db => db.PayrollAuditLogs.AnyAsync(a => a.Action == "statutory.rule.verified")));
        }
        finally { config["Payroll:RequireStatutoryVerification"] = "false"; }
    }

    [Fact]
    public async Task Segregation_report_lists_people_who_hold_both_sides_of_a_control()
    {
        var auditor = await app.LoginAsync("auditor@demo.ecosys");
        var report = await auditor.GetJson($"{B}/reports/segregation-of-duties");
        var admin = report["people"]!.AsArray().First(p => p!["email"].Str() == "admin@demo.ecosys")!;
        Assert.Contains("Prepares and approves payroll", admin["conflicts"]!.AsArray().Select(c => c.Str()));
        Assert.DoesNotContain(report["people"]!.AsArray(), p => p!["email"].Str() == "brian.mwangi@demo.ecosys");
        Assert.NotEmpty(report["entities"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await (await app.LoginAsync("brian.mwangi@demo.ecosys")).GetAsync($"{B}/reports/segregation-of-duties")).StatusCode);
    }
}
