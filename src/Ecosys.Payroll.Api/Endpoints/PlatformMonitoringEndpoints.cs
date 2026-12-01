using System.Text.Json;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Integration;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record AlertAcknowledgeBody(string? Note);

/// <summary>
/// System monitoring: database, response times and errors, background jobs, delivery queues, storage and backups.
/// Figures about this server instance (requests, jobs) cover only the instance that answers.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapMonitoring(this RouteGroupBuilder g)
    {
        // Unusual activity the platform noticed (ActivityAlertService). Names organisations and people; never pay figures.
        g.MapGet("/alerts", async (bool? all, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.PlatformAlerts.AsQueryable();
            if (all != true) q = q.Where(a => a.AcknowledgedAt == null);
            var rows = await q.OrderByDescending(a => a.AcknowledgedAt == null).ThenByDescending(a => a.Severity).ThenByDescending(a => a.LastSeenAt).Take(200).ToListAsync(ct);
            var ids = rows.Where(r => r.TenantId != null).Select(r => r.TenantId!.Value).Distinct().ToList();
            var names = await db.Tenants.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => new { t.Name, t.Slug }, ct);
            return Results.Ok(rows.Select(a => new
            {
                a.Id, a.Kind, kindLabel = ActivityAlertService.Kinds.GetValueOrDefault(a.Kind, a.Kind), severity = a.Severity.ToString(), a.Title, a.Detail, a.Occurrences,
                a.FirstSeenAt, a.LastSeenAt, a.AcknowledgedAt, a.AcknowledgedByName, a.AcknowledgementNote, a.TenantId,
                organisation = a.TenantId is { } t && names.TryGetValue(t, out var n) ? n.Name : null,
            }));
        }).Need(PlatformPermissions.MonitorRead);

        g.MapPost("/alerts/{id:guid}/acknowledge", async (Guid id, AlertAcknowledgeBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var a = await db.PlatformAlerts.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(PlatformAlert), id);
            if (a.AcknowledgedAt is not null) throw new InvalidStateException("Someone has already acknowledged this alert.");
            if (a.Severity == AlertSeverity.Critical && string.IsNullOrWhiteSpace(b.Note)) throw new DomainException("Say what you found or did: this alert is critical.", "VALIDATION");
            a.AcknowledgedAt = DateTimeOffset.UtcNow; a.AcknowledgedByName = ctx.UserName; a.AcknowledgementNote = string.IsNullOrWhiteSpace(b.Note) ? null : b.Note.Trim();
            db.PayrollAuditLogs.Add(new PayrollAuditLog
            {
                TenantId = ctx.RequireTenant(), ActorId = ctx.UserId, ActorName = ctx.UserName, Action = "platform.alert.acknowledged", EntityType = nameof(PlatformAlert), EntityId = a.Id,
                IpAddress = ctx.IpAddress, Details = JsonSerializer.Serialize(new { a.Kind, a.Title, note = a.AcknowledgementNote }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.MonitorRead);

        // The job scans every ten minutes; this is for checking now.
        g.MapPost("/alerts/scan", async (ActivityAlertService alerts, CancellationToken ct) => Results.Ok(new { alerts = await alerts.ScanAsync(DateTimeOffset.UtcNow, ct) }))
            .Need(PlatformPermissions.MonitorRead);

        g.MapGet("/health", async (PayrollDbContext db, JobMonitor jobs, RequestMetrics metrics, IConfiguration config, IWebHostEnvironment env, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var dayAgo = now.AddDays(-1);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
            var latency = clock.Elapsed.TotalMilliseconds;
            var connections = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database()").SingleAsync(ct);
            var dbSize = await db.Database.SqlQueryRaw<long>("SELECT pg_database_size(current_database()) AS \"Value\"").SingleAsync(ct);

            var outbox = await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Pending || (m.Status == NotificationStatus.Failed && m.CreatedAt > dayAgo))
                .GroupBy(m => new { m.Channel, m.Status }).Select(x => new { x.Key.Channel, x.Key.Status, n = x.Count(), oldest = x.Min(m => m.CreatedAt) }).ToListAsync(ct);
            var hooks = await db.WebhookDeliveries.Where(w => w.Status == WebhookDeliveryStatus.Pending || (w.Status == WebhookDeliveryStatus.Failed && w.CreatedAt > dayAgo))
                .GroupBy(w => w.Status).Select(x => new { status = x.Key, n = x.Count(), oldest = x.Min(w => w.CreatedAt) }).ToListAsync(ct);

            var files = await db.StoredFiles.GroupBy(f => f.TenantId).Select(x => new { tenantId = x.Key, bytes = x.Sum(f => f.Size), files = x.Count() }).ToListAsync(ct);
            var top = files.OrderByDescending(f => f.bytes).Take(5).ToList();
            var topIds = top.Select(t => t.tenantId).ToList();
            var names = await db.Tenants.Where(t => topIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);

            var enabled = new HashSet<string>();
            if (config.GetValue("Saas:Enabled", false) && config.GetValue("Saas:BillingJobEnabled", true)) enabled.Add(JobMonitor.Billing);
            if (config.GetValue("Notifications:Enabled", true)) { enabled.Add(JobMonitor.Notifications); enabled.Add(JobMonitor.HrReminders); }
            if (config.GetValue("Integrations:WebhooksEnabled", true)) enabled.Add(JobMonitor.Webhooks);
            if (config.GetValue("Usage:Enabled", true)) enabled.Add(JobMonitor.Usage);
            if (config.GetValue("Hr:ScheduledMovesEnabled", true)) enabled.Add(JobMonitor.Moves);
            if (config.GetValue("Alerts:Enabled", true)) enabled.Add(JobMonitor.Alerts);

            return Results.Ok(new
            {
                checkedAt = now,
                app = new { version = typeof(PlatformEndpoints).Assembly.GetName().Version?.ToString(), environment = env.EnvironmentName, startedAt = metrics.StartedAt, instance = Environment.MachineName },
                database = new { status = "ok", latencyMs = Math.Round(latency, 1), connections, sizeBytes = dbSize },
                requests = metrics.Summary(TimeSpan.FromMinutes(15)),
                jobs = jobs.Snapshot(enabled),
                notifications = Enum.GetValues<NotificationChannel>().Select(c => new
                {
                    channel = c.ToString(),
                    pending = outbox.Where(o => o.Channel == c && o.Status == NotificationStatus.Pending).Sum(o => o.n),
                    oldestPending = outbox.Where(o => o.Channel == c && o.Status == NotificationStatus.Pending).Select(o => (DateTimeOffset?)o.oldest).Min(),
                    failed24h = outbox.Where(o => o.Channel == c && o.Status == NotificationStatus.Failed).Sum(o => o.n),
                }),
                webhooks = new
                {
                    pending = hooks.Where(h => h.status == WebhookDeliveryStatus.Pending).Sum(h => h.n),
                    oldestPending = hooks.Where(h => h.status == WebhookDeliveryStatus.Pending).Select(h => (DateTimeOffset?)h.oldest).Min(),
                    failed24h = hooks.Where(h => h.status == WebhookDeliveryStatus.Failed).Sum(h => h.n),
                },
                storage = new
                {
                    bytes = files.Sum(f => f.bytes), files = files.Sum(f => f.files),
                    largest = top.Select(t => new { t.tenantId, organisation = names.GetValueOrDefault(t.tenantId), t.bytes, t.files }),
                },
                backup = ReadBackupStatus(config, now),
            });
        }).Need(PlatformPermissions.MonitorRead);

        // Pausing a job is a control, not monitoring: platform administrators only, and audited.
        g.MapPost("/jobs/{job}/{action:regex(^(pause|resume)$)}", async (string job, string action, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            if (!JobMonitor.Known.ContainsKey(job)) throw new DomainException($"There is no background job '{job}'.", "VALIDATION");
            var row = await RowAsync(db, ct);
            var paused = (row.PausedJobs ?? []).ToHashSet();
            var changed = action == "pause" ? paused.Add(job) : paused.Remove(job);
            if (changed)
            {
                row.PausedJobs = paused.Order().ToList();
                OperatorAudit(db, ctx, $"platform.job.{(action == "pause" ? "paused" : "resumed")}", new { job });
                await db.SaveChangesAsync(ct);
                settings.Invalidate();
            }
            return Results.Ok(new { job, paused = paused.Contains(job) });
        }).Need(PlatformPermissions.ConfigManage);
    }

    /// <summary>
    /// The backup service writes status.json after each success and last-failure after a failure into the backup folder,
    /// which the app reads (read-only) from Backup:StatusDirectory. A day and a bit without a success is worth a look.
    /// </summary>
    public static object ReadBackupStatus(IConfiguration config, DateTimeOffset now)
    {
        var dir = config["Backup:StatusDirectory"];
        if (string.IsNullOrWhiteSpace(dir)) return new { configured = false };
        try
        {
            var status = Path.Combine(dir, "status.json");
            JsonElement? last = File.Exists(status) ? JsonDocument.Parse(File.ReadAllText(status)).RootElement.Clone() : null;
            var failure = Path.Combine(dir, "last-failure");
            DateTimeOffset? failedAt = File.Exists(failure) && DateTimeOffset.TryParse(File.ReadAllText(failure).Trim(), out var f) ? f : null;
            DateTimeOffset? succeededAt = last is { } l && l.TryGetProperty("lastSuccessAt", out var p) && DateTimeOffset.TryParse(p.GetString(), out var s) ? s : null;
            return new
            {
                configured = true, lastSuccessAt = succeededAt, lastFailureAt = failedAt,
                file = last?.TryGetProperty("file", out var fl) == true ? fl.GetString() : null,
                sizeBytes = last?.TryGetProperty("sizeBytes", out var sz) == true ? sz.GetInt64() : (long?)null,
                encrypted = last?.TryGetProperty("encrypted", out var en) == true && en.GetBoolean(),
                overdue = succeededAt is null || now - succeededAt > TimeSpan.FromHours(26),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new { configured = true, error = "The backup status file couldn't be read." };
        }
    }
}
