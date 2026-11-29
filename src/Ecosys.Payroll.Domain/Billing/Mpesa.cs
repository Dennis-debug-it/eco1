using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Billing;

public enum MpesaKind { Paybill, PhonePrompt }
public enum MpesaStatus { Pending, Matched, Unmatched, Failed }

/// <summary>
/// One M-Pesa payment (or attempt) reported by Safaricom: a Paybill payment, or a payment prompt sent to a customer's
/// phone. Matched to a subscription invoice by its number, or left for an operator to match. Platform-level: an unknown
/// payment belongs to no organisation until someone matches it.
/// </summary>
public class MpesaTransaction : Entity
{
    public MpesaKind Kind { get; set; }
    public MpesaStatus Status { get; set; }
    /// <summary>The M-Pesa receipt (TransID), unique per payment. Null for a prompt still waiting.</summary>
    public string? Receipt { get; set; }
    public decimal Amount { get; set; }
    /// <summary>What the payer typed as the account: should be the invoice number.</summary>
    public string? AccountReference { get; set; }
    /// <summary>Masked, e.g. 2547****149. The full number isn't kept.</summary>
    public string? PhoneMasked { get; set; }
    public string? PayerName { get; set; }
    public string? ShortCode { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    /// <summary>For a phone prompt: Safaricom's id for it, which its result callback quotes.</summary>
    public string? CheckoutRequestId { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? TenantId { get; set; }
    public string? ResultDescription { get; set; }
    public string? MatchedByName { get; set; }
    /// <summary>Paid beyond the invoice's balance: to refund or credit by hand.</summary>
    public decimal Excess { get; set; }

    public static string Mask(string? phone)
    {
        var digits = new string((phone ?? "").Where(char.IsAsciiDigit).ToArray());
        return digits.Length < 7 ? "****" : $"{digits[..4]}****{digits[^3..]}";
    }
}
