using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary>Usage across the platform and per organisation, from the daily snapshots. Counts only.</summary>
public static partial class PlatformEndpoints
{
    private static void MapUsage(this RouteGroupBuilder g)
    {
        g.MapGet("/usage", async (int? days, PayrollDbContext db, CancellationToken ct) =>
        {
            var window = Math.Clamp(days ?? 30, 7, 365);
            var from = BusinessClock.Today().AddDays(-window + 1);
            var rows = await db.TenantUsageSnapshots.Where(s => s.Day >= from).AsNoTracking().ToListAsync(ct);
            var names = await db.Tenants.Where(t => t.ArchivedAt == null).ToDictionaryAsync(t => t.Id, t => new { t.Name, t.Slug }, ct);
            var series = rows.GroupBy(r => r.Day).OrderBy(x => x.Key).Select(x => new
            {
                day = x.Key, employees = x.Sum(r => r.Employees), staffUsers = x.Sum(r => r.StaffUsers), selfServiceUsers = x.Sum(r => r.SelfServiceUsers),
                apiCalls = x.Sum(r => r.ApiCalls), messages = x.Sum(r => r.EmailsSent + r.SmsSent + r.WhatsAppSent), payrollRuns = x.Sum(r => r.PayrollRunsFinalised),
                storageBytes = x.Sum(r => r.StorageBytes), webhooks = x.Sum(r => r.WebhooksDelivered),
            });
            var organisations = rows.Where(r => names.ContainsKey(r.TenantId)).GroupBy(r => r.TenantId).Select(x =>
            {
                var ordered = x.OrderBy(r => r.Day).ToList();
                var last = ordered[^1];
                return new
                {
                    tenantId = x.Key, names[x.Key].Name, names[x.Key].Slug, last.Employees, employeesChange = last.Employees - ordered[0].Employees,
                    last.StaffUsers, last.SelfServiceUsers, last.ActiveUsers30d, last.StorageBytes,
                    apiCalls = x.Sum(r => r.ApiCalls), emails = x.Sum(r => r.EmailsSent), sms = x.Sum(r => r.SmsSent), whatsApp = x.Sum(r => r.WhatsAppSent),
                    payrollRuns = x.Sum(r => r.PayrollRunsFinalised), webhooks = x.Sum(r => r.WebhooksDelivered),
                };
            }).OrderByDescending(o => o.Employees).ToList();
            return Results.Ok(new { days = window, from, series, organisations });
        }).Need(PlatformPermissions.TenantsRead);

        g.MapGet("/tenants/{id:guid}/usage", async (Guid id, int? days, PayrollDbContext db, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            var from = BusinessClock.Today().AddDays(-Math.Clamp(days ?? 90, 7, 730) + 1);
            return Results.Ok(await db.TenantUsageSnapshots.Where(s => s.TenantId == id && s.Day >= from).OrderBy(s => s.Day).AsNoTracking().ToListAsync(ct));
        }).Need(PlatformPermissions.TenantsRead);

        // The job does this every hour; this is for when you want today's figures now.
        g.MapPost("/usage/refresh", async (PayrollDbContext db, ApiCallMeter meter, UsageService usage, CancellationToken ct) =>
        {
            await meter.FlushAsync(db, ct);
            return Results.Ok(new { organisations = await usage.SnapshotAsync(BusinessClock.Today(), ct) });
        }).Need(PlatformPermissions.MonitorRead);
    }
}
