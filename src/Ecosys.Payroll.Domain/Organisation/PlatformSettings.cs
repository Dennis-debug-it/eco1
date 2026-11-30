using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

/// <summary>
/// Platform-wide settings the operator changes from the console. One row. Every field is optional: empty means "use the
/// server's configuration", so a field added later never loads as a zero or false that nobody chose.
/// SaaS mode itself, VAT, and credentials for SMS, WhatsApp and payment providers stay in the server configuration. The SMTP
/// password is the one credential the console holds, encrypted, so a platform administrator can connect the mail server.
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

    // Outgoing email (SMTP). Null fields use the server configuration (Notifications:Smtp:*). The password is encrypted at
    // rest and never returned by the API.
    /// <summary>True: email goes out through the SMTP server below. False: through the configured provider. Null: configuration.</summary>
    public bool? SmtpEnabled { get; set; }
    public string? SmtpHost { get; set; }
    public int? SmtpPort { get; set; }
    public SmtpSecurity? SmtpSecurity { get; set; }
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public string? EmailFromAddress { get; set; }
    public string? EmailFromName { get; set; }
    public string? EmailReplyTo { get; set; }

    /// <summary>Background jobs the operator has paused (see JobMonitor). Null or empty: all run.</summary>
    public List<string>? PausedJobs { get; set; }
}

/// <summary>How the connection to the SMTP server is secured.</summary>
public enum SmtpSecurity
{
    /// <summary>STARTTLS on the submission port (587). The usual choice.</summary>
    StartTls,
    /// <summary>TLS from the first byte (port 465).</summary>
    SslOnConnect,
    /// <summary>No encryption. Only for a relay on the same network, and never with a password.</summary>
    None,
}

/// <summary>
/// How an organisation's own emails (payslip notices, leave decisions, invitations to its staff) go out. By default they
/// come from the platform's mail server under the platform's name. An organisation can put its own name and reply-to
/// address on them, or send through its own SMTP server, which is used only once a test through it has succeeded.
/// Sign-in codes, password resets and Ecosys's own messages always use the platform's server.
/// </summary>
public class TenantEmailSettings : TenantEntity
{
    /// <summary>Shown as the sender, e.g. "Acme HR". Null: the platform's.</summary>
    public string? FromName { get; set; }
    public string? ReplyTo { get; set; }

    public bool UseOwnServer { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public SmtpSecurity SmtpSecurity { get; set; }
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public string? FromAddress { get; set; }
    /// <summary>When a test through the current server settings last succeeded. Cleared whenever they change.</summary>
    public DateTimeOffset? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    public string? LastTestError { get; set; }

    public bool OwnServerReady => UseOwnServer && VerifiedAt is not null && !string.IsNullOrWhiteSpace(SmtpHost) && !string.IsNullOrWhiteSpace(FromAddress);
}
