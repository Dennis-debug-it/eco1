using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Identity;

public enum TicketCategory { Payroll, Statutory, Billing, Access, Bug, FeatureRequest, Other }
public enum TicketPriority { Low, Normal, High, Urgent }
public enum TicketStatus { Open, InProgress, WaitingOnCustomer, Resolved, Closed }

/// <summary>
/// A customer's request for help, raised inside the app and handled in the operator console. Lives in the customer's
/// organisation, so their administrators can see every ticket their people raised.
/// </summary>
public class SupportTicket : TenantEntity
{
    public required string Number { get; set; }
    public required string Subject { get; set; }
    public TicketCategory Category { get; set; }
    public TicketPriority Priority { get; set; }
    public TicketStatus Status { get; set; }
    public Guid RaisedById { get; set; }
    public required string RaisedByName { get; set; }
    public string? RaisedByEmail { get; set; }
    public Guid? AssignedToId { get; set; }
    public string? AssignedToName { get; set; }
    public DateTimeOffset? FirstResponseAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Flagged for senior attention (Urgent, or escalated by an operator).</summary>
    public bool Escalated { get; set; }
}

/// <summary>A reply on a ticket. <see cref="Internal"/> notes are between operators and never shown to the customer.</summary>
public class SupportTicketMessage : TenantEntity
{
    public Guid TicketId { get; set; }
    public required string AuthorName { get; set; }
    public bool FromEcosys { get; set; }
    public bool Internal { get; set; }
    public required string Body { get; set; }
}
