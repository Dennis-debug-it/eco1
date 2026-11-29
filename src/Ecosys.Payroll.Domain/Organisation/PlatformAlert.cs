using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

public enum AlertSeverity { Info, Warning, Critical }

/// <summary>
/// Something unusual the platform noticed, for operators to look into: a burst of failed sign-ins, many bank-account
/// changes by one person, a run of exports, an API spike, payments nobody could place. Platform-level; it names the
/// organisation it is about but holds no pay figures. Repeats of the same situation the same day add to
/// <see cref="Occurrences"/> instead of raising a new alert.
/// </summary>
public class PlatformAlert : Entity
{
    /// <summary>What was noticed, e.g. "signin.failures" (see ActivityAlertService.Kinds).</summary>
    public required string Kind { get; set; }
    /// <summary>Kind, organisation, person and day: one alert per situation per day.</summary>
    public required string Key { get; set; }
    public Guid? TenantId { get; set; }
    public AlertSeverity Severity { get; set; }
    public required string Title { get; set; }
    public string? Detail { get; set; }
    public int Occurrences { get; set; } = 1;
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? AcknowledgedByName { get; set; }
    public string? AcknowledgementNote { get; set; }
}
