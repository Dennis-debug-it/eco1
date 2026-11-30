using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Identity;

/// <summary>Role names. Shared Ecosys identity issues these as role claims.</summary>
public static class Roles
{
    /// <summary>Operator: runs the whole platform, including pricing, settings and other operator accounts.</summary>
    public const string PlatformAdministrator = "PlatformAdministrator";
    /// <summary>Operator: onboards and supports organisations and watches system health. No billing or pricing.</summary>
    public const string PlatformOperations = "PlatformOperations";
    /// <summary>Operator: subscriptions, invoices, payments and revenue. No account administration.</summary>
    public const string PlatformFinance = "PlatformFinance";
    public const string TenantAdministrator = "TenantAdministrator";
    public const string HrAdministrator = "HrAdministrator";
    public const string PayrollAdministrator = "PayrollAdministrator";
    public const string PayrollReviewer = "PayrollReviewer";
    public const string PayrollApprover = "PayrollApprover";
    public const string FinanceOfficer = "FinanceOfficer";
    public const string Auditor = "Auditor";
    public const string Employee = "Employee";

    /// <summary>
    /// Operator roles. They exist only in the platform organisation, carry only <see cref="PlatformPermissions"/>
    /// (never a tenant permission), and are managed in the operator console, not by tenant administrators.
    /// </summary>
    public static readonly string[] Platform = [PlatformAdministrator, PlatformOperations, PlatformFinance];

    /// <summary>Roles an organisation's administrators can give their own users.</summary>
    public static readonly string[] Tenant =
    [
        TenantAdministrator, HrAdministrator, PayrollAdministrator, PayrollReviewer, PayrollApprover, FinanceOfficer, Auditor, Employee,
    ];

    /// <summary>Roles that must use multi-factor authentication.</summary>
    /// <remarks>HR administrators are included: they manage employee records and staff accounts.</remarks>
    public static readonly string[] Privileged = [.. Platform, TenantAdministrator, HrAdministrator, PayrollAdministrator, PayrollApprover, FinanceOfficer];

    public static readonly string[] All = [.. Platform, .. Tenant];

    public static bool IsPlatform(string role) => Platform.Contains(role);
}

/// <summary>
/// What operators may do in the operator console (<c>/api/platform</c>). Separate from tenant <see cref="Permissions"/>:
/// no operator role holds a tenant permission, so an operator can't read or change an organisation's records.
/// </summary>
public static class PlatformPermissions
{
    /// <summary>The dashboard and the list and profile of organisations (account data and counts, never payroll).</summary>
    public const string TenantsRead = "platform.tenants.read";
    /// <summary>Create organisations, edit their details, block sign-in, manage their administrators.</summary>
    public const string TenantsManage = "platform.tenants.manage";
    /// <summary>Revenue, balances, invoices, payments and the price list.</summary>
    public const string BillingRead = "platform.billing.read";
    /// <summary>Start, change, suspend and reactivate subscriptions, extend trials, record payments, void invoices, run billing.</summary>
    public const string BillingManage = "platform.billing.manage";
    /// <summary>Create and change plans and prices.</summary>
    public const string PlansManage = "platform.plans.manage";
    /// <summary>Invite operators, change their roles, deactivate them, reset their sign-in.</summary>
    public const string OperatorsManage = "platform.operators.manage";
    /// <summary>Platform-wide settings and shared reference data such as the bank directory.</summary>
    public const string ConfigManage = "platform.config.manage";
    /// <summary>System health, background jobs and delivery failures.</summary>
    public const string MonitorRead = "platform.monitor.read";
    /// <summary>Operator activity, sign-in history and security events across the platform.</summary>
    public const string AuditRead = "platform.audit.read";
    /// <summary>Draft new versions of the platform-wide statutory rules every organisation's payroll uses.</summary>
    public const string StatutoryManage = "platform.statutory.manage";
    /// <summary>Approve those versions. Never the author's own (separation of duties), so it takes two administrators.</summary>
    public const string StatutoryApprove = "platform.statutory.approve";
    /// <summary>Ask an organisation for time-limited access to help it, and use access it approves.</summary>
    public const string SupportRequest = "platform.support.request";
    /// <summary>Open support access without waiting for approval, in an emergency. The organisation is told at once.</summary>
    public const string SupportBreakGlass = "platform.support.breakglass";
    /// <summary>Write, publish and withdraw announcements and release notes.</summary>
    public const string AnnouncementsManage = "platform.announcements.manage";
    /// <summary>Read and answer customers' support tickets.</summary>
    public const string TicketsManage = "platform.tickets.manage";
    /// <summary>Schedule deletions of organisations that have left, and track restore requests.</summary>
    public const string DataManage = "platform.data.manage";
    /// <summary>Carry out a scheduled deletion. Never the person who scheduled it.</summary>
    public const string DataDelete = "platform.data.delete";
    /// <summary>The sales pipeline: leads, their contacts, follow-ups, calls and emails. No prices or amounts.</summary>
    public const string CrmManage = "platform.crm.manage";
    /// <summary>Draft, send and record the outcome of quotations, which carry prices.</summary>
    public const string QuotesManage = "platform.quotes.manage";

    public static readonly string[] All = [TenantsRead, TenantsManage, BillingRead, BillingManage, PlansManage, OperatorsManage, ConfigManage, MonitorRead, AuditRead, StatutoryManage, StatutoryApprove, SupportRequest, SupportBreakGlass, AnnouncementsManage, TicketsManage, DataManage, DataDelete, CrmManage, QuotesManage];

    public static IReadOnlySet<string> ForRoles(IEnumerable<string> roles)
    {
        var set = new HashSet<string>();
        foreach (var r in roles)
        {
            switch (r)
            {
                case Roles.PlatformAdministrator:
                    set.UnionWith(All);
                    break;
                case Roles.PlatformOperations:
                    set.UnionWith([TenantsRead, TenantsManage, MonitorRead, SupportRequest, AnnouncementsManage, TicketsManage, DataManage, CrmManage]);
                    break;
                case Roles.PlatformFinance:
                    set.UnionWith([TenantsRead, BillingRead, BillingManage, TicketsManage, CrmManage, QuotesManage]);
                    break;
            }
        }
        return set;
    }
}

/// <summary>Fine-grained permissions. Roles map to permission sets; salary visibility is independent.</summary>
public static class Permissions
{
    public const string OrganisationManage = "organisation.manage";
    public const string EmployeesRead = "employees.read";
    public const string EmployeesWrite = "employees.write";
    public const string SalaryRead = "salary.read";
    public const string SalaryWrite = "salary.write";
    public const string CompensationManage = "compensation.manage";
    public const string StatutoryManage = "statutory.manage";
    public const string StatutoryApprove = "statutory.approve";
    public const string PayrollPrepare = "payroll.prepare";
    public const string PayrollReview = "payroll.review";
    public const string PayrollApprove = "payroll.approve";
    public const string PayrollFinalise = "payroll.finalise";
    public const string PayrollReverse = "payroll.reverse";
    public const string PaymentsManage = "payments.manage";
    public const string JournalsRead = "journals.read";
    public const string ReportsRead = "reports.read";
    public const string AuditRead = "audit.read";
    public const string LeaveApprove = "leave.approve";
    public const string SelfService = "self.service";
    public const string HrPerformance = "hr.performance";
    public const string HrLearning = "hr.learning";
    public const string HrRecruitment = "hr.recruitment";
    public const string HrCases = "hr.cases";
    public const string HrDocuments = "hr.documents";
    public const string HrAssets = "hr.assets";
    public const string HrBenefits = "hr.benefits";
    public const string HrSeparations = "hr.separations";
    public const string ExpensesFinance = "expenses.finance";
    /// <summary>Subscription, plan and invoices. Tenant administrators only: HR administrators manage the organisation but not the contract.</summary>
    public const string BillingManage = "billing.manage";
    /// <summary>API keys and webhooks. Tenant administrators only: a key can read and change records without anyone signing in.</summary>
    public const string IntegrationsManage = "integrations.manage";
    /// <summary>Approve, refuse and end Ecosys support access to the organisation. Tenant administrators only.</summary>
    public const string SupportApprove = "support.approve";
    /// <summary>
    /// Sign-in accounts that carry more than the Employee role: granting roles, resetting their passwords and authenticators.
    /// Tenant administrators only. Holders of <see cref="OrganisationManage"/> without it (HR administrators) manage
    /// employee-only accounts, so they can never give themselves or anyone else payroll or administrator access.
    /// </summary>
    public const string UsersManage = "users.manage";
    /// <summary>The payroll approval workflow (who must review and approve a run). Tenant administrators only.</summary>
    public const string PayrollPolicyManage = "payroll.policy";

    public static readonly string[] Hr = [HrPerformance, HrLearning, HrRecruitment, HrCases, HrDocuments, HrAssets, HrBenefits, HrSeparations];

    /// <summary>Tenant permissions plus, for operators, <see cref="PlatformPermissions"/>.</summary>
    public static IReadOnlySet<string> ForRoles(IEnumerable<string> roles)
    {
        var list = roles as ICollection<string> ?? roles.ToList();
        var set = new HashSet<string>(PlatformPermissions.ForRoles(list));
        foreach (var r in list)
        {
            switch (r)
            {
                // Operator roles hold no tenant permission at all (see PlatformPermissions), and their tokens are refused on
                // tenant endpoints except their own sign-in settings (see TenantContextMiddleware).
                case Roles.TenantAdministrator:
                    set.UnionWith([OrganisationManage, EmployeesRead, EmployeesWrite, SalaryRead, SalaryWrite, CompensationManage,
                        StatutoryManage, StatutoryApprove, PayrollPrepare, PayrollReview, PayrollApprove, PayrollFinalise, PayrollReverse,
                        PaymentsManage, JournalsRead, ReportsRead, AuditRead, LeaveApprove, SelfService, ExpensesFinance, BillingManage, IntegrationsManage,
                        SupportApprove, UsersManage, PayrollPolicyManage, .. Hr]);
                    break;
                case Roles.HrAdministrator:
                    set.UnionWith([EmployeesRead, EmployeesWrite, OrganisationManage, LeaveApprove, ReportsRead, SelfService, .. Hr]);
                    break;
                case Roles.PayrollAdministrator:
                    set.UnionWith([EmployeesRead, SalaryRead, SalaryWrite, CompensationManage, StatutoryManage, PayrollPrepare, PaymentsManage, ReportsRead, SelfService]);
                    break;
                case Roles.PayrollReviewer:
                    set.UnionWith([EmployeesRead, SalaryRead, PayrollReview, ReportsRead, SelfService]);
                    break;
                case Roles.PayrollApprover:
                    set.UnionWith([EmployeesRead, SalaryRead, PayrollReview, PayrollApprove, PayrollFinalise, PayrollReverse, StatutoryApprove, ReportsRead, SelfService]);
                    break;
                case Roles.FinanceOfficer:
                    set.UnionWith([SalaryRead, JournalsRead, PaymentsManage, ReportsRead, SelfService, ExpensesFinance]);
                    break;
                case Roles.Auditor:
                    set.UnionWith([EmployeesRead, SalaryRead, JournalsRead, ReportsRead, AuditRead]);
                    break;
                case Roles.Employee:
                    set.Add(SelfService);
                    break;
            }
        }
        return set;
    }
}

/// <summary>Local projection of a platform identity, used for role assignment and self-service linkage.</summary>
public class User : TenantEntity
{
    public required string Email { get; set; }
    public required string DisplayName { get; set; }
    /// <summary>Subject identifier from the shared Ecosys identity provider.</summary>
    public string? ExternalSubject { get; set; }
    /// <summary>PBKDF2 hash — only used by the built-in development identity provider.</summary>
    public string? PasswordHash { get; set; }
    public List<string> Roles { get; set; } = [];
    /// <summary>Legal entities the user may act on; empty means all in the tenant.</summary>
    public List<Guid> LegalEntityIds { get; set; } = [];
    public Guid? EmployeeId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool MfaEnabled { get; set; }
    /// <summary>How the second step is done. Chosen at enrolment; meaningful while <see cref="MfaEnabled"/>.</summary>
    public MfaMethod MfaMethod { get; set; }
    /// <summary>Base32 TOTP secret, encrypted at rest. Authenticator method only.</summary>
    public string? MfaSecret { get; set; }
    /// <summary>SHA-256 of the one-time code last sent by email (or, later, SMS or call). Single use; cleared when used.</summary>
    public string? MfaCodeHash { get; set; }
    public DateTimeOffset? MfaCodeExpiresAt { get; set; }
    public DateTimeOffset? MfaCodeSentAt { get; set; }
    public string? Phone { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }

    /// <summary>Changes whenever credentials or access change; tokens carrying an older stamp are rejected.</summary>
    public Guid SecurityStamp { get; set; } = Guid.NewGuid();
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }
    /// <summary>Set for administrator-issued passwords; the user must choose their own before reaching payroll data.</summary>
    public bool MustChangePassword { get; set; }
    /// <summary>Last TOTP time step accepted at sign-in, so a code cannot be replayed.</summary>
    public long? LastTotpStep { get; set; }
    /// <summary>SHA-256 of the pending email verification token. While set, the user cannot sign in (self-service sign-ups only).</summary>
    public string? EmailVerificationTokenHash { get; set; }
    public DateTimeOffset? EmailVerificationExpiresAt { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    /// <summary>SHA-256 of the pending "forgot password" token. Single use; cleared when used or when the password changes.</summary>
    public string? PasswordResetTokenHash { get; set; }
    public DateTimeOffset? PasswordResetExpiresAt { get; set; }

    public void RotateSecurityStamp() => SecurityStamp = Guid.NewGuid();
}

/// <summary>
/// How a user completes two-step verification. Authenticator: a code from an app (TOTP). Email: a one-time code sent to
/// the account's email address. SMS and voice call will join once a provider is set up; they send the same one-time
/// code through another channel (see OneTimeCodes).
/// </summary>
public enum MfaMethod { Authenticator, Email }
