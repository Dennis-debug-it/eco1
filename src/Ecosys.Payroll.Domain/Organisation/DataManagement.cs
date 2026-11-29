using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

public enum DeletionStatus { Scheduled, Completed, Cancelled }
public enum RestoreStatus { Requested, InProgress, Completed, Rejected }

/// <summary>
/// Deleting an organisation that has left. Scheduled by one operator once the retention period has passed (the
/// administrators are told, so they can ask for an export), carried out by a different platform administrator after
/// the notice period. Kept after the data is gone, as the record that it was deleted, when and by whom. Platform-level:
/// it outlives the organisation's own records.
/// </summary>
public class DeletionRequest : Entity
{
    public Guid OrganisationId { get; set; }
    public required string OrganisationName { get; set; }
    public required string OrganisationSlug { get; set; }
    public required string Reason { get; set; }
    public DeletionStatus Status { get; set; }
    public Guid? RequestedById { get; set; }
    public string? RequestedByName { get; set; }
    public DateTimeOffset? NoticeSentAt { get; set; }
    /// <summary>The earliest day the deletion may be carried out: the end of the notice period.</summary>
    public DateOnly EarliestOn { get; set; }
    public Guid? ApprovedById { get; set; }
    public string? ApprovedByName { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>Rows deleted per table, and what was kept (subscription invoices and payments, for tax records).</summary>
    public string? Summary { get; set; }
    public string? CancelledByName { get; set; }
}

/// <summary>
/// A request to bring back an organisation's data from a backup. Restoring one organisation out of a whole-database
/// backup is a manual job (see docs/operations.md); this tracks who asked, what for, and how it went.
/// </summary>
public class RestoreRequest : Entity
{
    public Guid OrganisationId { get; set; }
    public required string OrganisationName { get; set; }
    public required string Reason { get; set; }
    /// <summary>The moment the data should be restored to (the backup before it is used).</summary>
    public DateTimeOffset? RestorePoint { get; set; }
    public RestoreStatus Status { get; set; }
    public string? RequestedByName { get; set; }
    public string? HandledByName { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>How long an organisation's records are kept after it leaves, and the notice before deletion.</summary>
public static class DataRetention
{
    public const int DefaultDays = 90;
    public const int NoticeDays = 14;
}
