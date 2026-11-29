using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Its own database: these tests delete the seeded demo organisation.</summary>
public sealed class DataDeletionFixture : PayrollApiFixture
{
    protected override IReadOnlyDictionary<string, string> ExtraSettings => new Dictionary<string, string> { ["Saas:Enabled"] = "true", ["Saas:BillingJobEnabled"] = "false" };
}

[Trait("Category", "Integration")]
public class DataDeletionTests(DataDeletionFixture app) : IClassFixture<DataDeletionFixture>
{
    private const string P = "/api/platform";
    private const string Password = "Blue-heron-4417-river";

    private async Task<HttpClient> AdministratorAsync()
    {
        var email = $"del{Guid.NewGuid():N}"[..12] + "@operator.example";
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<PlatformAdminProvisioner>().CreateAsync(email, "Data Admin");
        await app.WithDbAsync(null, async db =>
        {
            var u = await db.Users.FirstAsync(x => x.Email == email);
            u.PasswordHash = PasswordHasher.Hash(Password); u.MustChangePassword = false;
            return await db.SaveChangesAsync();
        });
        var c = app.CreateClient();
        var token = (await c.PostJson("/api/payroll/auth/login", new { tenant = PlatformAdminProvisioner.PlatformSlug, email, password = Password }))["token"].Str();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    /// <summary>Rows per tenant-owned table, read straight from the database.</summary>
    private Task<Dictionary<string, long>> RowsAsync(Guid tenantId) => app.WithDbAsync(null, async db =>
    {
        var counts = new Dictionary<string, long>();
        foreach (var t in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null && !e.IsOwned() && e.BaseType is null && e.FindProperty("TenantId") is not null))
        {
            var table = t.GetTableName()!;
            if (counts.ContainsKey(table)) continue;
            var col = t.FindProperty("TenantId")!.GetColumnName();
            var sql = $"SELECT count(*) AS \"Value\" FROM \"{table}\" WHERE \"{col}\" = {{0}}"; // names from the model
            counts[table] = await db.Database.SqlQueryRaw<long>(sql, tenantId).SingleAsync();
        }
        return counts;
    });

    [Fact]
    public async Task Deleting_an_organisation_takes_two_administrators_a_notice_period_and_spares_everyone_else()
    {
        var demoId = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == "demo").Select(t => t.Id).FirstAsync());
        // An approved payroll too: its tables are the most interlinked.
        const string B = "/api/payroll";
        var payroll = await app.LoginAsync("payroll@demo.ecosys");
        var le = (await payroll.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var group = (await payroll.GetJson($"{B}/organisation/payroll-groups?legalEntityId={le}"))[0]!["id"].Id();
        var period = (await payroll.GetJson($"{B}/organisation/payroll-groups/{group}/periods")).AsArray()[0]!["id"].Id();
        var run = (await payroll.PostJson($"{B}/runs", new { legalEntityId = le, payrollGroupId = group, payrollPeriodId = period }, HttpStatusCode.Created))["id"].Id();
        await payroll.PostJson($"{B}/runs/{run}/calculate");
        await payroll.PostJson($"{B}/runs/{run}/submit", new { text = "ready" });
        await (await app.LoginAsync("reviewer@demo.ecosys")).PostJson($"{B}/runs/{run}/review", new { text = "checked" });
        Assert.Equal("Approved", (await (await app.LoginAsync("approver@demo.ecosys")).PostJson($"{B}/runs/{run}/approve", new { text = "ok" }))["status"].Str());
        var before = await RowsAsync(demoId);
        Assert.True(before["payroll_result_lines"] > 0);
        var rivalBefore = await RowsAsync(app.RivalTenantId);
        Assert.True(before.Values.Sum() > 100, "the demo organisation should hold plenty of records to delete");

        var first = await AdministratorAsync();
        var second = await AdministratorAsync();
        var schedule = new { tenantId = demoId, reason = "Left in 2026; retention period over" };
        Assert.Equal(HttpStatusCode.Conflict, (await first.PostAsJsonAsync($"{P}/data/deletions", schedule, PayrollApiFixture.Json)).StatusCode); // not archived

        Assert.Equal(HttpStatusCode.NoContent, (await first.PostAsJsonAsync($"{P}/tenants/{demoId}/archive", new { reason = "Customer left" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await first.PostAsJsonAsync($"{P}/data/deletions", schedule, PayrollApiFixture.Json)).StatusCode); // within retention
        await app.WithDbAsync(null, async db => { (await db.Tenants.FirstAsync(t => t.Id == demoId)).ArchivedAt = DateTimeOffset.UtcNow.AddDays(-100); return await db.SaveChangesAsync(); });

        var d = await first.PostJson($"{P}/data/deletions", schedule);
        var id = d["id"].Id();
        Assert.Contains(await app.WithDbAsync(demoId, db => db.NotificationMessages.Select(m => m.Template).ToListAsync()), t => t == "data.deletion.notice");
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync($"{P}/data/deletions/{id}/approve", null)).StatusCode);  // not the scheduler
        Assert.Equal(HttpStatusCode.Conflict, (await second.PostAsync($"{P}/data/deletions/{id}/approve", null)).StatusCode);  // notice period
        await app.WithDbAsync(null, async db => { (await db.DeletionRequests.FirstAsync(x => x.Id == id)).EarliestOn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)); return await db.SaveChangesAsync(); });

        var done = await second.PostJson($"{P}/data/deletions/{id}/approve");
        Assert.Equal("Completed", done["status"].Str());

        var after = await RowsAsync(demoId);
        Assert.All(after.Where(r => r.Key is not ("subscriptions" or "subscription_invoices" or "subscription_payments")), r => Assert.True(r.Value == 0, $"{r.Key} still has {r.Value} rows"));
        Assert.Equal(rivalBefore, await RowsAsync(app.RivalTenantId)); // nobody else touched
        var tenant = await app.WithDbAsync(null, db => db.Tenants.AsNoTracking().FirstAsync(t => t.Id == demoId));
        Assert.NotNull(tenant.DataDeletedAt);
        Assert.Contains("employees", done["summary"].Str());
        Assert.Contains("platform.data.deleted", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }
}
