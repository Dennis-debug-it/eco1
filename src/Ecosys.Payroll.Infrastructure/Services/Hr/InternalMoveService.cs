using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Compensation;
using Ecosys.Payroll.Domain.Employees;
using Ecosys.Payroll.Domain.Hr;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services.Hr;

/// <summary>
/// Moves an employee into a job they won internally, in their own company. The new salary is an effective-dated
/// assignment created at once (payroll uses it for any period from the start date, whenever the run is calculated). The
/// employee record changes on the start date: straight away if it has come, otherwise by <see cref="ScheduledMoveJob"/>,
/// because the record holds the job they do today and departments, cost centres and reports read it.
/// </summary>
public sealed class InternalMoveService(PayrollDbContext db, ITenantContext tenant, AuditService audit)
{
    public const string JobName = "Scheduled moves";

    /// <summary>Records the move and its new salary; applies it now when the start date has arrived. Doesn't save.</summary>
    public async Task<ScheduledMove> ScheduleAsync(JobApplication app, JobRequisition reqn, Employee emp, decimal basic, DateOnly start, HireRequest req, CancellationToken ct)
    {
        if (await FinalisedThroughAsync(emp.LegalEntityId, ct) is { } through && start <= through)
            throw new InvalidStateException($"Payroll is finalised through {through:yyyy-MM-dd}; agree a start date after that for the move.");
        if (req.ReportingManagerId is { } rm && (rm == emp.Id || !await db.Employees.AnyAsync(e => e.Id == rm && e.TerminationDate == null, ct)))
            throw new DomainException("Choose a current employee, other than the mover, as the new line manager.", "VALIDATION");
        if (await db.ScheduledMoves.AnyAsync(m => m.EmployeeId == emp.Id && m.Status == ScheduledMoveStatus.Scheduled, ct))
            throw new InvalidStateException("The employee already has a move waiting for its start date. Cancel it first.");
        var today = BusinessClock.Today();
        if (start <= today && await db.EmploymentRecords.AnyAsync(r => r.EmployeeId == emp.Id && r.EffectiveTo == null && r.EffectiveFrom >= start, ct))
            throw new InvalidStateException("The employee already has a change on or after the start date.");

        var entity = await db.LegalEntities.FirstAsync(l => l.Id == emp.LegalEntityId, ct);
        var pay = await db.EmployeeSalaryAssignments.Include(a => a.Lines).Where(a => a.EmployeeId == emp.Id && a.EffectiveTo == null).OrderByDescending(a => a.EffectiveFrom).FirstOrDefaultAsync(ct);
        if (pay is not null && pay.EffectiveFrom >= start) throw new InvalidStateException("The employee already has a salary change on or after the start date.");
        if (pay is not null) pay.EffectiveTo = start.AddDays(-1);
        var next = new EmployeeSalaryAssignment
        {
            LegalEntityId = emp.LegalEntityId, EmployeeId = emp.Id, SalaryStructureId = pay?.SalaryStructureId, CurrencyCode = pay?.CurrencyCode ?? entity.CurrencyCode,
            EffectiveFrom = start, ChangeReason = $"Internal move via {reqn.Reference}", ApprovedBy = tenant.UserId,
        };
        PayBasisRules.Apply(next, PayBasis.Monthly, basic, null, entity); // the offer is a monthly salary
        // Existing allowances carry over for HR to review.
        foreach (var l in pay?.Lines ?? []) next.Lines.Add(new EmployeeSalaryAssignmentLine { TenantId = emp.TenantId, EmployeeSalaryAssignmentId = next.Id, SalaryComponentId = l.SalaryComponentId, Method = l.Method, Amount = l.Amount, Rate = l.Rate });
        db.EmployeeSalaryAssignments.Add(next);

        var move = new ScheduledMove
        {
            TenantId = emp.TenantId, LegalEntityId = emp.LegalEntityId, EmployeeId = emp.Id, JobApplicationId = app.Id, JobRequisitionId = reqn.Id, Reference = reqn.Reference,
            EffectiveFrom = start, JobTitle = app.OfferJobTitle ?? reqn.Title,
            DepartmentId = req.DepartmentId ?? reqn.DepartmentId ?? emp.DepartmentId, BranchId = req.BranchId ?? reqn.BranchId ?? emp.BranchId,
            CostCentreId = req.CostCentreId ?? emp.CostCentreId, PositionId = reqn.PositionId ?? emp.PositionId, ReportingManagerId = req.ReportingManagerId ?? emp.ReportingManagerId,
            SalaryAssignmentId = next.Id, PreviousSalaryAssignmentId = pay?.Id,
        };
        db.ScheduledMoves.Add(move);
        audit.Record("recruitment.move_scheduled", nameof(ScheduledMove), move.Id, new { emp.EmployeeNumber, reqn.Reference, start, move.JobTitle }, emp.LegalEntityId);
        if (start <= today) Apply(move, emp, await db.EmploymentRecords.Where(r => r.EmployeeId == emp.Id && r.EffectiveTo == null).ToListAsync(ct));
        return move;
    }

    /// <summary>For the job: applies one move that has reached its start date, if it is still waiting. Saves.</summary>
    public async Task<bool> ApplyDueAsync(Guid moveId, DateOnly today, CancellationToken ct)
    {
        var move = await db.ScheduledMoves.FirstOrDefaultAsync(m => m.Id == moveId, ct);
        if (move is not { Status: ScheduledMoveStatus.Scheduled } || move.EffectiveFrom > today) return false;
        var emp = await db.Employees.FirstAsync(e => e.Id == move.EmployeeId, ct);
        if (emp.TerminationDate is { } left && left < move.EffectiveFrom)
        {
            // They left before the move began: nothing to move into, and no new salary after they've gone.
            await UndoAsync(move, "The employee left before the start date.", ct);
            audit.Record("recruitment.move_cancelled", nameof(ScheduledMove), move.Id, new { emp.EmployeeNumber, move.Reference, reason = move.CancellationReason }, move.LegalEntityId);
        }
        else Apply(move, emp, await db.EmploymentRecords.Where(r => r.EmployeeId == emp.Id && r.EffectiveTo == null).ToListAsync(ct));
        await db.SaveChangesAsync(ct); // xmin on the move: a second server applying it at the same moment fails here
        return true;
    }

    /// <summary>HR calls a move off before it starts: the new salary goes, the old one carries on, the applicant is back at Offer.</summary>
    public async Task<ScheduledMove> CancelAsync(Guid moveId, string reason, CancellationToken ct)
    {
        tenant.Require(Permissions.HrRecruitment); tenant.Require(Permissions.EmployeesWrite);
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Say why the move is called off.", "VALIDATION");
        var move = await db.ScheduledMoves.FirstOrDefaultAsync(m => m.Id == moveId, ct) ?? throw new NotFoundException(nameof(ScheduledMove), moveId);
        tenant.RequireLegalEntity(move.LegalEntityId);
        if (move.Status != ScheduledMoveStatus.Scheduled) throw new InvalidStateException(move.Status == ScheduledMoveStatus.Applied
            ? "The move has already taken effect. Change the employee's record and salary instead." : "The move was already cancelled.");
        if (await FinalisedThroughAsync(move.LegalEntityId, ct) is { } through && move.EffectiveFrom <= through)
            throw new InvalidStateException($"Payroll is finalised through {through:yyyy-MM-dd}, which already paid the new salary. Change the salary instead.");
        await UndoAsync(move, reason.Trim(), ct);
        var app = await db.JobApplications.FirstAsync(a => a.Id == move.JobApplicationId, ct);
        app.Stage = ApplicationStage.Offer; app.HiredEmployeeId = null;
        var reqn = await db.JobRequisitions.FirstAsync(r => r.Id == move.JobRequisitionId, ct);
        if (reqn.Status == RequisitionStatus.Filled) reqn.Status = RequisitionStatus.Open;
        audit.Record("recruitment.move_cancelled", nameof(ScheduledMove), move.Id, new { move.Reference, move.EffectiveFrom, reason = move.CancellationReason }, move.LegalEntityId);
        await db.SaveChangesAsync(ct);
        return move;
    }

    /// <summary>The employee record takes the new job from the start date, with a new employment record.</summary>
    private void Apply(ScheduledMove move, Employee emp, List<EmploymentRecord> open)
    {
        // A change made on or after the start date (an edit before the job ran) keeps its day; the move follows it.
        var from = open.Count == 0 ? move.EffectiveFrom : new[] { move.EffectiveFrom, open.Max(r => r.EffectiveFrom).AddDays(1) }.Max();
        foreach (var r in open) r.EffectiveTo = from.AddDays(-1);
        var before = new { emp.JobTitle, emp.DepartmentId, emp.PositionId, emp.ReportingManagerId };
        emp.JobTitle = move.JobTitle; emp.DepartmentId = move.DepartmentId; emp.BranchId = move.BranchId; emp.CostCentreId = move.CostCentreId;
        emp.PositionId = move.PositionId; emp.ReportingManagerId = move.ReportingManagerId;
        db.EmploymentRecords.Add(new EmploymentRecord
        {
            TenantId = emp.TenantId, LegalEntityId = emp.LegalEntityId, EmployeeId = emp.Id, EffectiveFrom = from, EmploymentType = emp.EmploymentType, Status = emp.Status,
            JobTitle = emp.JobTitle, DepartmentId = emp.DepartmentId, BranchId = emp.BranchId, CostCentreId = emp.CostCentreId, PayrollGroupId = emp.PayrollGroupId,
            ChangeReason = $"Internal move via {move.Reference}",
        });
        move.Status = ScheduledMoveStatus.Applied; move.AppliedAt = DateTimeOffset.UtcNow;
        audit.Record("recruitment.moved_internally", nameof(ScheduledMove), move.Id,
            new { emp.EmployeeNumber, move.Reference, start = from, before, after = new { emp.JobTitle, emp.DepartmentId, emp.PositionId, emp.ReportingManagerId } }, move.LegalEntityId);
    }

    private async Task UndoAsync(ScheduledMove move, string reason, CancellationToken ct)
    {
        var added = await db.EmployeeSalaryAssignments.FirstOrDefaultAsync(a => a.Id == move.SalaryAssignmentId, ct);
        if (added is not null) { added.IsDeleted = true; added.DeletedAt = DateTimeOffset.UtcNow; }
        if (move.PreviousSalaryAssignmentId is { } prev && await db.EmployeeSalaryAssignments.FirstOrDefaultAsync(a => a.Id == prev, ct) is { } previous
            && previous.EffectiveTo == move.EffectiveFrom.AddDays(-1))
            previous.EffectiveTo = null;
        move.Status = ScheduledMoveStatus.Cancelled; move.CancelledAt = DateTimeOffset.UtcNow; move.CancelledBy = tenant.UserName; move.CancellationReason = reason;
    }

    private async Task<DateOnly?> FinalisedThroughAsync(Guid legalEntityId, CancellationToken ct)
    {
        var through = await db.PayrollRuns.Where(r => r.LegalEntityId == legalEntityId && r.Status == PayrollRunStatus.Finalised)
            .Join(db.PayrollPeriods, r => r.PayrollPeriodId, p => p.Id, (r, p) => p.PeriodEnd).OrderByDescending(d => d).FirstOrDefaultAsync(ct);
        return through == default ? null : through;
    }
}

/// <summary>Hourly: applies internal moves whose start date has come, in each organisation. Once per move, whatever the number of servers.</summary>
public sealed class ScheduledMoveJob(IServiceScopeFactory scopes, ILogger<ScheduledMoveJob> log, JobMonitor monitor) : Microsoft.Extensions.Hosting.BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await monitor.RunAsync(JobMonitor.Moves, async () => $"{await RunOnceAsync(BusinessClock.Today(), stoppingToken)} moves applied"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Scheduled move job failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Applies every move due by <paramref name="today"/>; returns how many this pass applied (or called off).</summary>
    public async Task<int> RunOnceAsync(DateOnly today, CancellationToken ct)
    {
        List<(Guid Id, Guid TenantId)> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
            using var isolationOff = db.SuppressTenantIsolation();
            due = (await db.ScheduledMoves.Where(m => m.Status == ScheduledMoveStatus.Scheduled && m.EffectiveFrom <= today)
                .Select(m => new { m.Id, m.TenantId }).ToListAsync(ct)).Select(m => (m.Id, m.TenantId)).ToList();
        }
        var done = 0;
        foreach (var (id, tenantId) in due)
        {
            // Each move in its own organisation's context, so query filters, stamping and the audit row are that organisation's.
            using var scope = scopes.CreateScope();
            var ctx = scope.ServiceProvider.GetRequiredService<TenantContext>();
            ctx.TenantId = tenantId; ctx.IsSystem = true; ctx.UserName = InternalMoveService.JobName;
            try { if (await scope.ServiceProvider.GetRequiredService<InternalMoveService>().ApplyDueAsync(id, today, ct)) done++; }
            catch (DbUpdateConcurrencyException) { } // another server applied it, or HR cancelled it, at the same moment
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Applying scheduled move {MoveId} failed", id); }
        }
        return done;
    }
}
