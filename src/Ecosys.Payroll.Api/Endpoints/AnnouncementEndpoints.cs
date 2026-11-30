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

public sealed record AnnouncementBody(string Title, string Body, AnnouncementKind Kind, AnnouncementAudience Audience, List<string>? PlanCodes, List<Guid>? TenantIds,
    bool AdministratorsOnly, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, bool EmailAdministrators);

/// <summary>Announcements, operator side: write a draft, publish it (emailing administrators if asked), withdraw it.</summary>
public static partial class PlatformEndpoints
{
    private static void MapOperatorAnnouncements(this RouteGroupBuilder g)
    {
        g.MapGet("/announcements", async (PayrollDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Announcements.OrderByDescending(a => a.CreatedAt).Take(200).ToListAsync(ct))).Need(PlatformPermissions.AnnouncementsManage);

        g.MapPost("/announcements", async (AnnouncementBody b, PayrollDbContext db, CancellationToken ct) =>
        {
            var a = new Announcement { Title = "", Body = "" };
            await ApplyAsync(a, b, db, ct);
            db.Announcements.Add(a);
            await db.SaveChangesAsync(ct);
            return Results.Ok(a);
        }).Need(PlatformPermissions.AnnouncementsManage);

        g.MapPut("/announcements/{id:guid}", async (Guid id, AnnouncementBody b, PayrollDbContext db, CancellationToken ct) =>
        {
            var a = await db.Announcements.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(Announcement), id);
            if (a.Status != AnnouncementStatus.Draft) throw new InvalidStateException("A published announcement can't be edited: withdraw it and publish a corrected one.");
            await ApplyAsync(a, b, db, ct);
            await db.SaveChangesAsync(ct);
            return Results.Ok(a);
        }).Need(PlatformPermissions.AnnouncementsManage);

        g.MapPost("/announcements/{id:guid}/publish", async (Guid id, ITenantContext ctx, PayrollDbContext db, NotificationService notify, CancellationToken ct) =>
        {
            var a = await db.Announcements.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(Announcement), id);
            if (a.Status != AnnouncementStatus.Draft) throw new InvalidStateException("Only a draft can be published.");
            a.Status = AnnouncementStatus.Published; a.PublishedAt = DateTimeOffset.UtcNow; a.PublishedBy = ctx.UserName;
            if (a.StartsAt < a.PublishedAt) a.StartsAt = a.PublishedAt.Value;
            if (a.EmailAdministrators)
            {
                // Each organisation's administrators, in that organisation's own outbox.
                var admins = await AudienceAdministratorsAsync(db, a, ct);
                foreach (var (tenantId, admin) in admins)
                    notify.Send(NotificationChannel.Email, admin.Email, admin.DisplayName, "platform.announcement", new Dictionary<string, string?>
                    {
                        ["title"] = a.Title, ["message"] = $"{a.Body}{(a.Kind == AnnouncementKind.Maintenance && a.EndsAt is { } end ? $" (until {BusinessClock.ToLocal(end):d MMM HH:mm} {BusinessClock.Abbreviation})" : "")}",
                    }, nameof(Announcement), a.Id, tenantId);
                a.EmailsQueued = admins.Count;
            }
            OperatorAudit(db, ctx, "platform.announcement.published", new { a.Id, a.Title, audience = a.Audience.ToString(), a.EmailsQueued });
            await db.SaveChangesAsync(ct);
            return Results.Ok(a);
        }).Need(PlatformPermissions.AnnouncementsManage);

        g.MapPost("/announcements/{id:guid}/withdraw", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var a = await db.Announcements.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(Announcement), id);
            if (a.Status == AnnouncementStatus.Draft) { a.IsDeleted = true; a.DeletedAt = DateTimeOffset.UtcNow; }
            else a.Status = AnnouncementStatus.Withdrawn;
            OperatorAudit(db, ctx, "platform.announcement.withdrawn", new { a.Id, a.Title });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.AnnouncementsManage);
    }

    private static async Task ApplyAsync(Announcement a, AnnouncementBody b, PayrollDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(b.Title) || b.Title.Trim().Length > 120) throw new DomainException("Give a title of up to 120 characters.", "VALIDATION");
        if (string.IsNullOrWhiteSpace(b.Body) || b.Body.Length > 4000) throw new DomainException("Write the message (up to 4,000 characters).", "VALIDATION");
        if (b.EndsAt is { } end && end <= (b.StartsAt ?? DateTimeOffset.UtcNow)) throw new DomainException("The end must be after the start.", "VALIDATION");
        var plans = (b.PlanCodes ?? []).Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        var tenants = (b.TenantIds ?? []).Distinct().ToList();
        if (b.Audience == AnnouncementAudience.Plans && (plans.Count == 0 || await db.Plans.CountAsync(p => plans.Contains(p.Code), ct) != plans.Count))
            throw new DomainException("Choose one or more existing plans.", "VALIDATION");
        if (b.Audience == AnnouncementAudience.Organisations && (tenants.Count == 0 || await db.Tenants.CountAsync(t => tenants.Contains(t.Id) && t.Slug != PlatformAdminProvisioner.PlatformSlug, ct) != tenants.Count))
            throw new DomainException("Choose one or more organisations.", "VALIDATION");
        a.Title = b.Title.Trim(); a.Body = b.Body.Trim(); a.Kind = b.Kind; a.Audience = b.Audience;
        a.PlanCodes = b.Audience == AnnouncementAudience.Plans ? plans : []; a.TenantIds = b.Audience == AnnouncementAudience.Organisations ? tenants : [];
        a.AdministratorsOnly = b.AdministratorsOnly; a.StartsAt = b.StartsAt ?? DateTimeOffset.UtcNow; a.EndsAt = b.EndsAt; a.EmailAdministrators = b.EmailAdministrators;
    }

    private static async Task<List<(Guid TenantId, User Admin)>> AudienceAdministratorsAsync(PayrollDbContext db, Announcement a, CancellationToken ct)
    {
        var plansById = await db.Plans.IgnoreQueryFilters().ToDictionaryAsync(p => p.Id, p => p.Code, ct);
        var subs = await db.Subscriptions.ToDictionaryAsync(s => s.TenantId, s => plansById[s.PlanId], ct);
        var tenants = await db.Tenants.Where(t => t.Slug != PlatformAdminProvisioner.PlatformSlug && t.ArchivedAt == null && t.IsActive).Select(t => t.Id).ToListAsync(ct);
        var reached = tenants.Where(t => a.Reaches(t, subs.GetValueOrDefault(t))).ToHashSet();
        var users = await db.Users.Where(u => reached.Contains(u.TenantId) && u.IsActive).ToListAsync(ct);
        return users.Where(u => u.Roles.Contains(Roles.TenantAdministrator)).Select(u => (u.TenantId, u)).ToList();
    }
}

/// <summary>Announcements, customer side: the banners for this person, dismissing one, and "What's new".</summary>
public static class AnnouncementEndpoints
{
    public static void MapAnnouncements(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/announcements").RequireAuthorization();

        g.MapGet("", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var dismissed = ctx.UserId is { } uid ? await db.AnnouncementDismissals.Where(d => d.UserId == uid).Select(d => d.AnnouncementId).ToListAsync(ct) : [];
            var list = (await ForThisOrganisationAsync(ctx, db, ct)).Where(a => a.RunsAt(now) && !dismissed.Contains(a.Id));
            return Results.Ok(list.OrderByDescending(a => a.Kind == AnnouncementKind.Maintenance).ThenByDescending(a => a.StartsAt)
                .Select(a => new { a.Id, a.Title, a.Body, kind = a.Kind.ToString(), a.StartsAt, a.EndsAt }));
        });

        g.MapPost("/{id:guid}/dismiss", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var uid = ctx.RequireUser();
            if (ctx.SupportGrantId is not null) return Results.NoContent(); // a support session doesn't dismiss for the organisation's people
            if (!await db.AnnouncementDismissals.AnyAsync(d => d.UserId == uid && d.AnnouncementId == id, ct))
            {
                db.AnnouncementDismissals.Add(new AnnouncementDismissal { AnnouncementId = id, UserId = uid });
                await db.SaveChangesAsync(ct);
            }
            return Results.NoContent();
        });

        api.MapGet("/whats-new", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
            Results.Ok((await ForThisOrganisationAsync(ctx, db, ct))
                .Where(a => a.Kind == AnnouncementKind.Release && a.Status == AnnouncementStatus.Published && a.StartsAt <= DateTimeOffset.UtcNow)
                .OrderByDescending(a => a.StartsAt).Take(50).Select(a => new { a.Id, a.Title, a.Body, a.StartsAt }))).RequireAuthorization();
    }

    /// <summary>Published announcements whose audience includes the caller's organisation (and role, for administrator-only ones).</summary>
    private static async Task<List<Announcement>> ForThisOrganisationAsync(ITenantContext ctx, PayrollDbContext db, CancellationToken ct)
    {
        var tenantId = ctx.RequireTenant();
        var plan = await db.Subscriptions.Where(s => s.TenantId == tenantId).Join(db.Plans.IgnoreQueryFilters(), s => s.PlanId, p => p.Id, (s, p) => p.Code).FirstOrDefaultAsync(ct);
        var admin = ctx.Roles.Contains(Roles.TenantAdministrator) || ctx.SupportGrantId is not null;
        var all = await db.Announcements.Where(a => a.Status == AnnouncementStatus.Published).AsNoTracking().ToListAsync(ct);
        return all.Where(a => a.Reaches(tenantId, plan) && (!a.AdministratorsOnly || admin)).ToList();
    }
}
