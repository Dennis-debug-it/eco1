using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Payroll;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>
/// Lost updates on payroll decisions (PAY-01 in the November 2026 audit). Runs, payment batches, payments and users carry
/// PostgreSQL's xmin as a concurrency token, so two decisions taken from the same starting point can't both be saved.
/// </summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class ConcurrencyTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    /// <summary>A supplementary run under review (the regular periods belong to other tests).</summary>
    private async Task<Guid> RunUnderReviewAsync()
    {
        var payroll = await app.LoginAsync("payroll@demo.ecosys");
        var le = (await payroll.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var group = (await payroll.GetJson($"{B}/organisation/payroll-groups?legalEntityId={le}"))[0]!["id"].Id();
        var period = (await payroll.GetJson($"{B}/organisation/payroll-groups/{group}/periods")).AsArray().First(p => p!["name"].Str() == "February 2026")!["id"].Id();
        var run = (await payroll.PostJson($"{B}/runs", new { legalEntityId = le, payrollGroupId = group, payrollPeriodId = period, runType = "Supplementary" }, HttpStatusCode.Created))["id"].Id();
        await payroll.PostJson($"{B}/runs/{run}/calculate");
        await payroll.PostJson($"{B}/runs/{run}/submit", new { text = "supplementary" });
        await (await app.LoginAsync("reviewer@demo.ecosys")).PostJson($"{B}/runs/{run}/review", new { text = "checked" });
        return run;
    }

    [Fact]
    public async Task A_stale_run_cannot_overwrite_a_newer_one()
    {
        var run = await RunUnderReviewAsync();
        await app.WithDbAsync(null, async first =>
        {
            var mine = await first.PayrollRuns.FirstAsync(r => r.Id == run);
            // Someone else changes the run in between.
            await app.WithDbAsync(null, async other =>
            {
                var theirs = await other.PayrollRuns.FirstAsync(r => r.Id == run);
                other.Claim(theirs);
                return await other.SaveChangesAsync();
            });
            first.Claim(mine);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
            return 0;
        });
    }

    [Fact]
    public async Task Simultaneous_approvals_record_one_approval()
    {
        var run = await RunUnderReviewAsync();
        var approver = await app.LoginAsync("approver@demo.ecosys");
        // A double-click, five times over.
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => approver.PostAsJsonAsync($"{B}/runs/{run}/approve", new { text = "ok" })));
        var codes = responses.Select(r => r.StatusCode).ToList();
        Assert.Contains(HttpStatusCode.OK, codes);
        Assert.All(codes, c => Assert.True(c is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected {c}"));

        var (approvals, status, received) = await app.WithDbAsync(null, async db =>
        {
            var r = await db.PayrollRuns.FirstAsync(x => x.Id == run);
            var n = await db.PayrollApprovals.CountAsync(a => a.PayrollRunId == run && a.Action == ApprovalAction.Approved);
            return (n, r.Status, r.ApprovalsReceived);
        });
        Assert.Equal(1, approvals);
        Assert.Equal(1, received);
        Assert.Equal(PayrollRunStatus.Approved, status);
    }
}
