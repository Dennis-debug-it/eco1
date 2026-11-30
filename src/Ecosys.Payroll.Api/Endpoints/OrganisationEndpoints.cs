using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record GeneratePeriodsRequest(int Year, int PayDay = 28);

/// <summary>Builds the period calendar for a pay frequency. Weekly periods run Monday–Sunday and belong to the year in which they end.</summary>
public static class PeriodCalendar
{
    public static IEnumerable<(DateOnly Start, DateOnly End, DateOnly PayDate, string Name)> Generate(PayFrequency frequency, int year, int payDay)
    {
        switch (frequency)
        {
            case PayFrequency.Weekly:
                var monday = new DateOnly(year, 1, 1);
                while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(-1);
                for (var w = 1; ; w++)
                {
                    var end = monday.AddDays(6);
                    if (end.Year > year) yield break;
                    if (end.Year == year) yield return (monday, end, end.AddDays(-2) /* Friday */, $"Week {w:D2} {year} ({monday:dd MMM}–{end:dd MMM})");
                    monday = monday.AddDays(7);
                }
            case PayFrequency.SemiMonthly:
                for (var m = 1; m <= 12; m++)
                {
                    var first = new DateOnly(year, m, 1);
                    var mid = new DateOnly(year, m, 15);
                    var last = first.AddMonths(1).AddDays(-1);
                    yield return (first, mid, mid, $"{first:MMMM yyyy} (1st half)");
                    yield return (mid.AddDays(1), last, last, $"{first:MMMM yyyy} (2nd half)");
                }
                yield break;
            default:
                for (var m = 1; m <= 12; m++)
                {
                    var start = new DateOnly(year, m, 1);
                    yield return (start, start.AddMonths(1).AddDays(-1), new DateOnly(year, m, Math.Min(payDay, DateTime.DaysInMonth(year, m))), start.ToString("MMMM yyyy"));
                }
                yield break;
        }
    }
}

public static class OrganisationEndpoints
{
    /// <summary>The employer PIN goes on every P10 return and NSSF/SHA schedule, so a typo here breaks every filing.</summary>
    private static void ValidateEntity(LegalEntity e)
    {
        e.TaxPin = KenyaIdentifiers.NormalisePin(e.TaxPin) ?? "";
        if (e.Jurisdiction == "KE" && !KenyaIdentifiers.IsValidPin(e.TaxPin, individual: false))
            throw new DomainException("Employer KRA PIN should be 11 characters: P (or A for a sole proprietor), nine digits and a letter, e.g. P051234567A.", "VALIDATION");
        if (!string.IsNullOrWhiteSpace(e.Phone))
            e.Phone = KenyaIdentifiers.NormalisePhone(e.Phone) ?? throw new DomainException($"Phone '{e.Phone}' isn't a valid number.", "VALIDATION");
        e.Settings ??= new PayrollSettings();
        if (e.Settings.MinimumApprovals is < 1 or > 5) throw new DomainException("Approvers needed must be between 1 and 5.", "VALIDATION");
    }

    private static readonly Domain.Employees.EmploymentStatus[] OnTheBooks =
        [Domain.Employees.EmploymentStatus.Active, Domain.Employees.EmploymentStatus.OnLeave, Domain.Employees.EmploymentStatus.Suspended];

    public static void MapOrganisation(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/organisation").RequireAuthorization();

        // ---- Letterhead: logo or header artwork, brand colour and details, used on letters and payslips ----
        g.MapGet("/legal-entities/{id:guid}/letterhead", async (Guid id, LetterheadService svc, CancellationToken ct) =>
        {
            var l = await svc.GetAsync(id, ct);
            return Results.Ok(new { l.Layout, l.BrandColour, l.Tagline, l.Website, l.PostalAddress, l.FooterText, l.ShowRegistrationDetails, hasLogo = l.LogoFileId != null, hasHeader = l.HeaderImageFileId != null });
        });
        g.MapPut("/legal-entities/{id:guid}/letterhead", async (Guid id, LetterheadRequest body, LetterheadService svc, CancellationToken ct) =>
        {
            await svc.SaveAsync(id, body, ct);
            return Results.NoContent();
        });
        g.MapPost("/legal-entities/{id:guid}/letterhead/{kind:regex(^(logo|header)$)}", async (Guid id, string kind, HttpRequest http, LetterheadService svc, CancellationToken ct) =>
        {
            var form = await http.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? throw new DomainException("Choose an image.", "VALIDATION");
            Uploads.EnsureSize(file);
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var l = await svc.UploadAsync(id, kind, file.FileName, ms.ToArray(), ct);
            return Results.Ok(new { l.Layout, hasLogo = l.LogoFileId != null, hasHeader = l.HeaderImageFileId != null });
        }).DisableAntiforgery();
        g.MapDelete("/legal-entities/{id:guid}/letterhead/{kind:regex(^(logo|header)$)}", async (Guid id, string kind, LetterheadService svc, CancellationToken ct) =>
        {
            await svc.RemoveAsync(id, kind, ct);
            return Results.NoContent();
        });
        g.MapGet("/legal-entities/{id:guid}/letterhead/{kind:regex(^(logo|header)$)}", async (Guid id, string kind, LetterheadService svc, CancellationToken ct) =>
            await svc.ImageAsync(id, kind, ct) is { } img ? Results.File(img.Content, img.ContentType, img.FileName) : Results.NotFound());
        g.MapGet("/legal-entities/{id:guid}/letterhead/preview", async (Guid id, LetterheadService svc, PayrollDbContext db, CancellationToken ct) =>
        {
            await svc.GetAsync(id, ct); // permission and scope
            var le = await db.LegalEntities.FirstAsync(e => e.Id == id, ct);
            return Results.File(Ecosys.Payroll.Infrastructure.Documents.HrDocumentRenderer.SampleLetter(le, await svc.BrandAsync(id, ct)), "application/pdf", "letterhead-preview.pdf");
        });

        // Organogram data: people by reporting line and, with the HR suite, positions by "reports to" (including vacant
        // seats). Names, titles, departments and grades only: no pay. Part of every plan.
        g.MapGet("/chart", async (ITenantContext ctx, PayrollDbContext db, Ecosys.Payroll.Infrastructure.Services.Saas.SubscriptionService subs, CancellationToken ct) =>
        {
            ctx.Require(Permissions.EmployeesRead);
            var scoped = ctx.LegalEntityIds;
            var emps = await db.Employees.Where(e => OnTheBooks.Contains(e.Status) && (scoped.Count == 0 || scoped.Contains(e.LegalEntityId)))
                .Select(e => new { e.Id, e.FirstName, e.LastName, e.EmployeeNumber, e.JobTitle, e.DepartmentId, e.ReportingManagerId, e.PositionId, e.Status, e.LegalEntityId })
                .ToListAsync(ct);
            var depts = await db.Departments.ToDictionaryAsync(d => d.Id, d => d.Name, ct);
            var positions = await db.Positions.Where(p => p.IsActive && (scoped.Count == 0 || scoped.Contains(p.LegalEntityId))).ToListAsync(ct);
            var posById = positions.ToDictionary(p => p.Id);
            var active = emps.ToDictionary(e => e.Id);
            // Managers who have left (or sit outside the caller's companies) are not on the chart: their reports show at the top, flagged.
            var leftIds = emps.Where(e => e.ReportingManagerId is { } m && !active.ContainsKey(m)).Select(e => e.ReportingManagerId!.Value).Distinct().ToList();
            var left = await db.Employees.Where(e => leftIds.Contains(e.Id)).Select(e => new { e.Id, name = e.FirstName + " " + e.LastName }).ToDictionaryAsync(e => e.Id, e => e.name, ct);

            var people = emps.Select(e =>
            {
                var pos = e.PositionId is { } pid ? posById.GetValueOrDefault(pid) : null;
                var missing = e.ReportingManagerId is { } m && !active.ContainsKey(m);
                return new
                {
                    e.Id, name = $"{e.FirstName} {e.LastName}", e.EmployeeNumber, jobTitle = e.JobTitle ?? pos?.Title, e.DepartmentId,
                    department = e.DepartmentId is { } d ? depts.GetValueOrDefault(d) : null, managerId = missing ? null : e.ReportingManagerId,
                    formerManager = missing ? left.GetValueOrDefault(e.ReportingManagerId!.Value) ?? "someone not on this chart" : null,
                    grade = pos?.Grade, e.PositionId, status = e.Status.ToString(),
                };
            }).ToList();

            var ent = await subs.GetEntitlementsAsync(ctx.RequireTenant(), ct);
            object? positionNodes = null;
            if (ent.Has(Domain.Billing.PlanFeatures.PeopleRecords) && positions.Count > 0)
            {
                var holders = emps.Where(e => e.PositionId != null).GroupBy(e => e.PositionId!.Value).ToDictionary(g => g.Key, g => g.ToList());
                positionNodes = positions.Select(p =>
                {
                    var hs = holders.GetValueOrDefault(p.Id) ?? [];
                    // Without an explicit "reports to", infer it from where the holders' managers sit.
                    var parent = p.ReportsToPositionId is { } r && posById.ContainsKey(r) ? r : (Guid?)null;
                    var inferred = false;
                    if (parent is null && p.ReportsToPositionId is null)
                    {
                        parent = hs.Select(h => h.ReportingManagerId is { } m && active.TryGetValue(m, out var mgr) ? mgr.PositionId : null)
                            .Where(x => x is not null && x != p.Id).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault();
                        inferred = parent is not null;
                    }
                    return new
                    {
                        p.Id, p.Code, p.Title, p.Grade, p.DepartmentId, department = p.DepartmentId is { } d ? depts.GetValueOrDefault(d) : null,
                        parentId = parent, parentInferred = inferred, budgeted = p.BudgetedHeadcount,
                        holders = hs.Select(h => new { h.Id, name = $"{h.FirstName} {h.LastName}" }), vacancies = Math.Max(0, p.BudgetedHeadcount - hs.Count),
                    };
                }).ToList();
            }
            return Results.Ok(new { people, positions = positionNodes });
        });

        g.MapGet("/legal-entities", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.LegalEntities.AsQueryable();
            if (ctx.LegalEntityIds.Count > 0) q = q.Where(e => ctx.LegalEntityIds.Contains(e.Id));
            return Results.Ok(await q.OrderBy(e => e.Name).ToListAsync(ct));
        });
        g.MapPost("/legal-entities", async (LegalEntity body, ITenantContext ctx, PayrollDbContext db, AuditService audit, Ecosys.Payroll.Infrastructure.Services.Saas.SubscriptionService plan, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            await plan.EnsureCanAddLegalEntityAsync(ct);
            body.Id = Guid.NewGuid(); body.TenantId = ctx.RequireTenant();
            ValidateEntity(body);
            if (!ctx.Has(Permissions.PayrollPolicyManage)) ApprovalWorkflowGuard.CopyTo(new PayrollSettings(), body.Settings); // the default (strictest) workflow
            db.LegalEntities.Add(body);
            audit.Record("legal_entity.created", nameof(LegalEntity), body.Id, new { body.Name, body.TaxPin });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/payroll/organisation/legal-entities/{body.Id}", body);
        });
        g.MapPut("/legal-entities/{id:guid}", async (Guid id, LegalEntity body, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage); ctx.RequireLegalEntity(id);
            var e = await db.LegalEntities.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(LegalEntity), id);
            ValidateEntity(body);
            ApprovalWorkflowGuard.Guard(ctx, audit, e, body.Settings);
            e.Name = body.Name; e.RegistrationNumber = body.RegistrationNumber; e.TaxPin = body.TaxPin; e.NssfEmployerNumber = body.NssfEmployerNumber; e.ShifEmployerNumber = body.ShifEmployerNumber;
            e.NitaRegistrationNumber = body.NitaRegistrationNumber; e.Address = body.Address; e.Email = body.Email; e.Phone = body.Phone; e.CurrencyCode = body.CurrencyCode;
            e.FinancialYearStartMonth = body.FinancialYearStartMonth; e.IsActive = body.IsActive; e.Settings = body.Settings;
            audit.Record("legal_entity.updated", nameof(LegalEntity), id, new { e.Name, e.Settings });
            await db.SaveChangesAsync(ct);
            return Results.Ok(e);
        });

        Crud<Branch>(g, "branches", (e, b) => { e.Code = b.Code; e.Name = b.Name; e.Location = b.Location; e.IsActive = b.IsActive; });
        Crud<Department>(g, "departments", (e, b) => { e.Code = b.Code; e.Name = b.Name; e.ParentDepartmentId = b.ParentDepartmentId; e.ManagerEmployeeId = b.ManagerEmployeeId; e.DefaultCostCentreId = b.DefaultCostCentreId; e.IsActive = b.IsActive; });
        Crud<CostCentre>(g, "cost-centres", (e, b) => { e.Code = b.Code; e.Name = b.Name; e.GlSegment = b.GlSegment; e.IsActive = b.IsActive; });
        Crud<PayrollGroup>(g, "payroll-groups", (e, b) => { e.Code = b.Code; e.Name = b.Name; e.Frequency = b.Frequency; e.PayDay = b.PayDay; e.Description = b.Description; e.IsActive = b.IsActive; });

        g.MapGet("/payroll-groups/{groupId:guid}/periods", async (Guid groupId, PayrollDbContext db, CancellationToken ct) =>
            Results.Ok(await db.PayrollPeriods.Where(p => p.PayrollGroupId == groupId).OrderByDescending(p => p.PeriodStart).ToListAsync(ct)));

        g.MapPost("/payroll-groups/{groupId:guid}/periods/generate", async (Guid groupId, GeneratePeriodsRequest req, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var group = await db.PayrollGroups.FirstOrDefaultAsync(x => x.Id == groupId, ct) ?? throw new NotFoundException(nameof(PayrollGroup), groupId);
            ctx.RequireLegalEntity(group.LegalEntityId);
            var existing = await db.PayrollPeriods.Where(p => p.PayrollGroupId == groupId && p.PeriodEnd.Year == req.Year).Select(p => p.PeriodStart).ToHashSetAsync(ct);
            var created = 0;
            foreach (var (start, end, payDate, name) in PeriodCalendar.Generate(group.Frequency, req.Year, req.PayDay))
            {
                if (existing.Contains(start)) continue;
                db.PayrollPeriods.Add(new PayrollPeriod { LegalEntityId = group.LegalEntityId, PayrollGroupId = groupId, Name = name, PeriodStart = start, PeriodEnd = end, PayDate = payDate });
                created++;
            }
            audit.Record("payroll_periods.generated", nameof(PayrollGroup), groupId, new { req.Year, created });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { created });
        });
    }

    /// <summary>Standard list/create/update/delete for legal-entity-scoped lookup entities.</summary>
    private static void Crud<T>(RouteGroupBuilder g, string path, Action<T, T> apply) where T : LegalEntityScopedEntity
    {
        g.MapGet($"/{path}", async (Guid? legalEntityId, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.Set<T>().AsQueryable();
            if (legalEntityId is { } le) q = q.Where(x => x.LegalEntityId == le);
            if (ctx.LegalEntityIds.Count > 0) q = q.Where(x => ctx.LegalEntityIds.Contains(x.LegalEntityId));
            return Results.Ok(await q.OrderBy(x => x.CreatedAt).ToListAsync(ct));
        });
        g.MapPost($"/{path}", async (T body, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage); ctx.RequireLegalEntity(body.LegalEntityId);
            body.Id = Guid.NewGuid(); body.TenantId = ctx.RequireTenant();
            db.Set<T>().Add(body);
            audit.Record($"{typeof(T).Name.ToLowerInvariant()}.created", typeof(T).Name, body.Id, null, body.LegalEntityId);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/payroll/organisation/{path}/{body.Id}", body);
        });
        g.MapPut($"/{path}/{{id:guid}}", async (Guid id, T body, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var e = await db.Set<T>().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(typeof(T).Name, id);
            ctx.RequireLegalEntity(e.LegalEntityId);
            apply(e, body);
            audit.Record($"{typeof(T).Name.ToLowerInvariant()}.updated", typeof(T).Name, id, null, e.LegalEntityId);
            await db.SaveChangesAsync(ct);
            return Results.Ok(e);
        });
        g.MapDelete($"/{path}/{{id:guid}}", async (Guid id, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var e = await db.Set<T>().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(typeof(T).Name, id);
            ctx.RequireLegalEntity(e.LegalEntityId);
            db.Set<T>().Remove(e); // soft delete
            audit.Record($"{typeof(T).Name.ToLowerInvariant()}.deleted", typeof(T).Name, id, null, e.LegalEntityId);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}

/// <summary>
/// The payroll approval workflow in <see cref="PayrollSettings"/>. Only <c>payroll.policy</c> holders (tenant administrators) may
/// change it: an HR administrator manages the organisation but must not be able to let one person prepare and approve payroll.
/// Any weakening is audited separately so it stands out in the audit trail.
/// </summary>
public static class ApprovalWorkflowGuard
{
    public static bool Same(PayrollSettings a, PayrollSettings b) =>
        a.AllowPreparerToApprove == b.AllowPreparerToApprove && a.RequireReviewBeforeApproval == b.RequireReviewBeforeApproval && a.MinimumApprovals == b.MinimumApprovals;

    public static void CopyTo(PayrollSettings from, PayrollSettings to)
    {
        to.AllowPreparerToApprove = from.AllowPreparerToApprove; to.RequireReviewBeforeApproval = from.RequireReviewBeforeApproval; to.MinimumApprovals = from.MinimumApprovals;
    }

    public static void Guard(ITenantContext ctx, AuditService audit, LegalEntity entity, PayrollSettings proposed)
    {
        var current = entity.Settings;
        if (Same(current, proposed)) return;
        if (!ctx.Has(Permissions.PayrollPolicyManage))
            throw new ForbiddenException("Only a tenant administrator can change the payroll approval workflow.");
        var weakened = (proposed.AllowPreparerToApprove && !current.AllowPreparerToApprove)
            || (!proposed.RequireReviewBeforeApproval && current.RequireReviewBeforeApproval)
            || proposed.MinimumApprovals < current.MinimumApprovals;
        var change = new
        {
            before = new { current.AllowPreparerToApprove, current.RequireReviewBeforeApproval, current.MinimumApprovals },
            after = new { proposed.AllowPreparerToApprove, proposed.RequireReviewBeforeApproval, proposed.MinimumApprovals },
        };
        audit.Record(weakened ? "payroll.policy.weakened" : "payroll.policy.changed", nameof(LegalEntity), entity.Id, change, entity.Id);
    }
}
