using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

/// <summary>Where a prospect is in the sales pipeline.</summary>
public enum LeadStage { New, Contacted, Qualified, Proposal, Negotiation, Won, Lost }
public enum LeadSource { Website, Referral, Event, Outbound, Partner, Signup, Other }
public enum LeadActivityKind { Note, Call, Email, Meeting, StageChange, Quotation }

/// <summary>
/// A prospective customer in the operator's sales pipeline. Platform-level: Ecosys's own record about a company, not any
/// organisation's data. Once won, <see cref="OrganisationId"/> links it to the organisation that was opened for them.
/// </summary>
public class Lead : Entity
{
    public required string Company { get; set; }
    public string? ContactName { get; set; }
    public string? ContactTitle { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Industry { get; set; }
    public string? Location { get; set; }
    /// <summary>Roughly how many employees they would run payroll for: what a quotation is sized on.</summary>
    public int? Employees { get; set; }
    public LeadSource Source { get; set; }
    public LeadStage Stage { get; set; }
    public string? InterestedPlanCode { get; set; }
    /// <summary>Expected monthly value (ex VAT). Money: shown only to operators with billing rights.</summary>
    public decimal? EstimatedMonthlyValue { get; set; }
    public Guid? OwnerId { get; set; }
    public string? OwnerName { get; set; }
    public DateOnly? NextFollowUpOn { get; set; }
    public string? Notes { get; set; }
    public string? LostReason { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? OrganisationId { get; set; }
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;

    public bool IsOpen => Stage is not (LeadStage.Won or LeadStage.Lost);
}

/// <summary>One entry in a lead's timeline: a call, a meeting, an email sent from the console, a stage change.</summary>
public class LeadActivity : Entity
{
    public Guid LeadId { get; set; }
    public LeadActivityKind Kind { get; set; }
    public required string Summary { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public string? ByName { get; set; }
}

public enum QuotationStatus { Draft, Sent, Accepted, Declined, Withdrawn }

public class QuotationLine
{
    public required string Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>
/// A price offer to a lead. Drafts are edited freely; once sent it is frozen (what the customer received), and a change
/// is a revision: a new draft that replaces it.
/// </summary>
public class Quotation : Entity
{
    public required string Number { get; set; }
    public Guid LeadId { get; set; }
    public int Revision { get; set; }
    /// <summary>The quotation this one revises, withdrawn when this is sent.</summary>
    public Guid? RevisesId { get; set; }
    public QuotationStatus Status { get; set; }
    public string Currency { get; set; } = "KES";
    public string? PlanCode { get; set; }
    public BillingInterval Interval { get; set; }
    public List<QuotationLine> Lines { get; set; } = [];
    public decimal Subtotal { get; set; }
    public decimal VatRate { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
    public DateOnly IssuedOn { get; set; }
    public DateOnly ValidUntil { get; set; }
    public string? Notes { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerEmail { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? SentBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }

    public bool IsExpired(DateOnly today) => Status == QuotationStatus.Sent && ValidUntil < today;

    public void EnsureDraft()
    {
        if (Status != QuotationStatus.Draft)
            throw new DomainException("A sent quotation is what the customer received and can't change. Revise it to send a new version.", "QUOTATION_FROZEN");
    }
}
