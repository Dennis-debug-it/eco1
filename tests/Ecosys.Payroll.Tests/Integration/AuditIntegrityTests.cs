using System.Net;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>The audit trail is append-only in the database, and sealed days reveal tampering that bypasses that (DATA-03).</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class AuditIntegrityTests(PayrollApiFixture app)
{
    [Fact]
    public async Task The_database_refuses_to_change_or_delete_audit_rows()
    {
        var id = await app.WithDbAsync(app.RivalTenantId, async db =>
        {
            var row = new PayrollAuditLog { TenantId = app.RivalTenantId, Action = "test.recorded", EntityType = "Test" };
            db.PayrollAuditLogs.Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        });
        var update = await Assert.ThrowsAnyAsync<Exception>(() => app.WithDbAsync(null, db => db.Database.ExecuteSqlRawAsync("UPDATE payroll_audit_logs SET action = 'forged' WHERE id = {0}", id)));
        Assert.Contains("append-only", update.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => app.WithDbAsync(null, db => db.Database.ExecuteSqlRawAsync("DELETE FROM payroll_audit_logs WHERE id = {0}", id)));
        // Through the application too: a soft delete is an update.
        await Assert.ThrowsAnyAsync<Exception>(() => app.WithDbAsync(null, async db =>
        {
            var row = await db.PayrollAuditLogs.IgnoreQueryFilters().FirstAsync(a => a.Id == id);
            db.PayrollAuditLogs.Remove(row);
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Sealed_days_expose_a_row_rewritten_behind_the_trigger()
    {
        var tenant = app.RivalTenantId;
        var day = DateTimeOffset.UtcNow.AddDays(-3);
        var forged = await app.WithDbAsync(tenant, async db =>
        {
            var rows = Enumerable.Range(0, 3).Select(i => new PayrollAuditLog { TenantId = tenant, Action = "payroll.run.approved", EntityType = "PayrollRun", ActorName = "Rival Approver", OccurredAt = day.AddMinutes(i) }).ToList();
            db.PayrollAuditLogs.AddRange(rows);
            await db.SaveChangesAsync();
            return rows[1].Id;
        });

        using (var scope = app.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<AuditIntegrity>().SealAsync(DateTimeOffset.UtcNow) > 0);
        var admin = await app.LoginAsync("admin@rival.test", "rival");
        var before = await admin.GetJson("/api/payroll/reports/audit/integrity");
        Assert.True(before["intact"]!.GetValue<bool>());
        Assert.True(before["daysSealed"]!.GetValue<int>() >= 3);

        // Someone with superuser access switches the trigger off and rewrites who approved.
        await app.WithDbAsync(null, async db =>
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE payroll_audit_logs DISABLE TRIGGER payroll_audit_logs_append_only");
            try { return await db.Database.ExecuteSqlRawAsync("UPDATE payroll_audit_logs SET actor_name = 'Someone Else' WHERE id = {0}", forged); }
            finally { await db.Database.ExecuteSqlRawAsync("ALTER TABLE payroll_audit_logs ENABLE TRIGGER payroll_audit_logs_append_only"); }
        });
        var after = await admin.GetJson("/api/payroll/reports/audit/integrity");
        Assert.False(after["intact"]!.GetValue<bool>());
        Assert.Contains(after["problems"]!.AsArray(), p => p!["problem"].Str().Contains("changed"));

        Assert.Equal(HttpStatusCode.Forbidden, (await (await app.LoginAsync("brian.mwangi@demo.ecosys")).GetAsync("/api/payroll/reports/audit/integrity")).StatusCode);
    }
}
