using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record NewTicketBody(string Subject, TicketCategory Category, TicketPriority Priority, string Body);
public sealed record TicketReplyBody(string Body, bool Internal = false);
public sealed record TicketUpdateBody(TicketStatus? Status, TicketPriority? Priority, TicketCategory? Category, Guid? AssignedToId, bool? Escalated, bool Unassign = false);

/// <summary>Support tickets, customer side. Staff raise them; administrators see all of their organisation's.</summary>
public static class SupportTicketEndpoints
{
    public static void MapSupportTickets(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/support/tickets").RequireAuthorization();

        g.MapGet("", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var uid = Staff(ctx);
            var q = db.SupportTickets.AsQueryable();
            if (!ctx.Has(Permissions.OrganisationManage)) q = q.Where(t => t.RaisedById == uid);
            return Results.Ok(await q.OrderByDescending(t => t.LastActivityAt).Take(200).Select(t => new
            {
                t.Id, t.Number, t.Subject, category = t.Category.ToString(), priority = t.Priority.ToString(), status = t.Status.ToString(), t.RaisedByName, t.CreatedAt, t.LastActivityAt, t.AssignedToName,
            }).ToListAsync(ct));
        });

        g.MapPost("", async (NewTicketBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, SaasOptions options, AuditService audit, CancellationToken ct) =>
        {
            var uid = Staff(ctx);
            if (string.IsNullOrWhiteSpace(b.Subject) || b.Subject.Trim().Length > 150) throw new DomainException("Give a short subject (up to 150 characters).", "VALIDATION");
            if (string.IsNullOrWhiteSpace(b.Body) || b.Body.Length > 10000) throw new DomainException("Describe the problem (up to 10,000 characters).", "VALIDATION");
            var me = await db.Users.FirstAsync(u => u.Id == uid, ct);
            var t = new SupportTicket
            {
                Number = await db.NextTicketNumberAsync(ct), Subject = b.Subject.Trim(), Category = b.Category, Priority = b.Priority, Status = TicketStatus.Open,
                RaisedById = uid, RaisedByName = me.DisplayName, RaisedByEmail = me.Email, Escalated = b.Priority == TicketPriority.Urgent,
            };
            db.SupportTickets.Add(t);
            db.SupportTicketMessages.Add(new SupportTicketMessage { TicketId = t.Id, AuthorName = me.DisplayName, Body = b.Body.Trim() });
            audit.Record("support.ticket.raised", nameof(SupportTicket), t.Id, new { t.Number, t.Subject, priority = t.Priority.ToString() });
            if (options.SupportEmail is { } inbox)
                notify.Send(NotificationChannel.Email, inbox, "Ecosys support", "support.ticket.new",
                    new Dictionary<string, string?> { ["ticket"] = t.Number, ["priority"] = t.Priority.ToString().ToLowerInvariant(), ["ticket_subject"] = t.Subject, ["customer"] = me.DisplayName }, nameof(SupportTicket), t.Id,
                    replyTo: me.Email); // support can answer the customer straight from the inbox
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { t.Id, t.Number });
        });

        g.MapGet("/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await OwnAsync(id, ctx, db, ct);
            var messages = await db.SupportTicketMessages.Where(m => m.TicketId == id && !m.Internal).OrderBy(m => m.CreatedAt)
                .Select(m => new { m.Id, m.AuthorName, m.FromEcosys, m.Body, m.CreatedAt }).ToListAsync(ct);
            return Results.Ok(new { ticket = View(t), messages });
        });

        g.MapPost("/{id:guid}/messages", async (Guid id, TicketReplyBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, CancellationToken ct) =>
        {
            var t = await OwnAsync(id, ctx, db, ct);
            if (t.Status == TicketStatus.Closed) throw new InvalidStateException("This ticket is closed. Raise a new one.");
            if (string.IsNullOrWhiteSpace(b.Body)) throw new DomainException("Write your reply.", "VALIDATION");
            db.SupportTicketMessages.Add(new SupportTicketMessage { TicketId = t.Id, AuthorName = ctx.UserName ?? "Customer", Body = b.Body.Trim() });
            if (t.Status is TicketStatus.WaitingOnCustomer or TicketStatus.Resolved) t.Status = TicketStatus.Open; // their reply reopens it
            t.LastActivityAt = DateTimeOffset.UtcNow;
            if (t.AssignedToId is { } op && await OperatorEmailAsync(db, op, ct) is { } email)
                notify.Send(NotificationChannel.Email, email, t.AssignedToName, "support.ticket.reply",
                    new Dictionary<string, string?> { ["ticket"] = t.Number, ["ticket_subject"] = t.Subject, ["customer"] = ctx.UserName }, nameof(SupportTicket), t.Id,
                    replyTo: await notify.SenderEmailAsync(ct));
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        g.MapPost("/{id:guid}/close", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await OwnAsync(id, ctx, db, ct);
            t.Status = TicketStatus.Closed; t.ResolvedAt ??= DateTimeOffset.UtcNow; t.LastActivityAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    /// <summary>People who run the organisation raise tickets; self-service-only accounts and support sessions don't.</summary>
    private static Guid Staff(ITenantContext ctx)
    {
        if (ctx.SupportGrantId is not null) throw new ForbiddenException("A support session can't raise tickets in the organisation's name.");
        if (!ctx.Roles.Any(r => r != Roles.Employee)) throw new ForbiddenException("Ask your HR or payroll administrator to contact Ecosys support.");
        return ctx.RequireUser();
    }

    private static async Task<SupportTicket> OwnAsync(Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct)
    {
        var uid = Staff(ctx);
        var t = await db.SupportTickets.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportTicket), id);
        if (t.RaisedById != uid && !ctx.Has(Permissions.OrganisationManage)) throw new NotFoundException(nameof(SupportTicket), id);
        return t;
    }

    internal static object View(SupportTicket t) => new
    {
        t.Id, t.TenantId, t.Number, t.Subject, category = t.Category.ToString(), priority = t.Priority.ToString(), status = t.Status.ToString(), t.RaisedByName, t.RaisedByEmail,
        t.AssignedToId, t.AssignedToName, t.CreatedAt, t.FirstResponseAt, t.ResolvedAt, t.LastActivityAt, t.Escalated,
    };

    internal static async Task<string?> OperatorEmailAsync(PayrollDbContext db, Guid operatorId, CancellationToken ct)
    {
        using (db.SuppressTenantIsolation())
            return await db.Users.Where(u => u.Id == operatorId && u.IsActive).Select(u => u.Email).FirstOrDefaultAsync(ct);
    }
}

/// <summary>Support tickets, operator side: the queue, replies (and internal notes), triage and assignment.</summary>
public static partial class PlatformEndpoints
{
    private static void MapTickets(this RouteGroupBuilder g)
    {
        g.MapGet("/tickets", async (string? status, Guid? tenantId, bool? mine, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.SupportTickets.AsQueryable();
            if (Enum.TryParse<TicketStatus>(status, true, out var s)) q = q.Where(t => t.Status == s);
            else if (status == "active") q = q.Where(t => t.Status != TicketStatus.Resolved && t.Status != TicketStatus.Closed);
            if (tenantId is { } tid) q = q.Where(t => t.TenantId == tid);
            if (mine == true) q = q.Where(t => t.AssignedToId == ctx.UserId);
            var rows = await q.OrderByDescending(t => t.Escalated).ThenByDescending(t => t.Priority).ThenBy(t => t.LastActivityAt).Take(500).ToListAsync(ct);
            var ids = rows.Select(r => r.TenantId).Distinct().ToList();
            var names = await db.Tenants.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
            return Results.Ok(rows.Select(t => new { ticket = SupportTicketEndpoints.View(t), organisation = names.GetValueOrDefault(t.TenantId) }));
        }).Need(PlatformPermissions.TicketsManage);

        g.MapGet("/tickets/{id:guid}", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await db.SupportTickets.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportTicket), id);
            var org = await db.Tenants.Where(x => x.Id == t.TenantId).Select(x => new { x.Id, x.Name, x.Slug }).FirstAsync(ct);
            var messages = await db.SupportTicketMessages.Where(m => m.TicketId == id).OrderBy(m => m.CreatedAt).ToListAsync(ct);
            var operators = await db.Users.Where(u => db.Tenants.Any(x => x.Id == u.TenantId && x.Slug == Ecosys.Payroll.Infrastructure.Seed.PlatformAdminProvisioner.PlatformSlug) && u.IsActive)
                .Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
            return Results.Ok(new { ticket = SupportTicketEndpoints.View(t), organisation = org, messages = messages.Select(m => new { m.Id, m.AuthorName, m.FromEcosys, m.Internal, m.Body, m.CreatedAt }), operators });
        }).Need(PlatformPermissions.TicketsManage);

        g.MapPost("/tickets/{id:guid}/messages", async (Guid id, TicketReplyBody b, ITenantContext ctx, PayrollDbContext db, NotificationService notify, SaasOptions options, CancellationToken ct) =>
        {
            var t = await db.SupportTickets.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportTicket), id);
            if (string.IsNullOrWhiteSpace(b.Body)) throw new DomainException("Write the reply.", "VALIDATION");
            db.SupportTicketMessages.Add(new SupportTicketMessage { TenantId = t.TenantId, TicketId = t.Id, AuthorName = $"{ctx.UserName} (Ecosys)", FromEcosys = true, Internal = b.Internal, Body = b.Body.Trim() });
            t.LastActivityAt = DateTimeOffset.UtcNow;
            if (!b.Internal)
            {
                t.FirstResponseAt ??= DateTimeOffset.UtcNow;
                if (t.Status == TicketStatus.Open) t.Status = TicketStatus.InProgress;
                if (t.AssignedToId is null) { t.AssignedToId = ctx.UserId; t.AssignedToName = ctx.UserName; }
                if (t.RaisedByEmail is { } to)
                    notify.Send(NotificationChannel.Email, to, t.RaisedByName, "support.ticket.answered",
                        new Dictionary<string, string?> { ["ticket"] = t.Number, ["ticket_subject"] = t.Subject }, nameof(SupportTicket), t.Id, t.TenantId,
                        replyTo: options.SupportEmail); // a reply by email reaches the support inbox
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.TicketsManage);

        g.MapPut("/tickets/{id:guid}", async (Guid id, TicketUpdateBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await db.SupportTickets.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(SupportTicket), id);
            var before = new { status = t.Status.ToString(), priority = t.Priority.ToString(), t.AssignedToName, t.Escalated };
            if (b.Status is { } s) { t.Status = s; if (s is TicketStatus.Resolved or TicketStatus.Closed) t.ResolvedAt ??= DateTimeOffset.UtcNow; else t.ResolvedAt = null; }
            if (b.Priority is { } p) t.Priority = p;
            if (b.Category is { } c) t.Category = c;
            if (b.Escalated is { } e) t.Escalated = e;
            if (b.Unassign) { t.AssignedToId = null; t.AssignedToName = null; }
            else if (b.AssignedToId is { } op)
            {
                var name = await db.Users.Where(u => u.Id == op && u.TenantId == ctx.TenantId && u.IsActive).Select(u => u.DisplayName).FirstOrDefaultAsync(ct)
                    ?? throw new DomainException("Assign the ticket to an active operator.", "VALIDATION");
                t.AssignedToId = op; t.AssignedToName = name;
            }
            t.LastActivityAt = DateTimeOffset.UtcNow;
            TenantAudit(db, ctx, t.TenantId, "support.ticket.updated", new { t.Number, before, after = new { status = t.Status.ToString(), priority = t.Priority.ToString(), t.AssignedToName, t.Escalated } });
            await db.SaveChangesAsync(ct);
            return Results.Ok(SupportTicketEndpoints.View(t));
        }).Need(PlatformPermissions.TicketsManage);
    }
}
