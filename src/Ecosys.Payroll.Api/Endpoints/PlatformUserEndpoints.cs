using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

/// <summary>
/// Users and licences across organisations: seat use against limits, accounts gone quiet, accounts without an
/// authenticator, and sign-in trouble. Counts only: never names, emails or anything an organisation holds about people.
/// </summary>
public static partial class PlatformEndpoints
{
    /// <summary>Sign-in events that suggest someone is guessing passwords or codes.</summary>
    private static readonly string[] FailedSignIns = ["auth.login.failed", "auth.mfa.failed", "auth.password.reset.mfa_failed"];
    private static readonly string[] Lockouts = ["auth.locked", "auth.login.locked"];

    private static void MapUsers(this RouteGroupBuilder g)
    {
        g.MapGet("/users", async (PayrollDbContext db, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null)
                .Select(t => new { t.Id, t.Name, t.Slug, t.IsActive }).ToListAsync(ct);
            var ids = tenants.Select(t => t.Id).ToList();
            var users = await db.Users.Where(u => ids.Contains(u.TenantId))
                .Select(u => new { u.TenantId, u.Roles, u.IsActive, u.LastLoginAt, u.MfaEnabled, u.LockedUntil }).ToListAsync(ct);
            var signIns = await db.PayrollAuditLogs.Where(a => ids.Contains(a.TenantId) && a.OccurredAt > now.AddDays(-7) && (FailedSignIns.Contains(a.Action) || Lockouts.Contains(a.Action)))
                .Select(a => new { a.TenantId, a.Action, a.OccurredAt }).ToListAsync(ct);
            var subs = await db.Subscriptions.Where(s => ids.Contains(s.TenantId)).ToDictionaryAsync(s => s.TenantId, ct);
            var plans = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, ct);

            var rows = tenants.Select(t =>
            {
                var mine = users.Where(u => u.TenantId == t.Id).ToList();
                var active = mine.Where(u => u.IsActive).ToList();
                var staff = active.Where(u => u.Roles.Any(r => r != Roles.Employee)).ToList();
                var events = signIns.Where(e => e.TenantId == t.Id).ToList();
                var sub = subs.GetValueOrDefault(t.Id);
                return new
                {
                    t.Id, t.Name, t.Slug, signInBlocked = !t.IsActive, managed = sub is null,
                    staffAccounts = staff.Count,
                    staffLimit = sub is null ? null : sub.MaxUsersOverride ?? plans[sub.PlanId].MaxUsers,
                    selfServiceAccounts = active.Count - staff.Count,
                    deactivated = mine.Count - active.Count,
                    signedInLast30Days = active.Count(u => u.LastLoginAt > now.AddDays(-30)),
                    // Staff who haven't signed in for 90 days (or ever): candidates to deactivate and free a seat.
                    dormantStaff = staff.Count(u => u.LastLoginAt is null || u.LastLoginAt < now.AddDays(-90)),
                    staffWithoutAuthenticator = staff.Count(u => !u.MfaEnabled),
                    lockedNow = active.Count(u => u.LockedUntil > now),
                    failedSignIns24h = events.Count(e => FailedSignIns.Contains(e.Action) && e.OccurredAt > now.AddDays(-1)),
                    lockouts7d = events.Count(e => Lockouts.Contains(e.Action)),
                };
            }).OrderByDescending(r => r.failedSignIns24h + r.lockedNow).ThenBy(r => r.Name).ToList();

            return Results.Ok(new
            {
                totals = new
                {
                    staffAccounts = rows.Sum(r => r.staffAccounts), selfServiceAccounts = rows.Sum(r => r.selfServiceAccounts),
                    signedInLast30Days = rows.Sum(r => r.signedInLast30Days), staffWithoutAuthenticator = rows.Sum(r => r.staffWithoutAuthenticator),
                    failedSignIns24h = rows.Sum(r => r.failedSignIns24h), lockedNow = rows.Sum(r => r.lockedNow),
                    atStaffLimit = rows.Count(r => r.staffLimit is { } l && r.staffAccounts >= l),
                },
                organisations = rows,
            });
        }).Need(PlatformPermissions.TenantsRead);
    }
}
