using System.Security.Cryptography;
using System.Text;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services;

public sealed record AuditDayProblem(DateOnly Day, int SealedRows, int RowsNow, string Problem);

public sealed record AuditIntegrityReport(bool Intact, DateOnly? SealedThrough, int DaysSealed, IReadOnlyList<AuditDayProblem> Problems,
    IReadOnlyList<AuditCheckpoint> Checkpoints);

/// <summary>
/// Tamper evidence for the audit log (DATA-03). The database refuses updates and deletes of audit rows (trigger, see the
/// AppendOnlyAudit migration); on top of that, each finished business day of each organisation is sealed with the count
/// and SHA-256 of its rows, chained to the day before. Re-computing the chain shows whether anyone able to bypass the
/// trigger (a database superuser, a restore from a doctored backup) added, changed or removed a sealed row.
/// </summary>
public sealed class AuditIntegrity(PayrollDbContext db)
{
    /// <summary>A day is sealed once it ended at least this long ago, so transactions still committing are included.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromHours(1);
    private const int MaxDaysPerRun = 400;

    private static (DateTimeOffset From, DateTimeOffset To) Bounds(DateOnly day)
    {
        var start = day.ToDateTime(TimeOnly.MinValue);
        DateTimeOffset At(DateTime local) => new(local, BusinessClock.Zone.GetUtcOffset(local));
        return (At(start), At(start.AddDays(1)));
    }

    /// <summary>One row, every field, in a fixed order. Changing the format invalidates every existing seal.</summary>
    private static string Line(PayrollAuditLog a) => string.Join('\u001f',
        a.Id, a.OccurredAt.UtcDateTime.ToString("O"), a.TenantId, a.LegalEntityId, a.ActorId, a.ActorName, a.Action, a.EntityType, a.EntityId, a.Details, a.IpAddress, a.IsDeleted);

    private async Task<(int Count, string Hash)> DigestAsync(Guid tenantId, DateOnly day, string? previous, CancellationToken ct)
    {
        var (from, to) = Bounds(day);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{tenantId}|{day:yyyy-MM-dd}|{previous}\n"));
        var count = 0;
        await foreach (var a in db.PayrollAuditLogs.IgnoreQueryFilters().AsNoTracking()
                           .Where(x => x.TenantId == tenantId && x.OccurredAt >= from && x.OccurredAt < to)
                           .OrderBy(x => x.OccurredAt).ThenBy(x => x.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Line(a) + "\n"));
            count++;
        }
        return (count, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>Seals every finished, unsealed day of every organisation. Returns the checkpoints written.</summary>
    public async Task<int> SealAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var lastDay = DateOnly.FromDateTime(BusinessClock.ToLocal(now - Settle).DateTime).AddDays(-1);
        var written = 0;
        foreach (var tenantId in await db.Tenants.Select(t => t.Id).ToListAsync(ct))
        {
            var last = await db.AuditCheckpoints.IgnoreQueryFilters().Where(c => c.TenantId == tenantId).OrderByDescending(c => c.Day).FirstOrDefaultAsync(ct);
            DateOnly start;
            if (last is not null) start = last.Day.AddDays(1);
            else if (await db.PayrollAuditLogs.IgnoreQueryFilters().Where(a => a.TenantId == tenantId).MinAsync(a => (DateTimeOffset?)a.OccurredAt, ct) is { } first)
                start = DateOnly.FromDateTime(BusinessClock.ToLocal(first).DateTime);
            else continue;
            var previous = last?.Hash;
            for (var day = start; day <= lastDay && day < start.AddDays(MaxDaysPerRun); day = day.AddDays(1))
            {
                var (count, hash) = await DigestAsync(tenantId, day, previous, ct);
                db.AuditCheckpoints.Add(new AuditCheckpoint { TenantId = tenantId, Day = day, RowCount = count, Hash = hash, PreviousHash = previous });
                previous = hash;
                written++;
            }
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); written = 0; } // another server sealed the same days first
        }
        return written;
    }

    /// <summary>Re-computes one organisation's sealed days and reports any that no longer match.</summary>
    public async Task<AuditIntegrityReport> VerifyAsync(Guid tenantId, CancellationToken ct = default)
    {
        var checkpoints = await db.AuditCheckpoints.IgnoreQueryFilters().AsNoTracking().Where(c => c.TenantId == tenantId).OrderBy(c => c.Day).ToListAsync(ct);
        var problems = new List<AuditDayProblem>();
        string? previous = null;
        DateOnly? expectedDay = null;
        foreach (var c in checkpoints)
        {
            if (expectedDay is { } d && c.Day != d) problems.Add(new AuditDayProblem(d, 0, 0, $"Sealed days are missing between {d:yyyy-MM-dd} and {c.Day:yyyy-MM-dd}."));
            if (c.PreviousHash != previous) problems.Add(new AuditDayProblem(c.Day, c.RowCount, c.RowCount, "The checkpoint does not follow on from the day before."));
            var (count, hash) = await DigestAsync(tenantId, c.Day, c.PreviousHash, ct);
            if (count != c.RowCount) problems.Add(new AuditDayProblem(c.Day, c.RowCount, count, count > c.RowCount ? "Rows were added after the day was sealed." : "Rows were removed after the day was sealed."));
            else if (hash != c.Hash) problems.Add(new AuditDayProblem(c.Day, c.RowCount, count, "Rows were changed after the day was sealed."));
            previous = c.Hash;
            expectedDay = c.Day.AddDays(1);
        }
        return new AuditIntegrityReport(problems.Count == 0, checkpoints.LastOrDefault()?.Day, checkpoints.Count, problems, checkpoints);
    }
}

/// <summary>Seals finished days of the audit log every hour (<c>Audit:SealJobEnabled</c>).</summary>
public sealed class AuditSealJob(IServiceScopeFactory scopes, ILogger<AuditSealJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sealedDays = await scope.ServiceProvider.GetRequiredService<AuditIntegrity>().SealAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (sealedDays > 0) log.LogInformation("Sealed {Days} audit-log day(s)", sealedDays);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Audit sealing failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
