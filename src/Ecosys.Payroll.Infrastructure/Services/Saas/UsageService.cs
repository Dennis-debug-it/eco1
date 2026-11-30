using System.Collections.Concurrent;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Integration;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>
/// Counts public-API calls per organisation in memory and adds them to the database every minute, so a busy API never
/// waits on a write. A crash loses at most the last minute's count.
/// </summary>
public sealed class ApiCallMeter
{
    private ConcurrentDictionary<(Guid Tenant, DateOnly Day), long> _counts = new();

    public void Count(Guid tenantId) => _counts.AddOrUpdate((tenantId, BusinessClock.Today()), 1, (_, n) => n + 1);

    public async Task FlushAsync(PayrollDbContext db, CancellationToken ct)
    {
        var batch = Interlocked.Exchange(ref _counts, new());
        foreach (var ((tenant, day), calls) in batch)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO api_call_counts (id, tenant_id, day, calls, created_at, updated_at, is_deleted)
                VALUES ({Guid.NewGuid()}, {tenant}, {day}, {calls}, now(), now(), false)
                ON CONFLICT (tenant_id, day) DO UPDATE SET calls = api_call_counts.calls + EXCLUDED.calls, updated_at = now()
                """, ct);
    }
}

/// <summary>Takes the daily usage snapshot of every customer organisation. Idempotent: a later reading the same day replaces the earlier one.</summary>
public sealed class UsageService(PayrollDbContext db)
{
    public async Task<int> SnapshotAsync(DateOnly day, CancellationToken ct = default)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // works across every organisation
        var offset = BusinessClock.Zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue));
        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var to = from.AddDays(1);
        var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null).Select(t => t.Id).ToListAsync(ct);

        var employees = await db.Employees.Where(e => SubscriptionService.CountedStatuses.Contains(e.Status)).GroupBy(e => e.TenantId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        var users = (await db.Users.Where(u => u.IsActive).Select(u => new { u.TenantId, u.Roles, u.LastLoginAt }).ToListAsync(ct)).ToLookup(u => u.TenantId);
        var runs = await db.PayrollRuns.Where(r => r.FinalisedAt >= from && r.FinalisedAt < to).GroupBy(r => r.TenantId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        var storage = await db.StoredFiles.GroupBy(f => f.TenantId).Select(x => new { x.Key, n = x.Sum(f => f.Size) }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        var api = await db.ApiCallCounts.Where(c => c.Day == day).ToDictionaryAsync(c => c.TenantId, c => c.Calls, ct);
        var sent = await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Sent && m.SentAt >= from && m.SentAt < to)
            .GroupBy(m => new { m.TenantId, m.Channel }).Select(x => new { x.Key.TenantId, x.Key.Channel, n = x.Count() }).ToListAsync(ct);
        var hooks = await db.WebhookDeliveries.Where(w => w.Status == WebhookDeliveryStatus.Delivered && w.DeliveredAt >= from && w.DeliveredAt < to)
            .GroupBy(w => w.TenantId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        var existing = await db.TenantUsageSnapshots.Where(s => s.Day == day).ToDictionaryAsync(s => s.TenantId, ct);

        var since = DateTimeOffset.UtcNow.AddDays(-30);
        foreach (var t in tenants)
        {
            var s = existing.GetValueOrDefault(t) ?? db.TenantUsageSnapshots.Add(new TenantUsageSnapshot { TenantId = t, Day = day }).Entity;
            var u = users[t].ToList();
            s.Employees = employees.GetValueOrDefault(t);
            s.StaffUsers = u.Count(x => x.Roles.Any(r => r != Roles.Employee));
            s.SelfServiceUsers = u.Count - s.StaffUsers;
            s.ActiveUsers30d = u.Count(x => x.LastLoginAt >= since);
            s.PayrollRunsFinalised = runs.GetValueOrDefault(t);
            s.StorageBytes = storage.GetValueOrDefault(t);
            s.ApiCalls = api.GetValueOrDefault(t);
            s.EmailsSent = sent.Where(x => x.TenantId == t && x.Channel == NotificationChannel.Email).Sum(x => x.n);
            s.SmsSent = sent.Where(x => x.TenantId == t && x.Channel == NotificationChannel.Sms).Sum(x => x.n);
            s.WhatsAppSent = sent.Where(x => x.TenantId == t && x.Channel == NotificationChannel.WhatsApp).Sum(x => x.n);
            s.WebhooksDelivered = hooks.GetValueOrDefault(t);
            s.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return tenants.Count;
    }
}

/// <summary>Writes API counts every minute and refreshes today's usage hourly, finishing yesterday's after midnight.</summary>
public sealed class UsageJob(IServiceScopeFactory scopes, ApiCallMeter meter, JobMonitor monitor, ILogger<UsageJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? lastDay = null;
        var lastSnapshot = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using (var scope = scopes.CreateScope())
                    await meter.FlushAsync(scope.ServiceProvider.GetRequiredService<PayrollDbContext>(), stoppingToken);
                if (DateTimeOffset.UtcNow - lastSnapshot >= TimeSpan.FromHours(1) || lastDay != BusinessClock.Today())
                {
                    await monitor.RunAsync(JobMonitor.Usage, async () =>
                    {
                        var today = BusinessClock.Today();
                        using var scope = scopes.CreateScope();
                        var usage = scope.ServiceProvider.GetRequiredService<UsageService>();
                        if (lastDay is { } d && d != today) await usage.SnapshotAsync(d, stoppingToken); // close yesterday with its final figures
                        var n = await usage.SnapshotAsync(today, stoppingToken);
                        lastDay = today; lastSnapshot = DateTimeOffset.UtcNow;
                        return $"{n} organisations";
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Usage metering failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}

/// <summary>Measures an organisation's metered usage for a billing period, from the records themselves (not the snapshots).</summary>
public static class UsageMeasure
{
    public static async Task<Dictionary<string, decimal>> ForPeriodAsync(PayrollDbContext db, Guid tenantId, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var from = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), BusinessClock.Zone.GetUtcOffset(start.ToDateTime(TimeOnly.MinValue)));
        var to = new DateTimeOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue), BusinessClock.Zone.GetUtcOffset(end.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        var api = await db.ApiCallCounts.Where(c => c.TenantId == tenantId && c.Day >= start && c.Day <= end).SumAsync(c => c.Calls, ct);
        var own = UsageMeters.OwnTemplatePrefixes;
        var sent = (await db.NotificationMessages
                .Where(m => m.TenantId == tenantId && m.Status == NotificationStatus.Sent && m.SentAt >= from && m.SentAt < to
                            && (m.Channel == NotificationChannel.Sms || m.Channel == NotificationChannel.WhatsApp))
                .Select(m => new { m.Channel, m.Template }).ToListAsync(ct))
            .Where(m => !own.Any(p => m.Template.StartsWith(p, StringComparison.Ordinal))).ToList();
        var bytes = await db.StoredFiles.Where(f => f.TenantId == tenantId).SumAsync(f => (long?)f.Size, ct) ?? 0;
        return new Dictionary<string, decimal>
        {
            [UsageMeters.ApiCalls] = api,
            [UsageMeters.Sms] = sent.Count(m => m.Channel == NotificationChannel.Sms),
            [UsageMeters.WhatsApp] = sent.Count(m => m.Channel == NotificationChannel.WhatsApp),
            [UsageMeters.StorageGb] = Math.Round(bytes / (decimal)(1L << 30), 2, MidpointRounding.AwayFromZero),
        };
    }
}
