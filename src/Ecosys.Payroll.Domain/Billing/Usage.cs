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
