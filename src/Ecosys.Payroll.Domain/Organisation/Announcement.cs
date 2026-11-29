using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

public enum AnnouncementKind { Info, Maintenance, Release, Warning }
public enum AnnouncementAudience { Everyone, Plans, Organisations }
public enum AnnouncementStatus { Draft, Published, Withdrawn }

/// <summary>
/// A message from the operator to customers: shown as a banner in the app while it runs, optionally emailed to
/// administrators when published, and (for <see cref="AnnouncementKind.Release"/>) kept on the "What's new" page.
/// Platform-level: not any one organisation's record.
/// </summary>
public class Announcement : Entity
{
    public required string Title { get; set; }
    public required string Body { get; set; }
    public AnnouncementKind Kind { get; set; }
    public AnnouncementAudience Audience { get; set; }
    /// <summary>Plan codes, when <see cref="Audience"/> is Plans.</summary>
    public List<string> PlanCodes { get; set; } = [];
    /// <summary>Organisations, when <see cref="Audience"/> is Organisations.</summary>
    public List<Guid> TenantIds { get; set; } = [];
    /// <summary>Shown only to organisations' administrators, not every user.</summary>
    public bool AdministratorsOnly { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public bool EmailAdministrators { get; set; }
    public AnnouncementStatus Status { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? PublishedBy { get; set; }
    public int EmailsQueued { get; set; }

    public bool RunsAt(DateTimeOffset now) => Status == AnnouncementStatus.Published && StartsAt <= now && (EndsAt is null || EndsAt > now);

    public bool Reaches(Guid tenantId, string? planCode) => Audience switch
    {
        AnnouncementAudience.Everyone => true,
        AnnouncementAudience.Plans => planCode is not null && PlanCodes.Contains(planCode),
        AnnouncementAudience.Organisations => TenantIds.Contains(tenantId),
        _ => false,
    };
}

/// <summary>One person closing an announcement's banner. It stays on "What's new" if it is a release note.</summary>
public class AnnouncementDismissal : TenantEntity
{
    public Guid AnnouncementId { get; set; }
    public Guid UserId { get; set; }
}
