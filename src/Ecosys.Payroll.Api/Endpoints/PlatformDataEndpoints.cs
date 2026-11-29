using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record ScheduleDeletionBody(Guid TenantId, string Reason);
public sealed record RestoreRequestBody(Guid TenantId, string Reason, DateTimeOffset? RestorePoint);
public sealed record RestoreUpdateBody(RestoreStatus Status, string? Notes);

/// <summary>Backup and data management: retention, the deletion workflow, restore requests and backup status.</summary>
public static partial class PlatformEndpoints
{
    private static void MapDataManagement(this RouteGroupBuilder g)
    {
        g.MapGet("/data", async (PayrollDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var retention = await RetentionDaysAsync(db, ct);
            var today = BusinessClock.Today();
            var open = await db.DeletionRequests.Where(d => d.Status == DeletionStatus.Scheduled).Select(d => d.OrganisationId).ToListAsync(ct);
            var archived = await db.Tenants.Where(t => t.ArchivedAt != null && t.DataDeletedAt == null && t.Slug != PlatformAdminProvisioner.PlatformSlug).ToListAsync(ct);
            var subs = await db.Subscriptions.ToDictionaryAsync(s => s.TenantId, ct);
            var past = archived.Select(t => new { t, from = LeftOn(t, subs.GetValueOrDefault(t.Id)) })
                .Select(x => new { x.t.Id, x.t.Name, x.t.Slug, x.t.ArchivedAt, leftOn = x.from, eligibleOn = x.from?.AddDays(retention), scheduled = open.Contains(x.t.Id) })
                .OrderBy(x => x.eligibleOn).ToList();
            return Results.Ok(new
            {
                retentionDays = retention, noticeDays = DataRetention.NoticeDays,
                archived = past.Select(x => new { x.Id, x.Name, x.Slug, x.ArchivedAt, x.leftOn, x.eligibleOn, eligible = x.eligibleOn is { } e && e <= today, x.scheduled }),
                deletions = await db.DeletionRequests.OrderByDescending(d => d.CreatedAt).Take(100).ToListAsync(ct),
                restores = await db.RestoreRequests.OrderByDescending(r => r.CreatedAt).Take(100).ToListAsync(ct),
                backup = ReadBackupStatus(config, DateTimeOffset.UtcNow),
                kept = TenantDeletionService.Retained.Select(t => t.Name),
            });
        }).Need(PlatformPermissions.DataManage);

        g.MapPost("/data/deletions", async (ScheduleDeletionBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, b.TenantId, ct);
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give the reason (e.g. the cancellation and the retention policy).", "VALIDATION");
            if (!t.IsArchived) throw new InvalidStateException("Archive the organisation first: nobody should be able to sign in while it is deleted.");
            if (t.DataDeletedAt is not null) throw new InvalidStateException("This organisation's data has already been deleted.");
            if (await db.DeletionRequests.AnyAsync(d => d.OrganisationId == t.Id && d.Status == DeletionStatus.Scheduled, ct)) throw new InvalidStateException("A deletion is already scheduled.");
            var retention = await RetentionDaysAsync(db, ct);
            var left = LeftOn(t, await db.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == t.Id, ct))
                ?? throw new InvalidStateException("Only an organisation whose subscription was cancelled, or an operator-managed one that was archived, can be deleted.");
            var today = BusinessClock.Today();
            if (left.AddDays(retention) > today) throw new InvalidStateException($"Records are kept for {retention} days after an organisation leaves: deletion can be scheduled from {left.AddDays(retention):d MMM yyyy}.");

            var d = new DeletionRequest
            {
                OrganisationId = t.Id, OrganisationName = t.Name, OrganisationSlug = t.Slug, Reason = b.Reason.Trim(), Status = DeletionStatus.Scheduled,
                RequestedById = ctx.UserId, RequestedByName = ctx.UserName, NoticeSentAt = DateTimeOffset.UtcNow, EarliestOn = today.AddDays(DataRetention.NoticeDays),
            };
            db.DeletionRequests.Add(d);
            // Tell the administrators while their accounts still exist, so they can ask for an export.
            var admins = (await db.Users.Where(u => u.TenantId == t.Id && u.IsActive).ToListAsync(ct)).Where(u => u.Roles.Contains(Roles.TenantAdministrator));
            foreach (var a in admins)
                notify.Enqueue(NotificationChannel.Email, a.Email, a.DisplayName, "data.deletion.notice", $"{t.Name}'s records will be deleted from Ecosys",
                    $"{t.Name} left Ecosys Payroll, and its records will be permanently deleted on or after {d.EarliestOn:d MMMM yyyy}. If you need a copy of your payroll and employee records first, reply to this email or contact Ecosys support before then. Subscription invoices are kept for tax purposes.",
                    nameof(DeletionRequest), d.Id, t.Id);
            OperatorAudit(db, ctx, "platform.data.deletion_scheduled", new { organisation = t.Name, t.Slug, d.EarliestOn, d.Reason });
            await db.SaveChangesAsync(ct);
            return Results.Ok(d);
        }).Need(PlatformPermissions.DataManage);

        g.MapPost("/data/deletions/{id:guid}/cancel", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var d = await db.DeletionRequests.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(DeletionRequest), id);
            if (d.Status != DeletionStatus.Scheduled) throw new InvalidStateException("Only a scheduled deletion can be cancelled.");
            d.Status = DeletionStatus.Cancelled; d.CancelledByName = ctx.UserName;
            OperatorAudit(db, ctx, "platform.data.deletion_cancelled", new { organisation = d.OrganisationName });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.DataManage);

        // The irreversible step: a second platform administrator, after the notice period.
        g.MapPost("/data/deletions/{id:guid}/approve", async (Guid id, ITenantContext ctx, PayrollDbContext db, TenantDeletionService deletion, EntitlementCache cache, CancellationToken ct) =>
        {
            var d = await db.DeletionRequests.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(DeletionRequest), id);
            if (d.Status != DeletionStatus.Scheduled) throw new InvalidStateException("This deletion isn't waiting for approval.");
            if (d.RequestedById == ctx.UserId) throw new ForbiddenException("A different platform administrator must carry out a deletion you scheduled.");
            if (BusinessClock.Today() < d.EarliestOn) throw new InvalidStateException($"The organisation was given notice until {d.EarliestOn:d MMM yyyy}.");
            var t = await db.Tenants.FirstAsync(x => x.Id == d.OrganisationId, ct);
            if (!t.IsArchived) throw new InvalidStateException("The organisation has been restored since this was scheduled.");

            await deletion.PurgeAsync(t.Id, async deleted =>
            {
                d.Status = DeletionStatus.Completed; d.ApprovedById = ctx.UserId; d.ApprovedByName = ctx.UserName; d.CompletedAt = DateTimeOffset.UtcNow;
                var kept = new
                {
                    invoices = await db.SubscriptionInvoices.CountAsync(i => i.TenantId == t.Id, ct),
                    payments = await db.SubscriptionPayments.CountAsync(p => p.TenantId == t.Id, ct),
                };
                d.Summary = System.Text.Json.JsonSerializer.Serialize(new { deleted, kept });
                t.DataDeletedAt = d.CompletedAt; t.IsActive = false;
                OperatorAudit(db, ctx, "platform.data.deleted", new { organisation = t.Name, t.Slug, rows = deleted.Values.Sum(), kept });
                await db.SaveChangesAsync(ct);
            }, ct);
            cache.Invalidate(t.Id);
            return Results.Ok(d);
        }).Need(PlatformPermissions.DataDelete);

        g.MapPost("/data/restores", async (RestoreRequestBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await CustomerAsync(db, b.TenantId, ct);
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Say what needs restoring and why.", "VALIDATION");
            var r = new RestoreRequest { OrganisationId = t.Id, OrganisationName = t.Name, Reason = b.Reason.Trim(), RestorePoint = b.RestorePoint, Status = RestoreStatus.Requested, RequestedByName = ctx.UserName };
            db.RestoreRequests.Add(r);
            OperatorAudit(db, ctx, "platform.data.restore_requested", new { organisation = t.Name, r.RestorePoint, r.Reason });
            await db.SaveChangesAsync(ct);
            return Results.Ok(r);
        }).Need(PlatformPermissions.DataManage);

        g.MapPut("/data/restores/{id:guid}", async (Guid id, RestoreUpdateBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var r = await db.RestoreRequests.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(RestoreRequest), id);
            r.Status = b.Status; r.HandledByName = ctx.UserName; r.Notes = string.IsNullOrWhiteSpace(b.Notes) ? r.Notes : b.Notes.Trim();
            if (b.Status is RestoreStatus.Completed or RestoreStatus.Rejected) r.CompletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, "platform.data.restore_updated", new { organisation = r.OrganisationName, status = r.Status.ToString(), r.Notes });
            await db.SaveChangesAsync(ct);
            return Results.Ok(r);
        }).Need(PlatformPermissions.DataManage);
    }

    /// <summary>When the organisation left: its subscription's cancellation, or for an operator-managed one, its archiving.</summary>
    private static DateOnly? LeftOn(Tenant t, Subscription? sub) =>
        sub is null ? t.ArchivedAt is { } a ? DateOnly.FromDateTime(BusinessClock.ToLocal(a).DateTime) : null
        : sub.Status == SubscriptionStatus.Cancelled && sub.CancelledAt is { } c ? DateOnly.FromDateTime(BusinessClock.ToLocal(c).DateTime) : null;

    private static async Task<int> RetentionDaysAsync(PayrollDbContext db, CancellationToken ct) =>
        await db.PlatformSettings.Where(s => s.Id == PlatformSettings.SingletonId).Select(s => s.DataRetentionDays).FirstOrDefaultAsync(ct) ?? DataRetention.DefaultDays;
}
