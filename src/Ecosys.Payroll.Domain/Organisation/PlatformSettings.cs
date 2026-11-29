using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

/// <summary>
/// Platform-wide settings the operator changes from the console. One row. Every field is optional: empty means "use the
/// server's configuration", so a field added later never loads as a zero or false that nobody chose.
/// SaaS mode itself, VAT, and credentials for email and SMS providers stay in the server configuration.
/// </summary>
public class PlatformSettings : Entity
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-0000000005e7");

    public bool? SignupEnabled { get; set; }
    public bool? RequireEmailVerification { get; set; }
    public int? TrialDays { get; set; }
    public int? GraceDays { get; set; }
    public int? InvoiceDueDays { get; set; }
    public int? PaymentReminderDays { get; set; }
    public int? FinalNoticeDays { get; set; }
    public string? DefaultPlan { get; set; }
    public string? SellerName { get; set; }
    public string? SellerTaxPin { get; set; }
    public string? SellerAddress { get; set; }
    public string? PaymentInstructions { get; set; }
    public string? SupportEmail { get; set; }

    /// <summary>While on, customers can sign in, read and export, but every change is refused until it is switched off.</summary>
    public bool MaintenanceMode { get; set; }
    public string? MaintenanceMessage { get; set; }
    public DateTimeOffset? MaintenanceSince { get; set; }
    public string? MaintenanceBy { get; set; }

    /// <summary>Days an organisation's records are kept after it leaves before deletion may be scheduled. Null: 90.</summary>
    public int? DataRetentionDays { get; set; }

    /// <summary>Background jobs the operator has paused (see JobMonitor). Null or empty: all run.</summary>
    public List<string>? PausedJobs { get; set; }
}
