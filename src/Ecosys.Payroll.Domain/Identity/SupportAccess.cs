using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Identity;

public enum SupportAccessScope { ReadOnly, ReadWrite }
public enum SupportAccessStatus { Requested, Approved, Denied, Ended }

/// <summary>
/// Permission for one operator to work inside this organisation for a limited time, for a stated reason. Lives in the
/// customer's own organisation so its administrators see every request, decision and session. Approved by one of them,
/// or opened at once by a platform administrator in an emergency (<see cref="BreakGlass"/>), in which case they are told.
/// </summary>
public class SupportAccessGrant : TenantEntity
{
    public Guid OperatorUserId { get; set; }
    public required string OperatorName { get; set; }
    public required string Reason { get; set; }
    public SupportAccessScope Scope { get; set; }
    /// <summary>Whether pay figures are visible. Off unless asked for and approved.</summary>
    public bool IncludesPay { get; set; }
    public int Minutes { get; set; }
    public SupportAccessStatus Status { get; set; }
    public bool BreakGlass { get; set; }
    public Guid? DecidedById { get; set; }
    public string? DecidedByName { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
    /// <summary>Set when approved: approval time plus <see cref="Minutes"/>. Sessions stop working at this moment.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndedByName { get; set; }

    public bool IsLive(DateTimeOffset now) => Status == SupportAccessStatus.Approved && EndedAt is null && ExpiresAt > now;
}

/// <summary>What a support session may do inside the customer's organisation.</summary>
public static class SupportAccess
{
    public const int MaxMinutes = 240;
    /// <summary>A request nobody decided on lapses, so an old one can't be approved by accident.</summary>
    public static readonly TimeSpan RequestValidFor = TimeSpan.FromDays(3);

    /// <summary>
    /// Permissions inside the organisation. Never: approving, finalising, reversing or paying payroll, approving statutory
    /// rules, billing, API keys, employee relations cases, or anyone's self-service. Pay figures only when granted.
    /// </summary>
    public static IReadOnlySet<string> PermissionsFor(SupportAccessScope scope, bool includesPay)
    {
        var p = new HashSet<string> { Permissions.OrganisationManage, Permissions.EmployeesRead, Permissions.ReportsRead, Permissions.AuditRead, Permissions.StatutoryManage };
        p.UnionWith(Permissions.Hr.Where(h => h != Permissions.HrCases));
        if (includesPay) p.UnionWith([Permissions.SalaryRead, Permissions.JournalsRead, Permissions.CompensationManage]);
        if (scope == SupportAccessScope.ReadWrite)
        {
            p.UnionWith([Permissions.EmployeesWrite, Permissions.LeaveApprove]);
            if (includesPay) p.UnionWith([Permissions.SalaryWrite, Permissions.PayrollPrepare]);
        }
        return p;
    }

    /// <summary>
    /// Areas a support session never reaches, whatever its permissions: accounts and passwords, billing, API keys and
    /// webhooks, personal-data requests, self-service, the public API and the operator console.
    /// </summary>
    public static readonly string[] OutOfBounds =
        ["/api/payroll/auth", "/api/payroll/billing", "/api/payroll/integrations", "/api/payroll/data-protection", "/api/payroll/self-service", "/api/v1", "/api/platform"];

    /// <summary>Exceptions to <see cref="OutOfBounds"/> and to read-only: who am I, and ending the session.</summary>
    public static readonly string[] AlwaysAllowed = ["/api/payroll/auth/me", "/api/payroll/support-access/current", "/api/payroll/billing/status"];
}
