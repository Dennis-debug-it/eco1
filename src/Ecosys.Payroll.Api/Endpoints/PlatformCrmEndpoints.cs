using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record LeadBody(string Company, string? ContactName, string? ContactTitle, string? Email, string? Phone, string? Industry, string? Location,
    int? Employees, LeadSource Source, string? InterestedPlanCode, decimal? EstimatedMonthlyValue, Guid? OwnerId, DateOnly? NextFollowUpOn, string? Notes);
public sealed record LeadStageBody(LeadStage Stage, string? Note, string? LostReason, Guid? OrganisationId);
public sealed record LeadActivityBody(LeadActivityKind Kind, string Summary, string? Details, bool Send = false, DateOnly? NextFollowUpOn = null, bool ClearFollowUp = false);
public sealed record NewQuotationBody(string? PlanCode, BillingInterval Interval = BillingInterval.Monthly, int? Employees = null);
public sealed record QuotationLineBody(string Description, decimal Quantity, decimal UnitPrice);
public sealed record QuotationBody(List<QuotationLineBody> Lines, DateOnly ValidUntil, string? Notes, string? CustomerName, string? CustomerEmail);
public sealed record SendQuotationBody(string? Message);
public sealed record QuotationOutcomeBody(bool Accepted, string? Note);
/// <summary>Opens the won customer's organisation. Empty fields come from the lead.</summary>
public sealed record ConvertLeadBody(string Slug, string KraPin, string? OrganisationName, string? LegalEntityName, string? AdminName, string? AdminEmail, string? PlanCode, bool Trial = true, string? Note = null);

/// <summary>
/// The sales pipeline: leads, their timeline of calls, meetings and emails, and quotations. Leads need
/// <see cref="PlatformPermissions.CrmManage"/>; quotations carry prices and need <see cref="PlatformPermissions.QuotesManage"/>,
/// and amounts elsewhere in the CRM are shown only with <see cref="PlatformPermissions.BillingRead"/>.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapCrm(this RouteGroupBuilder g)
    {
        var crm = g.MapGroup("/crm");

        crm.MapGet("/summary", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var today = BusinessClock.Today();
            var leads = await db.Leads.Select(l => new { l.Stage, l.NextFollowUpOn, l.OwnerId, l.ClosedAt, l.EstimatedMonthlyValue }).ToListAsync(ct);
            var open = leads.Where(l => l.Stage is not (LeadStage.Won or LeadStage.Lost)).ToList();
            var monthStart = new DateTimeOffset(today.Year, today.Month, 1, 0, 0, 0, TimeSpan.Zero);
            var quotes = await db.Quotations.Where(q => q.Status == QuotationStatus.Sent).Select(q => new { q.Total, q.ValidUntil }).ToListAsync(ct);
            var closed90 = leads.Where(l => l.ClosedAt > DateTimeOffset.UtcNow.AddDays(-90)).ToList();
            return Results.Ok(new
            {
                byStage = Enum.GetValues<LeadStage>().ToDictionary(s => s.ToString(), s => leads.Count(l => l.Stage == s)),
                open = open.Count,
                mine = open.Count(l => l.OwnerId == ctx.UserId),
                followUpsDue = open.Count(l => l.NextFollowUpOn <= today),
                overdue = open.Count(l => l.NextFollowUpOn < today),
                wonThisMonth = leads.Count(l => l.Stage == LeadStage.Won && l.ClosedAt >= monthStart),
                winRate90Days = closed90.Count == 0 ? (decimal?)null : Math.Round(100m * closed90.Count(l => l.Stage == LeadStage.Won) / closed90.Count, 1),
                openQuotations = quotes.Count(q => q.ValidUntil >= today),
                pipelineMonthlyValue = money ? open.Sum(l => l.EstimatedMonthlyValue ?? 0) : (decimal?)null,
                openQuotationValue = money ? quotes.Where(q => q.ValidUntil >= today).Sum(q => q.Total) : (decimal?)null,
            });
        }).Need(PlatformPermissions.CrmManage);

        // Operators a lead can be assigned to: names only.
        crm.MapGet("/owners", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
            Results.Ok((await db.Users.Where(u => u.TenantId == ctx.TenantId && u.IsActive).Select(u => new { u.Id, u.DisplayName, u.Roles }).ToListAsync(ct))
                .Where(u => PlatformPermissions.ForRoles(u.Roles).Contains(PlatformPermissions.CrmManage))
                .OrderBy(u => u.DisplayName).Select(u => new { u.Id, name = u.DisplayName })))
            .Need(PlatformPermissions.CrmManage);

        crm.MapGet("/leads", async (string? stage, string? q, string? owner, string? due, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var query = db.Leads.AsQueryable();
            if (stage == "open") query = query.Where(l => l.Stage != LeadStage.Won && l.Stage != LeadStage.Lost);
            else if (Enum.TryParse<LeadStage>(stage, true, out var st)) query = query.Where(l => l.Stage == st);
            if (owner == "me") query = query.Where(l => l.OwnerId == ctx.UserId);
            else if (Guid.TryParse(owner, out var ownerId)) query = query.Where(l => l.OwnerId == ownerId);
            if (due is "true" or "1") { var today = BusinessClock.Today(); query = query.Where(l => l.NextFollowUpOn <= today && l.Stage != LeadStage.Won && l.Stage != LeadStage.Lost); }
            if (!string.IsNullOrWhiteSpace(q)) { var term = $"%{q.Trim()}%"; query = query.Where(l => EF.Functions.ILike(l.Company, term) || (l.ContactName != null && EF.Functions.ILike(l.ContactName, term))); }
            var rows = await query.OrderBy(l => l.NextFollowUpOn == null).ThenBy(l => l.NextFollowUpOn).ThenByDescending(l => l.LastActivityAt).Take(500).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var quoteCounts = await db.Quotations.Where(x => ids.Contains(x.LeadId) && x.Status != QuotationStatus.Withdrawn).GroupBy(x => x.LeadId).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok(rows.Select(l => LeadRow(l, money, quoteCounts.GetValueOrDefault(l.Id))));
        }).Need(PlatformPermissions.CrmManage);

        crm.MapGet("/leads/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var money = ctx.Has(PlatformPermissions.BillingRead);
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            var activities = await db.LeadActivities.Where(a => a.LeadId == id).OrderByDescending(a => a.OccurredAt).Take(200).ToListAsync(ct);
            var quotations = await db.Quotations.Where(x => x.LeadId == id).OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
            var organisation = lead.OrganisationId is { } oid ? await db.Tenants.Where(t => t.Id == oid).Select(t => new { t.Id, t.Name, t.Slug }).FirstOrDefaultAsync(ct) : null;
            var today = BusinessClock.Today();
            return Results.Ok(new
            {
                lead = LeadRow(lead, money, quotations.Count(x => x.Status != QuotationStatus.Withdrawn)),
                organisation,
                activities = activities.Select(a => new { a.Id, kind = a.Kind.ToString(), a.Summary, a.Details, a.OccurredAt, a.ByName }),
                // Status for everyone in sales; prices for those who may see them.
                quotations = quotations.Select(x => new
                {
                    x.Id, x.Number, x.Revision, status = x.IsExpired(today) ? "Expired" : x.Status.ToString(), x.PlanCode, interval = x.Interval.ToString(), x.IssuedOn, x.ValidUntil, x.SentAt,
                    total = money ? x.Total : (decimal?)null, currency = x.Currency,
                }),
            });
        }).Need(PlatformPermissions.CrmManage);

        crm.MapPost("/leads", async (LeadBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var lead = new Lead { Company = "", CreatedBy = ctx.UserId };
            await ApplyLeadAsync(lead, b, ctx, db, ct);
            db.Leads.Add(lead);
            db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"Lead added ({Label(lead.Source)})", ByName = ctx.UserName });
            OperatorAudit(db, ctx, "platform.crm.lead.created", new { lead.Company, source = lead.Source.ToString() }, nameof(Lead), lead.Id);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/platform/crm/leads/{lead.Id}", new { lead.Id });
        }).Need(PlatformPermissions.CrmManage);

        crm.MapPut("/leads/{id:guid}", async (Guid id, LeadBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            var ownerBefore = lead.OwnerId;
            await ApplyLeadAsync(lead, b, ctx, db, ct);
            lead.UpdatedAt = DateTimeOffset.UtcNow; lead.UpdatedBy = ctx.UserId;
            if (lead.OwnerId != ownerBefore)
                db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.Note, Summary = lead.OwnerName is null ? "Unassigned" : $"Assigned to {lead.OwnerName}", ByName = ctx.UserName });
            OperatorAudit(db, ctx, "platform.crm.lead.updated", new { lead.Company }, nameof(Lead), lead.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.CrmManage);

        crm.MapPost("/leads/{id:guid}/stage", async (Guid id, LeadStageBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            if (b.Stage == lead.Stage) return Results.NoContent();
            if (b.Stage == LeadStage.Lost && string.IsNullOrWhiteSpace(b.LostReason)) throw new DomainException("Say why the lead was lost: it is what the pipeline learns from.", "VALIDATION");
            if (b.OrganisationId is { } org)
            {
                if (b.Stage != LeadStage.Won) throw new DomainException("Link an organisation when the lead is won.", "VALIDATION");
                if (!await db.Tenants.AnyAsync(t => t.Id == org && t.Slug != PlatformAdminProvisioner.PlatformSlug, ct)) throw new DomainException("That organisation doesn't exist.", "VALIDATION");
            }
            var from = lead.Stage;
            lead.Stage = b.Stage;
            lead.LostReason = b.Stage == LeadStage.Lost ? b.LostReason!.Trim() : null;
            lead.ClosedAt = lead.IsOpen ? null : DateTimeOffset.UtcNow;
            if (b.Stage == LeadStage.Won) lead.OrganisationId = b.OrganisationId ?? lead.OrganisationId;
            if (!lead.IsOpen) lead.NextFollowUpOn = null;
            lead.LastActivityAt = DateTimeOffset.UtcNow; lead.UpdatedAt = DateTimeOffset.UtcNow; lead.UpdatedBy = ctx.UserId;
            db.LeadActivities.Add(new LeadActivity
            {
                LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"{Label(from)} → {Label(b.Stage)}",
                Details = string.Join(" ", new[] { b.Stage == LeadStage.Lost ? $"Reason: {lead.LostReason}." : null, Clean(b.Note) }.Where(x => x is not null)) is { Length: > 0 } d ? d : null,
                ByName = ctx.UserName,
            });
            OperatorAudit(db, ctx, "platform.crm.lead.stage", new { lead.Company, from = from.ToString(), to = b.Stage.ToString(), lead.OrganisationId }, nameof(Lead), lead.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.CrmManage);

        crm.MapPost("/leads/{id:guid}/activities", async (Guid id, LeadActivityBody b, ITenantContext ctx, PayrollDbContext db, CrmMailer mailer, CancellationToken ct) =>
        {
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            if (b.Kind is LeadActivityKind.StageChange or LeadActivityKind.Quotation) throw new DomainException("Stage changes and quotations are recorded by their own actions.", "VALIDATION");
            var summary = Clean(b.Summary) ?? throw new DomainException(b.Send ? "Enter a subject." : "Say what happened.", "VALIDATION");
            if (summary.Length > 300) throw new DomainException("Keep the summary under 300 characters; put the rest in the details.", "VALIDATION");
            if (b.Send)
            {
                if (b.Kind != LeadActivityKind.Email) throw new DomainException("Only an email can be sent.", "VALIDATION");
                var body = Clean(b.Details) ?? throw new DomainException("Write the email.", "VALIDATION");
                mailer.Email(lead, summary, body, ctx.RequireTenant(), await mailer.SenderEmailAsync(ct));
            }
            db.LeadActivities.Add(new LeadActivity
            {
                LeadId = lead.Id, Kind = b.Kind, Summary = b.Send ? $"Emailed {lead.Email}: {summary}" : summary, Details = Clean(b.Details), ByName = ctx.UserName,
            });
            if (b.ClearFollowUp) lead.NextFollowUpOn = null;
            else if (b.NextFollowUpOn is { } next) lead.NextFollowUpOn = next;
            if (lead.Stage == LeadStage.New && b.Kind is LeadActivityKind.Call or LeadActivityKind.Email or LeadActivityKind.Meeting)
            {
                db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"{Label(LeadStage.New)} → {Label(LeadStage.Contacted)}", ByName = ctx.UserName, OccurredAt = DateTimeOffset.UtcNow.AddMilliseconds(1) });
                lead.Stage = LeadStage.Contacted;
            }
            lead.LastActivityAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, b.Send ? "platform.crm.lead.emailed" : "platform.crm.lead.activity", new { lead.Company, kind = b.Kind.ToString() }, nameof(Lead), lead.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.CrmManage);

        // Won: open the customer's organisation from the lead, link it, and email their administrator a set-up link.
        crm.MapPost("/leads/{id:guid}/convert", async (Guid id, ConvertLeadBody b, ITenantContext ctx, PayrollDbContext db, TenantProvisioner provisioner, BillingService billing,
            Ecosys.Payroll.Infrastructure.Services.NotificationService notify, IConfiguration config, ILoggerFactory logs, IWebHostEnvironment env, CancellationToken ct) =>
        {
            if (!ctx.Has(PlatformPermissions.CrmManage)) throw new ForbiddenException($"Permission '{PlatformPermissions.CrmManage}' is required.");
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            if (lead.OrganisationId is not null) throw new InvalidStateException("This lead already has an organisation.");
            if (lead.Stage == LeadStage.Lost) throw new InvalidStateException("This lead was lost. Reopen it first.");
            var adminEmail = Clean(b.AdminEmail) ?? lead.Email ?? throw new DomainException("Enter the administrator's email address.", "VALIDATION");
            var adminName = Clean(b.AdminName) ?? lead.ContactName ?? throw new DomainException("Enter the administrator's name.", "VALIDATION");
            var plan = Clean(b.PlanCode) ?? (await db.Quotations.Where(q => q.LeadId == id && q.Status == QuotationStatus.Accepted).OrderByDescending(q => q.DecidedAt).Select(q => q.PlanCode).FirstOrDefaultAsync(ct)) ?? lead.InterestedPlanCode;
            var name = Clean(b.OrganisationName) ?? lead.Company;
            // Who did it, kept before provisioning switches the request to the new organisation.
            var (platformTenant, actorId, actorName, ip) = (ctx.RequireTenant(), ctx.UserId, ctx.UserName, ctx.IpAddress);

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var r = await ProvisionFromConsoleAsync(new PlatformProvisionRequest(name, b.Slug ?? "", Clean(b.LegalEntityName), b.KraPin ?? "", adminEmail, adminName, plan, b.Trial),
                provisioner, billing, db, notify, config, ct);
            var from = lead.Stage;
            lead.Stage = LeadStage.Won; lead.OrganisationId = r.TenantId; lead.ClosedAt = DateTimeOffset.UtcNow; lead.NextFollowUpOn = null; lead.LostReason = null;
            lead.LastActivityAt = DateTimeOffset.UtcNow; lead.UpdatedAt = DateTimeOffset.UtcNow; lead.UpdatedBy = actorId;
            if (from != LeadStage.Won)
                db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"{Label(from)} → {Label(LeadStage.Won)}", Details = Clean(b.Note), ByName = actorName });
            db.LeadActivities.Add(new LeadActivity
            {
                LeadId = lead.Id, Kind = LeadActivityKind.Note, Summary = $"Organisation opened: {name} (code '{r.Slug}'){(plan is null ? "" : $", {plan} plan{(b.Trial ? " on a trial" : "")}")}",
                Details = $"Set-up link emailed to {adminEmail}.", ByName = actorName, OccurredAt = DateTimeOffset.UtcNow.AddMilliseconds(1),
            });
            db.PayrollAuditLogs.Add(new PayrollAuditLog
            {
                TenantId = platformTenant, ActorId = actorId, ActorName = actorName, Action = "platform.crm.lead.converted", EntityType = nameof(Lead), EntityId = lead.Id, IpAddress = ip,
                Details = System.Text.Json.JsonSerializer.Serialize(new { lead.Company, organisationId = r.TenantId, r.Slug, plan }),
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            LogInvitation(r, logs, env);
            return Results.Ok(new { organisationId = r.TenantId, slug = r.Slug, adminEmail, invited = true });
        }).Need(PlatformPermissions.TenantsManage);

        crm.MapDelete("/leads/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            if (await db.Quotations.AnyAsync(q => q.LeadId == id && q.Status != QuotationStatus.Draft, ct))
                throw new DomainException("This lead has been sent a quotation, so it stays on record. Mark it lost instead.", "VALIDATION");
            lead.IsDeleted = true; lead.DeletedAt = DateTimeOffset.UtcNow;
            foreach (var draft in await db.Quotations.Where(q => q.LeadId == id).ToListAsync(ct)) { draft.IsDeleted = true; draft.DeletedAt = DateTimeOffset.UtcNow; }
            OperatorAudit(db, ctx, "platform.crm.lead.deleted", new { lead.Company }, nameof(Lead), lead.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.CrmManage);

        // ---- Quotations: prices, so their own permission.

        crm.MapGet("/quotations", async (string? status, PayrollDbContext db, CancellationToken ct) =>
        {
            var today = BusinessClock.Today();
            var query = db.Quotations.AsQueryable();
            if (status == "open") query = query.Where(q => q.Status == QuotationStatus.Sent && q.ValidUntil >= today);
            else if (status == "expired") query = query.Where(q => q.Status == QuotationStatus.Sent && q.ValidUntil < today);
            else if (Enum.TryParse<QuotationStatus>(status, true, out var st)) query = query.Where(q => q.Status == st);
            var rows = await query.OrderByDescending(q => q.CreatedAt).Take(500).ToListAsync(ct);
            var leadIds = rows.Select(r => r.LeadId).Distinct().ToList();
            var companies = await db.Leads.IgnoreQueryFilters().Where(l => leadIds.Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.Company, ct);
            return Results.Ok(rows.Select(q => QuotationView(q, companies.GetValueOrDefault(q.LeadId), today)));
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapGet("/quotations/{id:guid}", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            var lead = await db.Leads.IgnoreQueryFilters().FirstAsync(l => l.Id == q.LeadId, ct);
            return Results.Ok(QuotationView(q, lead.Company, BusinessClock.Today()));
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapGet("/quotations/{id:guid}/pdf", async (Guid id, ITenantContext ctx, PayrollDbContext db, PlatformDocumentService docs, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            var lead = await db.Leads.IgnoreQueryFilters().FirstAsync(l => l.Id == q.LeadId, ct);
            var look = await docs.LookAsync(DocumentTemplateDefaults.Quotation, ct);
            return Results.File(QuotationRenderer.Render(q, lead, look, docs.QuotationValues(q, lead, q.SentBy ?? ctx.UserName)), "application/pdf", $"{q.Number}{(q.Revision > 0 ? $"-rev{q.Revision}" : "")}.pdf");
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapPost("/leads/{id:guid}/quotations", async (Guid id, NewQuotationBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == id, ct) ?? throw new NotFoundException("Lead", id);
            if (!lead.IsOpen) throw new DomainException("This lead is closed. Reopen it to quote.", "VALIDATION");
            var today = BusinessClock.Today();
            var q = new Quotation
            {
                Number = await db.NextQuotationNumberAsync(ct), LeadId = lead.Id, Status = QuotationStatus.Draft, Interval = b.Interval, IssuedOn = today, ValidUntil = today.AddDays(30),
                CustomerName = lead.ContactName, CustomerEmail = lead.Email, CreatedBy = ctx.UserId,
            };
            var planCode = Clean(b.PlanCode)?.ToLowerInvariant() ?? lead.InterestedPlanCode;
            if (planCode is not null)
            {
                var plan = await db.Plans.FirstOrDefaultAsync(p => p.Code == planCode && p.IsActive, ct) ?? throw new DomainException($"There is no available plan '{planCode}'.", "VALIDATION");
                var employees = b.Employees ?? lead.Employees ?? plan.IncludedEmployees;
                if (employees is < 1 or > 1_000_000) throw new DomainException("Quote for 1 or more employees.", "VALIDATION");
                if (plan.MaxEmployees is { } max && employees > max) throw new DomainException($"The {plan.Name} plan takes up to {max:#,0} employees.", "VALIDATION");
                q.PlanCode = plan.Code; q.Currency = plan.Currency;
                q.Lines = QuotationCalculator.FromPlan(plan, employees, b.Interval);
            }
            QuotationCalculator.Price(q, settings.VatRateOn(today));
            db.Quotations.Add(q);
            OperatorAudit(db, ctx, "platform.crm.quotation.created", new { q.Number, lead.Company, q.PlanCode }, nameof(Quotation), q.Id);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/platform/crm/quotations/{q.Id}", QuotationView(q, lead.Company, today));
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapPut("/quotations/{id:guid}", async (Guid id, QuotationBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            q.EnsureDraft();
            if (b.Lines is null || b.Lines.Count == 0) throw new DomainException("Add at least one line.", "VALIDATION");
            if (b.Lines.Count > 50) throw new DomainException("A quotation has at most 50 lines.", "VALIDATION");
            foreach (var l in b.Lines)
            {
                if (string.IsNullOrWhiteSpace(l.Description)) throw new DomainException("Every line needs a description.", "VALIDATION");
                if (l.Quantity <= 0) throw new DomainException($"'{l.Description}': the quantity must be above zero.", "VALIDATION");
                if (Math.Abs(l.UnitPrice) > 1_000_000_000m) throw new DomainException($"'{l.Description}': the price is too large.", "VALIDATION");
            }
            var today = BusinessClock.Today();
            if (b.ValidUntil < today) throw new DomainException("The quotation must be valid until today or later.", "VALIDATION");
            if (b.ValidUntil > today.AddDays(365)) throw new DomainException("A quotation is valid for at most a year.", "VALIDATION");
            var email = Clean(b.CustomerEmail);
            if (email is not null && (!email.Contains('@') || !MimeKit.MailboxAddress.TryParse(email, out _))) throw new DomainException("The customer's email address isn't valid.", "VALIDATION");
            q.Lines = b.Lines.Select(l => new QuotationLine { Description = l.Description.Trim(), Quantity = l.Quantity, UnitPrice = l.UnitPrice }).ToList();
            q.ValidUntil = b.ValidUntil; q.Notes = Clean(b.Notes); q.CustomerName = Clean(b.CustomerName); q.CustomerEmail = email; q.IssuedOn = today;
            QuotationCalculator.Price(q, settings.VatRateOn(today));
            if (q.Total < 0) throw new DomainException("Discounts can't take the total below zero.", "VALIDATION");
            q.UpdatedAt = DateTimeOffset.UtcNow; q.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.crm.quotation.updated", new { q.Number, q.Revision, q.Total }, nameof(Quotation), q.Id);
            await db.SaveChangesAsync(ct);
            var company = await db.Leads.IgnoreQueryFilters().Where(l => l.Id == q.LeadId).Select(l => l.Company).FirstAsync(ct);
            return Results.Ok(QuotationView(q, company, today));
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapPost("/quotations/{id:guid}/send", async (Guid id, SendQuotationBody b, ITenantContext ctx, PayrollDbContext db, CrmMailer mailer, PlatformDocumentService docs, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            q.EnsureDraft();
            var lead = await db.Leads.FirstOrDefaultAsync(l => l.Id == q.LeadId, ct) ?? throw new NotFoundException("Lead", id);
            if (!lead.IsOpen) throw new DomainException("This lead is closed. Reopen it to send a quotation.", "VALIDATION");
            if (q.Lines.Count == 0) throw new DomainException("Add at least one line before sending.", "VALIDATION");
            var today = BusinessClock.Today();
            if (q.ValidUntil < today) throw new DomainException("The validity date has passed. Change it before sending.", "VALIDATION");
            // Prices as of sending: the VAT rate in force today, the issue date today.
            q.IssuedOn = today;
            QuotationCalculator.Price(q, settings.VatRateOn(today));
            mailer.SendQuotation(q, lead, await docs.LookAsync(DocumentTemplateDefaults.Quotation, ct), docs.QuotationValues(q, lead, ctx.UserName), ctx.RequireTenant(), b.Message, await mailer.SenderEmailAsync(ct));
            q.Status = QuotationStatus.Sent; q.SentAt = DateTimeOffset.UtcNow; q.SentBy = ctx.UserName;
            q.CustomerEmail ??= lead.Email;
            if (q.RevisesId is { } previous && await db.Quotations.FirstOrDefaultAsync(x => x.Id == previous, ct) is { Status: QuotationStatus.Sent } old)
            {
                old.Status = QuotationStatus.Withdrawn; old.DecidedAt = DateTimeOffset.UtcNow; old.DecisionNote = $"Replaced by revision {q.Revision}.";
            }
            if (lead.Stage is LeadStage.New or LeadStage.Contacted or LeadStage.Qualified)
            {
                db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"{Label(lead.Stage)} → {Label(LeadStage.Proposal)}", ByName = ctx.UserName });
                lead.Stage = LeadStage.Proposal;
            }
            lead.LastActivityAt = DateTimeOffset.UtcNow;
            lead.NextFollowUpOn ??= today.AddDays(3);
            db.LeadActivities.Add(new LeadActivity
            {
                LeadId = lead.Id, Kind = LeadActivityKind.Quotation, Summary = $"Quotation {q.Number}{(q.Revision > 0 ? $" rev. {q.Revision}" : "")} sent to {q.CustomerEmail}",
                Details = $"Valid until {q.ValidUntil:d MMM yyyy}.", ByName = ctx.UserName, OccurredAt = DateTimeOffset.UtcNow.AddMilliseconds(1),
            });
            OperatorAudit(db, ctx, "platform.crm.quotation.sent", new { q.Number, q.Revision, lead.Company, to = FieldEncryptor.Mask(q.CustomerEmail), q.Total }, nameof(Quotation), q.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(QuotationView(q, lead.Company, today));
        }).Need(PlatformPermissions.QuotesManage);

        // A sent quotation is frozen: a change is a new revision (a draft), which replaces it when sent.
        crm.MapPost("/quotations/{id:guid}/revise", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            if (q.Status is not (QuotationStatus.Sent or QuotationStatus.Declined)) throw new DomainException("Only a sent or declined quotation is revised; edit a draft directly.", "VALIDATION");
            if (await db.Quotations.AnyAsync(x => x.RevisesId == q.Id && x.Status == QuotationStatus.Draft, ct)) throw new DomainException("A revision of this quotation is already being drafted.", "VALIDATION");
            var today = BusinessClock.Today();
            var latest = await db.Quotations.Where(x => x.Number == q.Number).MaxAsync(x => x.Revision, ct);
            var copy = new Quotation
            {
                Number = q.Number, Revision = latest + 1, RevisesId = q.Id, LeadId = q.LeadId, Status = QuotationStatus.Draft, Currency = q.Currency, PlanCode = q.PlanCode, Interval = q.Interval,
                Lines = q.Lines.Select(l => new QuotationLine { Description = l.Description, Quantity = l.Quantity, UnitPrice = l.UnitPrice, Amount = l.Amount }).ToList(),
                Subtotal = q.Subtotal, VatRate = q.VatRate, Vat = q.Vat, Total = q.Total, IssuedOn = today, ValidUntil = today.AddDays(30), Notes = q.Notes,
                CustomerName = q.CustomerName, CustomerEmail = q.CustomerEmail, CreatedBy = ctx.UserId,
            };
            db.Quotations.Add(copy);
            OperatorAudit(db, ctx, "platform.crm.quotation.revised", new { q.Number, revision = copy.Revision }, nameof(Quotation), copy.Id);
            await db.SaveChangesAsync(ct);
            var company = await db.Leads.IgnoreQueryFilters().Where(l => l.Id == q.LeadId).Select(l => l.Company).FirstAsync(ct);
            return Results.Created($"/api/platform/crm/quotations/{copy.Id}", QuotationView(copy, company, today));
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapPost("/quotations/{id:guid}/outcome", async (Guid id, QuotationOutcomeBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            if (q.Status != QuotationStatus.Sent) throw new DomainException("Record the customer's answer on a sent quotation.", "VALIDATION");
            var lead = await db.Leads.FirstAsync(l => l.Id == q.LeadId, ct);
            q.Status = b.Accepted ? QuotationStatus.Accepted : QuotationStatus.Declined;
            q.DecidedAt = DateTimeOffset.UtcNow; q.DecisionNote = Clean(b.Note);
            db.LeadActivities.Add(new LeadActivity
            {
                LeadId = lead.Id, Kind = LeadActivityKind.Quotation, Summary = $"Quotation {q.Number}{(q.Revision > 0 ? $" rev. {q.Revision}" : "")} {(b.Accepted ? "accepted" : "declined")}",
                Details = q.DecisionNote, ByName = ctx.UserName,
            });
            if (b.Accepted && lead.Stage is LeadStage.Proposal)
            {
                db.LeadActivities.Add(new LeadActivity { LeadId = lead.Id, Kind = LeadActivityKind.StageChange, Summary = $"{Label(lead.Stage)} → {Label(LeadStage.Negotiation)}", ByName = ctx.UserName, OccurredAt = DateTimeOffset.UtcNow.AddMilliseconds(1) });
                lead.Stage = LeadStage.Negotiation;
            }
            lead.LastActivityAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, b.Accepted ? "platform.crm.quotation.accepted" : "platform.crm.quotation.declined", new { q.Number, q.Revision, lead.Company }, nameof(Quotation), q.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.QuotesManage);

        crm.MapDelete("/quotations/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = await db.Quotations.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Quotation", id);
            q.EnsureDraft();
            q.IsDeleted = true; q.DeletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, "platform.crm.quotation.deleted", new { q.Number, q.Revision }, nameof(Quotation), q.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.QuotesManage);
    }

    private static async Task ApplyLeadAsync(Lead lead, LeadBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct)
    {
        lead.Company = Clean(b.Company) ?? throw new DomainException("Enter the company's name.", "VALIDATION");
        var email = Clean(b.Email);
        if (email is not null && (!email.Contains('@') || !MimeKit.MailboxAddress.TryParse(email, out _))) throw new DomainException("The email address isn't valid.", "VALIDATION");
        if (b.Employees is < 1 or > 1_000_000) throw new DomainException("Employees should be 1 or more.", "VALIDATION");
        if (b.EstimatedMonthlyValue is < 0) throw new DomainException("The expected value can't be negative.", "VALIDATION");
        var plan = Clean(b.InterestedPlanCode)?.ToLowerInvariant();
        if (plan is not null && !await db.Plans.AnyAsync(p => p.Code == plan, ct)) throw new DomainException($"There is no plan '{plan}'.", "VALIDATION");
        if (b.OwnerId is { } ownerId)
        {
            var owner = await db.Users.Where(u => u.Id == ownerId && u.TenantId == ctx.TenantId && u.IsActive).Select(u => new { u.DisplayName, u.Roles }).FirstOrDefaultAsync(ct);
            if (owner is null || !PlatformPermissions.ForRoles(owner.Roles).Contains(PlatformPermissions.CrmManage)) throw new DomainException("Assign the lead to an operator who works on sales.", "VALIDATION");
            lead.OwnerName = owner.DisplayName;
        }
        else lead.OwnerName = null;
        lead.OwnerId = b.OwnerId;
        lead.ContactName = Clean(b.ContactName); lead.ContactTitle = Clean(b.ContactTitle); lead.Email = email; lead.Phone = Clean(b.Phone);
        lead.Industry = Clean(b.Industry); lead.Location = Clean(b.Location); lead.Employees = b.Employees; lead.Source = b.Source; lead.InterestedPlanCode = plan;
        lead.NextFollowUpOn = b.NextFollowUpOn; lead.Notes = Clean(b.Notes);
        // Money: only operators who may see it change it; for others the stored figure stays as it was.
        if (ctx.Has(PlatformPermissions.BillingRead)) lead.EstimatedMonthlyValue = b.EstimatedMonthlyValue;
    }

    private static object LeadRow(Lead l, bool money, int quotations) => new
    {
        l.Id, l.Company, l.ContactName, l.ContactTitle, l.Email, l.Phone, l.Industry, l.Location, l.Employees, source = l.Source.ToString(), stage = l.Stage.ToString(),
        l.InterestedPlanCode, estimatedMonthlyValue = money ? l.EstimatedMonthlyValue : null, l.OwnerId, l.OwnerName, l.NextFollowUpOn, l.Notes, l.LostReason, l.ClosedAt,
        l.OrganisationId, l.CreatedAt, l.LastActivityAt, quotations,
    };

    private static object QuotationView(Quotation q, string? company, DateOnly today) => new
    {
        q.Id, q.Number, q.Revision, q.RevisesId, q.LeadId, company, status = q.IsExpired(today) ? "Expired" : q.Status.ToString(), q.Currency, q.PlanCode, interval = q.Interval.ToString(),
        q.Lines, q.Subtotal, q.VatRate, q.Vat, q.Total, q.IssuedOn, q.ValidUntil, q.Notes, q.CustomerName, q.CustomerEmail, q.SentAt, q.SentBy, q.DecidedAt, q.DecisionNote,
    };

    private static string Label(LeadStage s) => s switch { LeadStage.Proposal => "Proposal sent", _ => s.ToString() };
    private static string Label(LeadSource s) => s switch { LeadSource.Signup => "self sign-up", _ => s.ToString().ToLowerInvariant() };
}
