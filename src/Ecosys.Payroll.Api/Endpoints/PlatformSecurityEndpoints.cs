using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary>
/// Security and audit for the platform itself: everything operators did in any organisation, operator sign-ins, and
/// signs of password guessing. Platform administrators only. Organisations keep their own audit log for their own staff.
/// </summary>
public static partial class PlatformEndpoints
{
    private sealed record AuditRow(DateTimeOffset OccurredAt, string Organisation, Guid? TenantId, string? Actor, string Action, string EntityType, string? Details, string? IpAddress);

    private static void MapSecurity(this RouteGroupBuilder g)
    {
        // Operator actions wherever they were recorded, plus platform-level changes. Sign-ins are on the security view.
        g.MapGet("/audit", async (DateOnly? from, DateOnly? to, string? action, string? actor, Guid? tenantId, string? format, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var platformId = ctx.RequireTenant();
            var operators = db.Users.Where(u => u.TenantId == platformId).Select(u => (Guid?)u.Id);
            var q = db.PayrollAuditLogs.Where(a => (operators.Contains(a.ActorId) || a.TenantId == platformId || a.TenantId == Guid.Empty) && !a.Action.StartsWith("auth."));
            if (from is { } f) q = q.Where(a => a.OccurredAt >= new DateTimeOffset(f.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
            if (to is { } t) q = q.Where(a => a.OccurredAt < new DateTimeOffset(t.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
            if (!string.IsNullOrWhiteSpace(action)) q = q.Where(a => a.Action.StartsWith(action.Trim()));
            if (!string.IsNullOrWhiteSpace(actor)) q = q.Where(a => a.ActorName != null && a.ActorName.ToLower().Contains(actor.Trim().ToLower()));
            if (tenantId is { } tid) q = q.Where(a => a.TenantId == tid);
            var raw = await q.OrderByDescending(a => a.OccurredAt).Take(2000).ToListAsync(ct);
            var ids = raw.Select(r => r.TenantId).Distinct().ToList();
            var names = await db.Tenants.Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Slug == PlatformAdminProvisioner.PlatformSlug ? "Platform" : x.Name, ct);
            var rows = raw.Select(a => new AuditRow(a.OccurredAt, names.GetValueOrDefault(a.TenantId) ?? "Platform", names.ContainsKey(a.TenantId) && names[a.TenantId] != "Platform" ? a.TenantId : null,
                a.ActorName, a.Action, a.EntityType, a.Details, a.IpAddress)).ToList();

            if (TabularExport.Parse(format) is not { } fmt) return Results.Ok(rows.Take(500));
            var file = TabularExport.Build(fmt, "Operator audit", $"{from?.ToString("d MMM yyyy") ?? "All time"} – {to?.ToString("d MMM yyyy") ?? "today"}", "operator-audit", rows,
            [
                new("When (UTC)", r => r.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss")), new("Organisation", r => r.Organisation), new("Operator", r => r.Actor),
                new("Action", r => r.Action), new("Record", r => r.EntityType), new("Details", r => r.Details), new("IP address", r => r.IpAddress),
            ]);
            // Exporting the audit trail is itself audited.
            db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = platformId, ActorId = ctx.UserId, ActorName = ctx.UserName, Action = "platform.audit.exported", EntityType = "Audit", IpAddress = ctx.IpAddress,
                Details = System.Text.Json.JsonSerializer.Serialize(new { from, to, action, actor, tenantId, format = fmt.ToString(), rows = rows.Count }) });
            await db.SaveChangesAsync(ct);
            return Results.File(file.Content, file.ContentType, file.FileName);
        }).Need(PlatformPermissions.AuditRead);

        g.MapGet("/security", async (ITenantContext ctx, PayrollDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var platformId = ctx.RequireTenant();
            var now = DateTimeOffset.UtcNow;
            var operators = await db.Users.Where(u => u.TenantId == platformId).ToListAsync(ct);
            var signIns = await db.PayrollAuditLogs.Where(a => a.TenantId == platformId && a.Action.StartsWith("auth.")).OrderByDescending(a => a.OccurredAt).Take(100)
                .Select(a => new { a.OccurredAt, a.ActorName, a.Action, a.IpAddress }).ToListAsync(ct);
            var dayAgo = now.AddDays(-1);
            var customerFailures = await db.PayrollAuditLogs.Where(a => a.TenantId != platformId && a.OccurredAt > dayAgo && FailedSignIns.Contains(a.Action))
                .GroupBy(a => a.TenantId).Select(x => new { tenantId = x.Key, n = x.Count() }).OrderByDescending(x => x.n).Take(10).ToListAsync(ct);
            var ids = customerFailures.Select(x => x.tenantId).ToList();
            var names = await db.Tenants.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
            var active = operators.Where(o => o.IsActive).ToList();
            return Results.Ok(new
            {
                operators = new
                {
                    active = active.Count,
                    withoutAuthenticator = active.Where(o => !o.MfaEnabled).Select(o => new { o.Id, o.DisplayName, o.Email }),
                    lockedNow = active.Where(o => o.LockedUntil > now).Select(o => new { o.Id, o.DisplayName, o.LockedUntil }),
                    // Nobody has signed in for 90 days: an account nobody uses is one nobody would notice being used.
                    dormant = active.Where(o => o.LastLoginAt is null || o.LastLoginAt < now.AddDays(-90)).Select(o => new { o.Id, o.DisplayName, o.LastLoginAt }),
                },
                operatorFailedSignIns24h = signIns.Count(s => s.OccurredAt > dayAgo && FailedSignIns.Contains(s.Action)),
                operatorSignIns = signIns,
                customerFailedSignIns24h = customerFailures.Select(x => new { x.tenantId, organisation = names.GetValueOrDefault(x.tenantId), count = x.n }),
                // Operator roles are privileged: when this is on, no operator reaches the console without an authenticator code.
                mfaRequiredForOperators = config.GetValue("Auth:RequireMfaForPrivilegedRoles", true),
            });
        }).Need(PlatformPermissions.AuditRead);
    }
}
