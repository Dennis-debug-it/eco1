using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Billing;

public enum ExpenseStatus { Pending, Approved, Rejected, Void }
public enum ExpensePaymentMethod { Bank, Mpesa, Card, Cash, Other }

/// <summary>What Ecosys spends money on, for the profit and loss view.</summary>
public static class ExpenseCategories
{
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["hosting"] = "Hosting & infrastructure", ["software"] = "Software & subscriptions", ["staff"] = "Salaries & contractors",
        ["messaging"] = "SMS, WhatsApp & email", ["payments"] = "Payment & bank charges", ["marketing"] = "Marketing & sales",
        ["office"] = "Office & rent", ["travel"] = "Travel", ["professional"] = "Legal, audit & professional fees",
        ["taxes"] = "Taxes, licences & levies", ["equipment"] = "Equipment", ["other"] = "Other",
    };
}

/// <summary>
/// A business expense of Ecosys itself (platform-level, not any organisation's). Recorded with its receipt by one
/// operator and approved by another; only approved expenses count in the profit and loss. Never deleted: a mistake is
/// voided with a reason.
/// </summary>
public class PlatformExpense : Entity
{
    public required string Number { get; set; }
    public DateOnly Date { get; set; }
    public required string Category { get; set; }
    public required string Vendor { get; set; }
    public required string Description { get; set; }
    public string Currency { get; set; } = "KES";
    /// <summary>Before VAT.</summary>
    public decimal Amount { get; set; }
    /// <summary>Input VAT on the supplier's invoice, claimable against VAT on Ecosys's own invoices.</summary>
    public decimal Vat { get; set; }
    public decimal Total { get; set; }
    public ExpensePaymentMethod PaymentMethod { get; set; }
    public string? Reference { get; set; }
    public string? SupplierInvoiceNumber { get; set; }
    public string? SupplierTaxPin { get; set; }
    public string? Notes { get; set; }
    public ExpenseStatus Status { get; set; }
    public string? RecordedByName { get; set; }
    public Guid? DecidedBy { get; set; }
    public string? DecidedByName { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
    public byte[]? Receipt { get; set; }
    public string? ReceiptName { get; set; }
    public string? ReceiptContentType { get; set; }
}
