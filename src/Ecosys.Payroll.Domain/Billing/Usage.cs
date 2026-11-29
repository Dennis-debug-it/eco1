using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Billing;

/// <summary>
/// One organisation's usage on one business day: what it holds (employees, accounts, storage) at the time of the last
/// reading that day, and what it did that day (payrolls finalised, API calls, messages, webhooks). Counts only.
/// </summary>
public class TenantUsageSnapshot : TenantEntity
{
    public DateOnly Day { get; set; }
    public int Employees { get; set; }
    public int StaffUsers { get; set; }
    public int SelfServiceUsers { get; set; }
    public int ActiveUsers30d { get; set; }
    public int PayrollRunsFinalised { get; set; }
    public long StorageBytes { get; set; }
    public long ApiCalls { get; set; }
    public int EmailsSent { get; set; }
    public int SmsSent { get; set; }
    public int WhatsAppSent { get; set; }
    public int WebhooksDelivered { get; set; }
}

/// <summary>Calls to the public API by one organisation on one business day, added to by each server every minute.</summary>
public class ApiCallCount : TenantEntity
{
    public DateOnly Day { get; set; }
    public long Calls { get; set; }
}

/// <summary>Usage a plan can put a price on. Counted at invoice time for the month invoiced (storage: as it stands then).</summary>
public static class UsageMeters
{
    public const string ApiCalls = "api_calls", Sms = "sms", WhatsApp = "whatsapp", StorageGb = "storage_gb";

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [ApiCalls] = "Public API calls", [Sms] = "SMS messages", [WhatsApp] = "WhatsApp messages", [StorageGb] = "File storage (GB)",
    };

    public static IEnumerable<string> All => Labels.Keys;

    /// <summary>
    /// Messages Ecosys sends about the service itself (billing, support, data requests, announcements, operator alerts,
    /// sign-in codes and account security):
    /// never charged to the customer.
    /// </summary>
    public static readonly string[] OwnTemplatePrefixes = ["billing.", "support.", "data.", "platform.", "announcement", "auth."];
}

/// <summary>
/// One metered price on a plan: <see cref="Included"/> a month free, then <see cref="PricePerUnit"/> for each
/// <see cref="UnitSize"/> (or part of one) above it. E.g. 100,000 API calls included, then 50 per 1,000.
/// </summary>
public sealed class UsagePrice
{
    public required string Meter { get; set; }
    public decimal Included { get; set; }
    public decimal UnitSize { get; set; } = 1;
    public decimal PricePerUnit { get; set; }
}
