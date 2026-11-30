using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>When activity counts as unusual (<c>Alerts:*</c>). Per organisation (and person, where it says so) in the last hour.</summary>
public sealed record AlertThresholds
{
    public int FailedSignInsPerHour { get; init; } = 20;
    /// <summary>Bank accounts added or changed by one person: the classic payroll-fraud pattern.</summary>
    public int BankChangesPerHour { get; init; } = 5;
    /// <summary>Reports exported and payslips downloaded by one person.</summary>
    public int ExportsPerHour { get; init; } = 40;
    /// <summary>Today's public API calls above this many times the daily average of the previous 14 days...</summary>
    public decimal ApiSpikeFactor { get; init; } = 5m;
    /// <summary>...and above this many calls, so a quiet integration waking up isn't a spike.</summary>
    public long ApiSpikeMinimum { get; init; } = 2_000;
    /// <summary>M-Pesa payments left unmatched for longer than this.</summary>
    public int UnmatchedPaymentHours { get; init; } = 24;

    public static AlertThresholds From(IConfiguration config) => config.GetSection("Alerts").Get<AlertThresholds>() ?? new AlertThresholds();
}

/// <summary>
/// Looks for unusual activity across every organisation and raises <see cref="PlatformAlert"/>s. A new warning or
/// critical alert is emailed to platform administrators and operations staff. Reads audit actions and counts only.
/// </summary>
public sealed class ActivityAlertService(PayrollDbContext db, NotificationService notify, AlertThresholds limits, IConfiguration config)
{
    public static readonly IReadOnlyDictionary<string, string> Kinds = new Dictionary<string, string>
    {
        ["signin.failures"] = "Failed sign-ins", ["bank.changes"] = "Bank account changes", ["exports"] = "Exports and downloads",
        ["api.spike"] = "Public API spike", ["mpesa.unmatched"] = "Unmatched M-Pesa payments",
    };

    private static readonly string[] SignInFailures = ["auth.login.failed", "auth.mfa.failed", "auth.password.reset.mfa_failed"];
    private static readonly string[] BankChanges = ["employee.bank.added", "employee.bank.changed"];

    /// <summary>One pass. Returns how many alerts were raised or added to.</summary>
    public async Task<int> ScanAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // works across every organisation
        var since = now.AddHours(-1);
        var today = DateOnly.FromDateTime(BusinessClock.ToLocal(now).DateTime);
        var names = await db.Tenants.ToDictionaryAsync(t => t.Id, t => (t.Name, t.Slug), ct);
        var platformId = names.FirstOrDefault(n => n.Value.Slug == PlatformAdminProvisioner.PlatformSlug).Key;
        string Org(Guid id) => names.TryGetValue(id, out var n) ? n.Name : "an organisation";
        var raised = new List<PlatformAlert>();
        var touched = 0;

        async Task RaiseAsync(string kind, Guid? tenantId, string? who, AlertSeverity severity, string title, string detail)
        {
            var key = $"{kind}:{tenantId}:{who}:{today:yyyyMMdd}";
            var existing = await db.PlatformAlerts.FirstOrDefaultAsync(a => a.Key == key, ct);
            touched++;
            if (existing is not null)
            {
                // Same situation again today: keep one alert, but say it is still happening.
                if (now - existing.LastSeenAt >= TimeSpan.FromMinutes(50)) existing.Occurrences++;
                existing.LastSeenAt = now; existing.Detail = detail;
                if (severity > existing.Severity) existing.Severity = severity;
                return;
            }
            var a = new PlatformAlert { Kind = kind, Key = key, TenantId = tenantId, Severity = severity, Title = title, Detail = detail, FirstSeenAt = now, LastSeenAt = now };
            db.PlatformAlerts.Add(a);
            raised.Add(a);
        }

        var recent = db.PayrollAuditLogs.Where(a => a.OccurredAt >= since);

        foreach (var g in await recent.Where(a => SignInFailures.Contains(a.Action)).GroupBy(a => a.TenantId).Select(g => new { g.Key, n = g.Count() }).ToListAsync(ct))
            if (g.n >= limits.FailedSignInsPerHour)
                await RaiseAsync("signin.failures", g.Key, null, g.Key == platformId ? AlertSeverity.Critical : AlertSeverity.Warning,
                    g.Key == platformId ? "Failed sign-ins to the operator console" : $"Failed sign-ins at {Org(g.Key)}",
                    $"{g.n} failed sign-ins or verification codes in the last hour (alert at {limits.FailedSignInsPerHour}). Accounts lock themselves after repeated failures; check Security & audit for the addresses involved.");

        foreach (var g in await recent.Where(a => BankChanges.Contains(a.Action)).GroupBy(a => new { a.TenantId, a.ActorId, a.ActorName })
                     .Select(g => new { g.Key.TenantId, g.Key.ActorId, g.Key.ActorName, n = g.Count() }).ToListAsync(ct))
            if (g.n >= limits.BankChangesPerHour)
                await RaiseAsync("bank.changes", g.TenantId, g.ActorId?.ToString(), AlertSeverity.Critical, $"Many bank account changes at {Org(g.TenantId)}",
                    $"{g.ActorName ?? "One person"} added or changed {g.n} employees' bank accounts in the last hour (alert at {limits.BankChangesPerHour}). Redirecting salaries this way is a common payroll fraud. The organisation's administrators can confirm whether it was expected; unverified accounts are flagged on the next payroll.");

        foreach (var g in await recent.Where(a => a.Action.EndsWith(".exported") || a.Action == "payslip.downloaded").GroupBy(a => new { a.TenantId, a.ActorId, a.ActorName })
                     .Select(g => new { g.Key.TenantId, g.Key.ActorId, g.Key.ActorName, n = g.Count() }).ToListAsync(ct))
            if (g.n >= limits.ExportsPerHour)
                await RaiseAsync("exports", g.TenantId, g.ActorId?.ToString(), AlertSeverity.Warning, $"Many exports at {Org(g.TenantId)}",
                    $"{g.ActorName ?? "One person"} exported reports or downloaded payslips {g.n} times in the last hour (alert at {limits.ExportsPerHour}).");

        var from = today.AddDays(-14);
        var calls = await db.ApiCallCounts.Where(c => c.Day >= from).Select(c => new { c.TenantId, c.Day, c.Calls }).ToListAsync(ct);
        foreach (var g in calls.GroupBy(c => c.TenantId))
        {
            var now0 = g.Where(c => c.Day == today).Sum(c => c.Calls);
            var average = g.Where(c => c.Day < today).Sum(c => c.Calls) / 14m;
            if (now0 >= limits.ApiSpikeMinimum && now0 > average * limits.ApiSpikeFactor)
                await RaiseAsync("api.spike", g.Key, null, AlertSeverity.Warning, $"Public API spike at {Org(g.Key)}",
                    $"{now0:N0} API calls so far today against an average of {average:N0} a day over the last two weeks. A runaway integration or a leaked key; the organisation can revoke keys under Integrations.");
        }

        var stale = now.AddHours(-limits.UnmatchedPaymentHours);
        var unmatched = await db.MpesaTransactions.CountAsync(t => t.Status == MpesaStatus.Unmatched && t.CreatedAt < stale, ct);
        if (unmatched > 0)
            await RaiseAsync("mpesa.unmatched", null, null, AlertSeverity.Info, "M-Pesa payments waiting to be matched",
                $"{unmatched} payment{(unmatched == 1 ? " has" : "s have")} waited more than {limits.UnmatchedPaymentHours} hours for someone to match {(unmatched == 1 ? "it" : "them")} to an invoice (Plans & subscriptions → M-Pesa).");

        if (raised.Any(a => a.Severity >= AlertSeverity.Warning) && platformId != Guid.Empty)
        {
            var operators = (await db.Users.Where(u => u.TenantId == platformId && u.IsActive).ToListAsync(ct))
                .Where(u => u.Roles.Contains(Roles.PlatformAdministrator) || u.Roles.Contains(Roles.PlatformOperations));
            var portal = config["Payroll:PortalUrl"] ?? "https://payroll.ecosys.example";
            foreach (var a in raised.Where(a => a.Severity >= AlertSeverity.Warning))
                foreach (var op in operators)
                    notify.Send(NotificationChannel.Email, op.Email, op.DisplayName, "platform.alert",
                        new Dictionary<string, string?> { ["severity"] = a.Severity.ToString(), ["title"] = a.Title, ["details"] = a.Detail, ["link"] = $"{portal}/operator/monitoring" }, nameof(PlatformAlert), a.Id, platformId);
        }
        await db.SaveChangesAsync(ct);
        return touched;
    }
}

/// <summary>Scans for unusual activity every ten minutes (<c>Alerts:Enabled</c>, on by default).</summary>
public sealed class ActivityAlertJob(IServiceScopeFactory scopes, JobMonitor monitor, ILogger<ActivityAlertJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await monitor.RunAsync(JobMonitor.Alerts, async () =>
                {
                    using var scope = scopes.CreateScope();
                    var ctx = scope.ServiceProvider.GetRequiredService<TenantContext>();
                    ctx.UserName = "alerts"; ctx.IsSystem = true;
                    var n = await scope.ServiceProvider.GetRequiredService<ActivityAlertService>().ScanAsync(DateTimeOffset.UtcNow, stoppingToken);
                    return $"{n} alerts raised or updated";
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Activity alert scan failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
