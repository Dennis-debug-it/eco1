using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Billing;

/// <summary>
/// Features a plan can switch on, and the operator can grant or withdraw for one organisation. Core payroll, statutory
/// returns, employees, leave, self-service, exits and expenses are in every plan.
/// </summary>
public static class PlanFeatures
{
    public const string Recruitment = "recruitment";
    public const string Performance = "performance";
    public const string Learning = "learning";
    /// <summary>Employee relations cases (discipline, grievances).</summary>
    public const string Cases = "cases";
    /// <summary>Positions, benefits and company assets. Dependants and beneficiaries stay in every plan.</summary>
    public const string PeopleRecords = "people_records";
    /// <summary>API keys, the public API (<c>/api/v1</c>) and webhooks.</summary>
    public const string Api = "api";

    /// <summary>The talent modules, which used to be a single "HR suite" switch (<c>hr_suite</c>, migrated to these).</summary>
    public static readonly string[] HrModules = [Recruitment, Performance, Learning, Cases, PeopleRecords];

    public static readonly string[] All = [.. HrModules, Api];

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [Recruitment] = "Recruitment", [Performance] = "Performance", [Learning] = "Learning & development", [Cases] = "Employee relations cases",
        [PeopleRecords] = "Positions, benefits & assets", [Api] = "API & webhooks",
    };
}

/// <summary>
/// The operator switching one feature on or off for one organisation, whatever its plan says: a pilot, a negotiated
/// extra, or a module withdrawn. Lapses on <see cref="ExpiresOn"/>; the plan applies again from the next day.
/// </summary>
public class TenantFeatureOverride : TenantEntity
{
    public required string Feature { get; set; }
    public bool Enabled { get; set; }
    public required string Reason { get; set; }
    public DateOnly? ExpiresOn { get; set; }
    public string? SetByName { get; set; }

    public bool AppliesOn(DateOnly day) => ExpiresOn is null || ExpiresOn >= day;
}

/// <summary>
/// A price list entry offered by the platform operator. Platform-level (not tenant-owned). Prices exclude VAT.
/// Changing a plan affects the next invoice for every subscriber on it; issued invoices keep their own copy of the price.
/// </summary>
public class Plan : Entity
{
    public required string Code { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string Currency { get; set; } = "KES";
    /// <summary>Flat monthly fee, which covers <see cref="IncludedEmployees"/>.</summary>
    public decimal MonthlyBaseFee { get; set; }
    public int IncludedEmployees { get; set; }
    /// <summary>Monthly price for each employee above <see cref="IncludedEmployees"/>.</summary>
    public decimal PricePerAdditionalEmployee { get; set; }
    /// <summary>Hard cap on employees on the books; null means no cap.</summary>
    public int? MaxEmployees { get; set; }
    /// <summary>Hard cap on legal entities (companies); null means no cap.</summary>
    public int? MaxLegalEntities { get; set; }
    /// <summary>
    /// Hard cap on staff accounts: active users holding any role besides Employee. Employees' self-service accounts never
    /// count, so self-service is never blocked. Null means no cap.
    /// </summary>
    public int? MaxUsers { get; set; }
    public List<string> Features { get; set; } = [];
    /// <summary>Prices for metered usage above a monthly allowance, invoiced monthly in arrears. Empty: usage isn't charged.</summary>
    public List<UsagePrice> UsagePrices { get; set; } = [];
    /// <summary>Percentage off the base fee for a quarter paid up front (0 offers quarterly with no discount). Null: not offered.</summary>
    public decimal? QuarterlyDiscountPercent { get; set; }
    /// <summary>Percentage off the base fee for a year paid up front. Null: not offered.</summary>
    public decimal? AnnualDiscountPercent { get; set; }
    /// <summary>Shown on the sign-up page and offered to customers. Private plans are assigned by the operator.</summary>
    public bool IsPublic { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }

    public bool Has(string feature) => Features.Contains(feature);
}

/// <summary>
/// How often the base fee is billed. Monthly: base fee and extra employees together, in arrears. Quarterly and annual:
/// the base fee for the whole term up front (less the plan's discount), extra employees still monthly in arrears.
/// </summary>
public enum BillingInterval { Monthly, Quarterly, Annual }

public static class BillingIntervals
{
    public static int Months(this BillingInterval i) => i switch { BillingInterval.Quarterly => 3, BillingInterval.Annual => 12, _ => 1 };

    /// <summary>The plan's discount for paying the term up front, or null when the plan doesn't offer that interval.</summary>
    public static decimal? DiscountPercent(this Plan p, BillingInterval i) => i switch
    {
        BillingInterval.Quarterly => p.QuarterlyDiscountPercent, BillingInterval.Annual => p.AnnualDiscountPercent, _ => 0m,
    };

    public static bool Offers(this Plan p, BillingInterval i) => p.DiscountPercent(i) is not null;
}

public enum SubscriptionStatus
{
    /// <summary>Free trial; full use of the plan until <see cref="Subscription.TrialEndsOn"/>.</summary>
    Trialing,
    /// <summary>Paying customer in good standing.</summary>
    Active,
    /// <summary>An invoice is overdue. Still fully usable during the grace period.</summary>
    PastDue,
    /// <summary>Read-only: the trial ended without activation, or an invoice is overdue beyond the grace period.</summary>
    Suspended,
    /// <summary>Read-only: the customer cancelled. Data stays available for export until it is purged under the retention policy.</summary>
    Cancelled,
}

/// <summary>One per tenant. A tenant without a subscription is operator-managed (licensed install or contract) and is not billed or restricted.</summary>
public class Subscription : TenantEntity
{
    /// <summary>Suspension reason when a trial ends without billing details. The customer can reactivate this one themselves.</summary>
    public const string TrialEndedReason = "Trial ended";

    public Guid PlanId { get; set; }
    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.Trialing;
    public DateOnly? TrialEndsOn { get; set; }
    /// <summary>Set when the customer confirms billing details. A trial that ends without activation is suspended.</summary>
    public DateTimeOffset? ActivatedAt { get; set; }
    /// <summary>Current monthly billing period. Billed in arrears when it ends.</summary>
    public DateOnly? CurrentPeriodStart { get; set; }
    public DateOnly? CurrentPeriodEnd { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CancellationReason { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    public string? SuspensionReason { get; set; }
    public string? BillingName { get; set; }
    public string? BillingEmail { get; set; }
    /// <summary>Customer's KRA PIN, printed on tax invoices.</summary>
    public string? BillingTaxPin { get; set; }
    public string? BillingAddress { get; set; }

    /// <summary>Limits agreed for this customer in place of the plan's (null keeps the plan's). Set by the operator.</summary>
    public int? MaxEmployeesOverride { get; set; }
    public int? MaxLegalEntitiesOverride { get; set; }
    public int? MaxUsersOverride { get; set; }
    public string? LimitsOverrideReason { get; set; }
    /// <summary>How the base fee is billed now. Monthly for every subscription created before intervals existed.</summary>
    public BillingInterval Interval { get; set; }
    /// <summary>An interval change waiting for the next renewal: the end of the prepaid term, or the next month for monthly billing.</summary>
    public BillingInterval? NextInterval { get; set; }
    /// <summary>The prepaid term the base fee was invoiced for up front (quarterly and annual only).</summary>
    public DateOnly? TermStart { get; set; }
    public DateOnly? TermEnd { get; set; }

    /// <summary>When the service paid for runs out: the prepaid term's end, else the current monthly period's.</summary>
    public DateOnly? PaidThrough => Interval != BillingInterval.Monthly && TermEnd is not null ? TermEnd : CurrentPeriodEnd;

    /// <summary>Days after an invoice falls due before the account turns read-only, in place of the platform default. Set by the operator.</summary>
    public int? GraceDaysOverride { get; set; }

    /// <summary>Suspended and cancelled tenants can read and export, but not change anything.</summary>
    public bool IsReadOnly => Status is SubscriptionStatus.Suspended or SubscriptionStatus.Cancelled;

    /// <summary>
    /// Still within the free-trial stage: a trial was given and no paid billing period has started (conversion,
    /// activation and operator-started subscriptions all set one). True while trialing, and also while suspended or
    /// cancelled during the trial, so reopening the account returns it to the trial rather than starting billing.
    /// </summary>
    public bool InTrialStage => TrialEndsOn is not null && CurrentPeriodStart is null;
}

/// <summary>
/// The VAT rate charged on subscription invoices from <see cref="EffectiveFrom"/> until the next version starts. A change
/// is a new version dated in the future; a version already in force is never edited, so issued invoices always match.
/// Without any version, the server configuration's rate applies.
/// </summary>
public class VatRateVersion : Entity
{
    public decimal Rate { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public required string Reason { get; set; }
    public string? SetByName { get; set; }
}

public enum InvoiceStatus { Open, Paid, Void }

/// <summary>Period: one month in arrears (base fee and/or extra employees). Term: a quarter's or year's base fee in advance.</summary>
public enum InvoiceKind { Period, Term }

public sealed class InvoiceLine
{
    public required string Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>The operator's invoice to a customer for one billing period. Immutable once issued except for payment and voiding.</summary>
public class SubscriptionInvoice : TenantEntity
{
    public required string Number { get; set; }
    public Guid SubscriptionId { get; set; }
    public InvoiceKind Kind { get; set; }
    public required string PlanCode { get; set; }
    public required string PlanName { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public DateOnly IssuedOn { get; set; }
    public DateOnly DueOn { get; set; }
    public string Currency { get; set; } = "KES";
    public List<InvoiceLine> Lines { get; set; } = [];
    /// <summary>Employees counted for the period (headcount when the invoice was issued).</summary>
    public int BillableEmployees { get; set; }
    public decimal Subtotal { get; set; }
    public decimal VatRate { get; set; }
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
    public decimal AmountPaid { get; set; }
    public InvoiceStatus Status { get; set; } = InvoiceStatus.Open;
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    public string? BillingName { get; set; }
    public string? BillingTaxPin { get; set; }

    public decimal Balance => Status == InvoiceStatus.Open ? Total - AmountPaid : 0m;
}

public enum BillingPaymentMethod { MPesa, BankTransfer, Card, Cheque, Other }

/// <summary>Money received against an invoice. Recorded by the operator, or by a payment provider callback.</summary>
public class SubscriptionPayment : TenantEntity
{
    public Guid InvoiceId { get; set; }
    public decimal Amount { get; set; }
    public BillingPaymentMethod Method { get; set; }
    public required string Reference { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string? RecordedByName { get; set; }
    public string? Notes { get; set; }
}

/// <summary>Raised when an action would exceed what the tenant's plan allows, or the subscription is read-only.</summary>
public sealed class PlanLimitException(string message, string code = "PLAN_LIMIT") : DomainException(message, code);
