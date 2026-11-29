using System.Text.Json;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record FeatureRolloutBody(int Percentage, List<Guid>? IncludeTenantIds, List<Guid>? ExcludeTenantIds);
public sealed record FeatureRollbackBody(string Reason);

/// <summary>Gradual rollouts: a percentage of organisations, pilots always in, some always out, and an instant rollback.</summary>
public static partial class PlatformEndpoints
{
    private static void MapFeatureFlags(this RouteGroupBuilder g)
    {
        g.MapGet("/feature-flags", async (PayrollDbContext db, FeatureFlags flags, CancellationToken ct) =>
        {
            var states = await db.FeatureFlags.AsNoTracking().ToDictionaryAsync(f => f.Key, ct);
            var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null).Select(t => new { t.Id, t.Name }).ToListAsync(ct);
            var names = tenants.ToDictionary(t => t.Id, t => t.Name);
            return Results.Ok(FeatureFlagCatalog.All.Select(f =>
            {
                var s = states.GetValueOrDefault(f.Key);
                return new
                {
                    f.Key, f.Name, f.Description, f.DefaultOn,
                    state = s is null ? "Default" : s.RolledBack ? "RolledBack" : "RollingOut",
                    percentage = s?.Percentage ?? (f.DefaultOn ? 100 : 0),
                    include = (s?.IncludeTenantIds ?? []).Select(id => new { id, name = names.GetValueOrDefault(id, "(archived)") }),
                    exclude = (s?.ExcludeTenantIds ?? []).Select(id => new { id, name = names.GetValueOrDefault(id, "(archived)") }),
                    onFor = tenants.Count(t => FeatureFlagCatalog.IsOn(f, s, t.Id)), organisations = tenants.Count,
                    s?.RollbackReason, s?.RolledBackAt, s?.RolledBackByName, s?.ChangedByName, s?.ChangedAt,
                };
            }));
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPut("/feature-flags/{key}", async (string key, FeatureRolloutBody b, ITenantContext ctx, PayrollDbContext db, FeatureFlags flags, CancellationToken ct) =>
        {
            if (FeatureFlagCatalog.Find(key) is not { } flag) return Results.NotFound();
            if (b.Percentage is < 0 or > 100) throw new DomainException("Roll out to 0 to 100% of organisations.", "VALIDATION");
            var include = (b.IncludeTenantIds ?? []).Distinct().ToList();
            var exclude = (b.ExcludeTenantIds ?? []).Distinct().ToList();
            if (include.Intersect(exclude).Any()) throw new DomainException("An organisation can't be both always in and always out.", "VALIDATION");
            var all = include.Concat(exclude).ToList();
            if (await db.Tenants.CountAsync(t => all.Contains(t.Id) && t.Slug != PlatformAdminProvisioner.PlatformSlug, ct) != all.Count)
                throw new DomainException("Choose organisations that exist.", "VALIDATION");
            var s = await StateAsync(db, flag.Key, ct);
            var before = Rollout(s);
            s.Percentage = b.Percentage; s.IncludeTenantIds = include; s.ExcludeTenantIds = exclude;
            s.ChangedByName = ctx.UserName; s.ChangedAt = DateTimeOffset.UtcNow;
            FlagAudit(db, ctx, "platform.flag.updated", s, new { before, after = Rollout(s) });
            await db.SaveChangesAsync(ct);
            flags.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        // Off for every organisation at once (every server within 15 seconds), keeping the rollout to resume.
        g.MapPost("/feature-flags/{key}/rollback", async (string key, FeatureRollbackBody b, ITenantContext ctx, PayrollDbContext db, FeatureFlags flags, CancellationToken ct) =>
        {
            if (FeatureFlagCatalog.Find(key) is not { } flag) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Say why you are rolling it back.", "VALIDATION");
            var s = await StateAsync(db, flag.Key, ct);
            if (s.RolledBack) throw new InvalidStateException("It is already rolled back.");
            s.RolledBack = true; s.RollbackReason = b.Reason.Trim(); s.RolledBackAt = DateTimeOffset.UtcNow; s.RolledBackByName = ctx.UserName;
            s.ChangedByName = ctx.UserName; s.ChangedAt = DateTimeOffset.UtcNow;
            FlagAudit(db, ctx, "platform.flag.rolled_back", s, new { reason = s.RollbackReason, rollout = Rollout(s) });
            await db.SaveChangesAsync(ct);
            flags.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/feature-flags/{key}/resume", async (string key, ITenantContext ctx, PayrollDbContext db, FeatureFlags flags, CancellationToken ct) =>
        {
            if (FeatureFlagCatalog.Find(key) is not { } flag) return Results.NotFound();
            var s = await StateAsync(db, flag.Key, ct);
            if (!s.RolledBack) throw new InvalidStateException("It isn't rolled back.");
            s.RolledBack = false; s.RollbackReason = null; s.RolledBackAt = null; s.RolledBackByName = null;
            s.ChangedByName = ctx.UserName; s.ChangedAt = DateTimeOffset.UtcNow;
            FlagAudit(db, ctx, "platform.flag.resumed", s, new { rollout = Rollout(s) });
            await db.SaveChangesAsync(ct);
            flags.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);
    }

    /// <summary>The flag's row, created from its default the first time anyone changes it.</summary>
    private static async Task<FeatureFlag> StateAsync(PayrollDbContext db, string key, CancellationToken ct)
    {
        var s = await db.FeatureFlags.FirstOrDefaultAsync(f => f.Key == key, ct);
        if (s is not null) return s;
        s = new FeatureFlag { Key = key, Percentage = FeatureFlagCatalog.Find(key)!.DefaultOn ? 100 : 0 };
        db.FeatureFlags.Add(s);
        return s;
    }

    private static object Rollout(FeatureFlag s) => new { s.Percentage, include = s.IncludeTenantIds, exclude = s.ExcludeTenantIds, s.RolledBack };

    private static void FlagAudit(PayrollDbContext db, ITenantContext ctx, string action, FeatureFlag s, object details) =>
        db.PayrollAuditLogs.Add(new PayrollAuditLog
        {
            TenantId = ctx.RequireTenant(), ActorId = ctx.UserId, ActorName = ctx.UserName, Action = action, EntityType = nameof(FeatureFlag), EntityId = s.Id, IpAddress = ctx.IpAddress,
            Details = JsonSerializer.Serialize(new { flag = s.Key, details }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        });
}
