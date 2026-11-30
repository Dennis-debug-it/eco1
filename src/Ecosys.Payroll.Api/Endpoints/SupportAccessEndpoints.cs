using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record SupportAccessRequestBody(string Reason, SupportAccessScope Scope, bool IncludesPay, int Minutes, bool BreakGlass = false);
public sealed record SupportDecisionBody(string? Note);

/// <summary>
/// Support access, operator side: ask an organisation for time-limited access, open it in an emergency, and start a
/// session once approved. Everything is recorded in the customer's own audit log.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapOperatorSupportAccess(this RouteGroupBuilder g)
    {
        g.MapGet("/tenants/{id:guid}/support-access", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
        {
            await CustomerAsync(db, id, ct);
            var now = DateTimeOffset.UtcNow;
            var grants = await db.SupportAccessGrants.Where(x => x.TenantId == id).OrderByDescending(x => x.CreatedAt).Take(50).ToListAsync(ct);
            return Results.Ok(grants.Select(x => SupportView(x, now)));
        }).Need(PlatformPermissions.SupportRequest);

        g.MapPost("/tenants/{id:guid}/support-access", async (Guid id, SupportAccessRequestBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, IConfiguration config, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, id, ct);
            if (t.IsArchived) throw new InvalidStateException("The organisation is archived.");
            if (b.BreakGlass && !ctx.Has(PlatformPermissions.SupportBreakGlass)) throw new ForbiddenException("Only a platform administrator can open access without the organisation's approval.");
            if (string.IsNullOrWhiteSpace(b.Reason) || b.Reason.Trim().Length < 10) throw new DomainException("Say what you need to do and why, so the organisation can decide (at least a sentence).", "VALIDATION");
            if (b.Minutes is < 15 or > SupportAccess.MaxMinutes) throw new DomainException($"Ask for between 15 and {SupportAccess.MaxMinutes} minutes.", "VALIDATION");
            if (config["Auth:Mode"] == "Ecosys") throw new InvalidStateException("Support sessions aren't available when sign-in goes through the shared Ecosys identity service.");
            var now = DateTimeOffset.UtcNow;
            var grant = new SupportAccessGrant
            {
                TenantId = id, OperatorUserId = ctx.RequireUser(), OperatorName = ctx.UserName ?? "Ecosys support", Reason = b.Reason.Trim(), Scope = b.Scope,
                IncludesPay = b.IncludesPay, Minutes = b.Minutes, Status = SupportAccessStatus.Requested, BreakGlass = b.BreakGlass,
            };
            if (b.BreakGlass)
            {
                grant.Status = SupportAccessStatus.Approved; grant.DecidedAt = now; grant.DecidedById = ctx.UserId; grant.DecidedByName = $"{ctx.UserName} (emergency access)";
                grant.ExpiresAt = now.AddMinutes(b.Minutes);
            }
            db.SupportAccessGrants.Add(grant);
            TenantAudit(db, ctx, id, b.BreakGlass ? "support.access.breakglass" : "support.access.requested",
                new { grant.Id, grant.Reason, scope = grant.Scope.ToString(), grant.IncludesPay, grant.Minutes });

            var admins = (await db.Users.Where(u => u.TenantId == id && u.IsActive).ToListAsync(ct)).Where(u => u.Roles.Contains(Roles.TenantAdministrator));
            var what = $"{(grant.Scope == SupportAccessScope.ReadOnly ? "read-only" : "read and change")} access for {grant.Minutes} minutes{(grant.IncludesPay ? ", including pay figures" : ", without pay figures")}";
            foreach (var a in admins)
                notify.Enqueue(NotificationChannel.Email, a.Email, a.DisplayName, b.BreakGlass ? "support.access.breakglass" : "support.access.requested",
                    b.BreakGlass ? $"Ecosys support opened emergency access to {t.Name}" : $"Ecosys support asks for access to {t.Name}",
                    b.BreakGlass
                        ? $"{grant.OperatorName} at Ecosys opened {what} without waiting for approval, because: {grant.Reason}. Every action is recorded in your audit log. You can end it now under Settings → Support access. If you didn't expect this, end it and contact Ecosys."
                        : $"{grant.OperatorName} at Ecosys asks for {what}, because: {grant.Reason}. Approve or refuse it under Settings → Support access. Nothing happens unless an administrator approves it, and you can end it at any time.",
                    nameof(SupportAccessGrant), grant.Id, id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(SupportView(grant, now));
        }).Need(PlatformPermissions.SupportRequest);

        // A token for this tab only, valid until the grant ends. Only the operator the grant names can start it.
        g.MapPost("/support-access/{grantId:guid}/session", async (Guid grantId, HttpContext http, ITenantContext ctx, PayrollDbContext db, TokenService tokens, CancellationToken ct) =>
        {
            var grant = await db.SupportAccessGrants.FirstOrDefaultAsync(x => x.Id == grantId, ct) ?? throw new NotFoundException(nameof(SupportAccessGrant), grantId);
            if (grant.OperatorUserId != ctx.UserId) throw new ForbiddenException("Only the operator who asked for this access can use it.");
            if (!grant.IsLive(DateTimeOffset.UtcNow)) throw new InvalidStateException(grant.Status == SupportAccessStatus.Requested ? "The organisation hasn't approved this yet." : "This access has ended.");
            var op = await db.Users.FirstAsync(u => u.Id == grant.OperatorUserId, ct);
            var customer = await db.Tenants.FirstAsync(t => t.Id == grant.TenantId, ct);
            if (!customer.IsActive) throw new InvalidStateException("Sign-in to this organisation is blocked.");
            var mfa = http.User.FindFirst(ClaimNames.AuthMethod)?.Value == "mfa";
            var (token, expires) = tokens.IssueSupport(op, customer, grant, mfa);
            TenantAudit(db, ctx, grant.TenantId, "support.session.started", new { grant.Id });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { token, expiresAt = expires });
        }).Need(PlatformPermissions.SupportRequest);

        g.MapPost("/support-access/{grantId:guid}/end", async (Guid grantId, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var grant = await db.SupportAccessGrants.FirstOrDefaultAsync(x => x.Id == grantId, ct) ?? throw new NotFoundException(nameof(SupportAccessGrant), grantId);
            EndGrant(grant, ctx.UserName);
            TenantAudit(db, ctx, grant.TenantId, "support.access.ended", new { grant.Id, by = "operator" });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.SupportRequest);
    }

    internal static object SupportView(SupportAccessGrant x, DateTimeOffset now) => new
    {
        x.Id, x.TenantId, x.OperatorUserId, x.OperatorName, x.Reason, scope = x.Scope.ToString(), x.IncludesPay, x.Minutes, x.BreakGlass, x.CreatedAt,
        status = x.Status == SupportAccessStatus.Requested && now - x.CreatedAt > SupportAccess.RequestValidFor ? "Lapsed"
            : x.Status == SupportAccessStatus.Approved && !x.IsLive(now) && x.EndedAt is null ? "Expired" : x.Status.ToString(),
        live = x.IsLive(now), x.DecidedByName, x.DecidedAt, x.DecisionNote, x.ExpiresAt, x.EndedAt, x.EndedByName,
    };

    internal static void EndGrant(SupportAccessGrant grant, string? by)
    {
        if (grant.Status is SupportAccessStatus.Denied or SupportAccessStatus.Ended) throw new InvalidStateException("This access has already ended.");
        grant.Status = SupportAccessStatus.Ended; grant.EndedAt = DateTimeOffset.UtcNow; grant.EndedByName = by;
    }
}

/// <summary>Support access, customer side: the organisation's administrators decide, watch and end it.</summary>
public static class SupportAccessEndpoints
{
    public static void MapSupportAccess(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/support-access").RequireAuthorization();

        g.MapGet("", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            ctx.Require(Permissions.SupportApprove);
            var now = DateTimeOffset.UtcNow;
            var grants = await db.SupportAccessGrants.OrderByDescending(x => x.CreatedAt).Take(50).ToListAsync(ct);
            var ids = grants.Select(x => x.Id).ToList();
            var actions = await db.PayrollAuditLogs.Where(a => a.Action == "support.request" && a.EntityId != null && ids.Contains(a.EntityId.Value))
                .GroupBy(a => a.EntityId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key!.Value, x => x.n, ct);
            return Results.Ok(grants.Select(x => new { grant = PlatformEndpoints.SupportView(x, now), requests = actions.GetValueOrDefault(x.Id) }));
        });

        g.MapPost("/{id:guid}/approve", async (Guid id, SupportDecisionBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.SupportApprove);
            var grant = await db.SupportAccessGrants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportAccessGrant), id);
            if (grant.Status != SupportAccessStatus.Requested) throw new InvalidStateException("This request has already been decided.");
            if (DateTimeOffset.UtcNow - grant.CreatedAt > SupportAccess.RequestValidFor) throw new InvalidStateException("This request is more than three days old. Ask Ecosys support to request access again.");
            if (grant.IncludesPay) ctx.Require(Permissions.SalaryRead); // nobody grants sight of pay they can't see themselves
            var now = DateTimeOffset.UtcNow;
            grant.Status = SupportAccessStatus.Approved; grant.DecidedAt = now; grant.DecidedById = ctx.UserId; grant.DecidedByName = ctx.UserName; grant.DecisionNote = b.Note?.Trim();
            grant.ExpiresAt = now.AddMinutes(grant.Minutes);
            audit.Record("support.access.approved", nameof(SupportAccessGrant), grant.Id, new { grant.ExpiresAt, note = grant.DecisionNote });
            await NotifyOperatorAsync(db, notify, grant, "approved", ct);
            await db.SaveChangesAsync(ct);
            return Results.Ok(PlatformEndpoints.SupportView(grant, now));
        });

        g.MapPost("/{id:guid}/deny", async (Guid id, SupportDecisionBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.SupportApprove);
            var grant = await db.SupportAccessGrants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportAccessGrant), id);
            if (grant.Status != SupportAccessStatus.Requested) throw new InvalidStateException("This request has already been decided.");
            grant.Status = SupportAccessStatus.Denied; grant.DecidedAt = DateTimeOffset.UtcNow; grant.DecidedById = ctx.UserId; grant.DecidedByName = ctx.UserName; grant.DecisionNote = b.Note?.Trim();
            audit.Record("support.access.denied", nameof(SupportAccessGrant), grant.Id, new { note = grant.DecisionNote });
            await NotifyOperatorAsync(db, notify, grant, "refused", ct);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        g.MapPost("/{id:guid}/end", async (Guid id, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.SupportApprove);
            var grant = await db.SupportAccessGrants.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportAccessGrant), id);
            PlatformEndpoints.EndGrant(grant, ctx.UserName);
            audit.Record("support.access.ended", nameof(SupportAccessGrant), grant.Id, new { by = "organisation" });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // The operator ending their own session from the banner.
        g.MapPost("/current/end", async (ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            if (ctx.SupportGrantId is not { } id) throw new InvalidStateException("This isn't a support session.");
            var grant = await db.SupportAccessGrants.FirstAsync(x => x.Id == id, ct);
            PlatformEndpoints.EndGrant(grant, grant.OperatorName);
            audit.Record("support.access.ended", nameof(SupportAccessGrant), grant.Id, new { by = "operator" });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static async Task NotifyOperatorAsync(PayrollDbContext db, NotificationService notify, SupportAccessGrant grant, string outcome, CancellationToken ct)
    {
        // The operator lives in the platform organisation: only these two lookups cross organisations.
        User? op; string org;
        using (db.SuppressTenantIsolation())
        {
            op = await db.Users.FirstOrDefaultAsync(u => u.Id == grant.OperatorUserId, ct);
            org = await db.Tenants.Where(t => t.Id == grant.TenantId).Select(t => t.Name).FirstAsync(ct);
        }
        {
            if (op is null) return;
            notify.Enqueue(NotificationChannel.Email, op.Email, op.DisplayName, $"support.access.{outcome}", $"{org} {outcome} your support access request",
                outcome == "approved"
                    ? $"{org} approved your request ({grant.Reason}). Open the session from the organisation's page in the operator console before {grant.ExpiresAt:HH:mm} UTC."
                    : $"{org} refused your request ({grant.Reason}).{(string.IsNullOrWhiteSpace(grant.DecisionNote) ? "" : $" Their note: {grant.DecisionNote}")}",
                // Filed under the customer's organisation, where the grant lives: a request there can't write to the platform's.
                nameof(SupportAccessGrant), grant.Id, grant.TenantId);
        }
    }
}
