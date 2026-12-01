using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Employees;
using Ecosys.Payroll.Domain.Hr;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record InternalApplyBody(string? CoverNote);

/// <summary>
/// The internal vacancies board: current employees see posted jobs they are eligible for (whatever the audience: internal
/// jobs only appear here) and apply with their own employee record. Lives under /recruitment so the Recruitment plan
/// feature gates it. The salary range is shown only to someone who holds <c>salary.read</c>.
/// </summary>
public static class InternalVacancyEndpoints
{
    public const string Source = "Internal";

    public static void MapInternalVacancies(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/recruitment/vacancies").RequireAuthorization();

        g.MapGet("", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var me = await CurrentEmployeeAsync(ctx, db, ct);
            var today = BusinessClock.Today();
            var since = await InPostSinceAsync(db, me, ct);
            var jobs = await PostedAsync(db, today, null, ct);
            var mine = await db.JobApplications.AsNoTracking().Where(a => a.EmployeeId == me.Id).OrderByDescending(a => a.CreatedAt)
                .Select(a => new { a.Id, a.JobRequisitionId, a.Stage, a.CreatedAt }).ToListAsync(ct);
            var deptIds = jobs.Where(r => r.DepartmentId != null).Select(r => r.DepartmentId!.Value).ToList();
            var branchIds = jobs.Where(r => r.BranchId != null).Select(r => r.BranchId!.Value).ToList();
            var depts = await db.Departments.Where(d => deptIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
            var branches = await db.Branches.Where(b => branchIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, b => b.Location ?? b.Name, ct);
            var entities = await db.LegalEntities.ToDictionaryAsync(l => l.Id, l => l.Name, ct);
            var pay = ctx.Has(Permissions.SalaryRead);

            var vacancies = jobs.Where(r => OpenTo(r, me)).Select(r =>
            {
                var applied = mine.FirstOrDefault(a => a.JobRequisitionId == r.Id && a.Stage != ApplicationStage.Withdrawn);
                var why = Ineligible(r, me, since, today);
                return new
                {
                    r.Id, r.Title, company = entities.GetValueOrDefault(r.LegalEntityId), department = r.DepartmentId is { } d ? depts.GetValueOrDefault(d) : null,
                    location = r.BranchId is { } b ? branches.GetValueOrDefault(b) : null, r.EmploymentType, r.Description, r.ClosingDate, r.Openings, r.PublishedAt,
                    internalOnly = !OnPublicPage(r, today), r.MinimumMonthsInPost,
                    salaryMin = pay ? r.SalaryMin : null, salaryMax = pay ? r.SalaryMax : null,
                    canApply = why is null && applied is null, ineligibleReason = why,
                    application = applied is null ? null : new { applied.Id, applied.CreatedAt, status = Progress(applied.Stage) },
                };
            }).ToList();
            // Their own applications, including closed jobs and withdrawn ones, so they can follow what happened.
            var titles = await db.JobRequisitions.Where(r => mine.Select(m => m.JobRequisitionId).Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Title, ct);
            var applications = mine.Select(a => new
            {
                a.Id, a.JobRequisitionId, job = titles.GetValueOrDefault(a.JobRequisitionId), a.CreatedAt, status = Progress(a.Stage),
                canWithdraw = a.Stage is ApplicationStage.Applied or ApplicationStage.Screening or ApplicationStage.Interview,
            });
            return Results.Ok(new { vacancies, applications });
        });

        g.MapPost("/{id:guid}/apply", async (Guid id, InternalApplyBody body, ITenantContext ctx, PayrollDbContext db, AuditService audit, NotificationService notify, CancellationToken ct) =>
        {
            var me = await CurrentEmployeeAsync(ctx, db, ct);
            var today = BusinessClock.Today();
            var r = (await PostedAsync(db, today, id, ct)).FirstOrDefault(x => OpenTo(x, me))
                ?? throw new NotFoundException(nameof(JobRequisition), id); // not posted, closed, or not open to their company
            if (Ineligible(r, me, await InPostSinceAsync(db, me, ct), today) is { } why) throw new DomainException(why, "NOT_ELIGIBLE");
            if (await db.JobApplications.AnyAsync(a => a.JobRequisitionId == id && a.EmployeeId == me.Id && a.Stage != ApplicationStage.Withdrawn, ct))
                throw new DomainException("You have already applied for this job.", "DUPLICATE");
            var note = (body.CoverNote ?? "").Trim();
            if (note.Length > 3000) throw new DomainException("Keep your note under 3,000 characters.", "VALIDATION");
            var email = me.Email ?? await db.Users.Where(u => u.Id == ctx.UserId).Select(u => u.Email).FirstOrDefaultAsync(ct)
                ?? throw new DomainException("Your employee record has no email address. Ask HR to add one.", "VALIDATION");

            var app = new JobApplication
            {
                LegalEntityId = r.LegalEntityId, JobRequisitionId = id, EmployeeId = me.Id, FirstName = me.FirstName, LastName = me.LastName, Email = email, Phone = me.Phone,
                Source = Source, CoverNote = note.Length == 0 ? null : note,
            };
            db.JobApplications.Add(app);
            audit.Record("recruitment.application.internal", nameof(JobApplication), app.Id, new { r.Reference, me.EmployeeNumber }, r.LegalEntityId);
            notify.Send(NotificationChannel.Email, email, me.FirstName, "recruitment.internal.received", new Dictionary<string, string?> { ["job"] = r.Title }, nameof(JobApplication), app.Id);
            // Telling the line manager is the employer's choice (their company's setting), and off unless switched on.
            var tell = await db.LegalEntities.Where(l => l.Id == me.LegalEntityId).Select(l => l.Settings.NotifyManagerOfInternalApplications).FirstOrDefaultAsync(ct);
            if (tell && me.ReportingManagerId is { } mid
                && await db.Employees.Where(e => e.Id == mid && e.TerminationDate == null).Select(e => new { e.Email, e.FirstName }).FirstOrDefaultAsync(ct) is { Email: { Length: > 0 } managerEmail } manager)
                notify.Send(NotificationChannel.Email, managerEmail, manager.FirstName, "recruitment.internal.manager",
                    new Dictionary<string, string?> { ["employee"] = $"{me.FirstName} {me.LastName}", ["job"] = r.Title }, nameof(JobApplication), app.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { applicationId = app.Id, status = Progress(app.Stage), managerNotified = tell && me.ReportingManagerId is not null });
        });

        g.MapPost("/applications/{id:guid}/withdraw", async (Guid id, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            var me = await CurrentEmployeeAsync(ctx, db, ct);
            var a = await db.JobApplications.FirstOrDefaultAsync(x => x.Id == id && x.EmployeeId == me.Id, ct) ?? throw new NotFoundException(nameof(JobApplication), id);
            if (a.Stage is not (ApplicationStage.Applied or ApplicationStage.Screening or ApplicationStage.Interview))
                throw new InvalidStateException("This application can't be withdrawn here any more. Speak to HR.");
            a.Stage = ApplicationStage.Withdrawn;
            audit.Record("recruitment.application.withdrawn", nameof(JobApplication), a.Id, new { by = "applicant" }, a.LegalEntityId);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    /// <summary>The caller's own current employee record; the board is for people employed here now.</summary>
    private static async Task<Employee> CurrentEmployeeAsync(ITenantContext ctx, PayrollDbContext db, CancellationToken ct)
    {
        if (ctx.EmployeeId is not { } id) throw new ForbiddenException("Internal vacancies are for employees. Your account isn't linked to an employee record.");
        var today = BusinessClock.Today();
        return await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && (e.TerminationDate == null || e.TerminationDate >= today), ct)
            ?? throw new ForbiddenException("Internal vacancies are for current employees.");
    }

    /// <summary>Posted jobs that are open and not past their closing date, whatever their audience.</summary>
    private static Task<List<JobRequisition>> PostedAsync(PayrollDbContext db, DateOnly today, Guid? id, CancellationToken ct)
    {
        var q = db.JobRequisitions.AsNoTracking().Where(r => r.IsPublished && r.Status == RequisitionStatus.Open && (r.ClosingDate == null || r.ClosingDate >= today));
        if (id is { } one) q = q.Where(r => r.Id == one);
        return q.OrderByDescending(r => r.PublishedAt).ToListAsync(ct);
    }

    /// <summary>On the public careers page today. Everything else posted is internal only (for now).</summary>
    public static bool OnPublicPage(JobRequisition r, DateOnly today) =>
        r.Audience == JobAudience.Public || (r.Audience == JobAudience.InternalFirst && r.PublicFrom is { } from && from <= today);

    /// <summary>Listed for this employee at all: their company is among those the job is open to.</summary>
    private static bool OpenTo(JobRequisition r, Employee me) => r.InternalLegalEntityIds.Count == 0 || r.InternalLegalEntityIds.Contains(me.LegalEntityId);

    /// <summary>Why this employee can see the job but not apply, or null.</summary>
    private static string? Ineligible(JobRequisition r, Employee me, DateOnly inPostSince, DateOnly today)
    {
        if (r.HiringManagerEmployeeId == me.Id) return "You are this job's hiring manager.";
        if (r.MinimumMonthsInPost is { } months and > 0 && inPostSince.AddMonths(months) > today)
            return $"Open to staff with at least {months} month{(months == 1 ? "" : "s")} in their current role. You can apply from {inPostSince.AddMonths(months):d MMM yyyy}.";
        return null;
    }

    /// <summary>
    /// When the employee started their current role: the earliest of the unbroken run of employment records with their
    /// present job title, or their hire date without history.
    /// </summary>
    public static async Task<DateOnly> InPostSinceAsync(PayrollDbContext db, Employee me, CancellationToken ct)
    {
        var records = await db.EmploymentRecords.AsNoTracking().Where(r => r.EmployeeId == me.Id).OrderByDescending(r => r.EffectiveFrom)
            .Select(r => new { r.EffectiveFrom, r.JobTitle }).ToListAsync(ct);
        var since = me.HireDate;
        foreach (var r in records)
        {
            if (!string.Equals(r.JobTitle ?? "", me.JobTitle ?? "", StringComparison.OrdinalIgnoreCase)) break;
            since = r.EffectiveFrom;
        }
        return since < me.HireDate ? me.HireDate : since;
    }

    /// <summary>What the applicant is told: progress, never HR's notes or reasons.</summary>
    private static string Progress(ApplicationStage s) => s switch
    {
        ApplicationStage.Applied or ApplicationStage.Screening => "Under review",
        ApplicationStage.Interview => "Interview",
        ApplicationStage.Offer => "Offer",
        ApplicationStage.Hired => "Successful",
        ApplicationStage.Rejected => "Not taken forward",
        _ => "Withdrawn",
    };
}
