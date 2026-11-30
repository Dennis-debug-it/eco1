using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>
/// M-Pesa (Safaricom Daraja) settings, <c>Mpesa:*</c>. Credentials come from the server's environment only: never the
/// console or the database. <see cref="CallbackSecret"/> is part of the addresses Safaricom calls, so only Safaricom
/// (given those addresses at registration) can report payments.
/// </summary>
public sealed record MpesaOptions
{
    public bool Enabled { get; init; }
    /// <summary>"sandbox" or "production".</summary>
    public string Environment { get; init; } = "sandbox";
    /// <summary>The Paybill number customers pay to.</summary>
    public string? ShortCode { get; init; }
    public string? ConsumerKey { get; init; }
    public string? ConsumerSecret { get; init; }
    /// <summary>Lipa na M-Pesa Online passkey, for payment prompts.</summary>
    public string? Passkey { get; init; }
    public string? CallbackSecret { get; init; }
    /// <summary>The public address Safaricom can reach, e.g. https://payroll.example.co.ke.</summary>
    public string? CallbackBaseUrl { get; init; }

    public string ApiBase => Environment == "production" ? "https://api.safaricom.co.ke" : "https://sandbox.safaricom.co.ke";
    public bool Configured => Enabled && !string.IsNullOrWhiteSpace(ShortCode) && !string.IsNullOrWhiteSpace(CallbackSecret) && !string.IsNullOrWhiteSpace(CallbackBaseUrl);
    public string Callback(string path) => $"{CallbackBaseUrl!.TrimEnd('/')}/api/payments/mpesa/{path.Replace("{secret}", CallbackSecret)}";

    public static MpesaOptions From(IConfiguration config) => config.GetSection("Mpesa").Get<MpesaOptions>() ?? new MpesaOptions();
}

/// <summary>Calls to Safaricom's Daraja API. Swapped for a fake in tests.</summary>
public interface IMpesaClient
{
    /// <summary>Sends a payment prompt to the phone; returns Safaricom's CheckoutRequestID.</summary>
    Task<string> PromptAsync(string phone254, int amount, string accountReference, string description, CancellationToken ct);
    Task RegisterPaybillUrlsAsync(CancellationToken ct);
}

public sealed class DarajaClient(HttpClient http, MpesaOptions options) : IMpesaClient
{
    private async Task<string> TokenAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{options.ApiBase}/oauth/v1/generate?grant_type=client_credentials");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ConsumerKey}:{options.ConsumerSecret}")));
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("access_token").GetString()!;
    }

    private async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{options.ApiBase}{path}") { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        using var res = await http.SendAsync(req, ct);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!res.IsSuccessStatusCode)
            throw new DomainException($"M-Pesa refused the request: {(json.TryGetProperty("errorMessage", out var m) ? m.GetString() : res.StatusCode.ToString())}", "MPESA");
        return json;
    }

    public async Task<string> PromptAsync(string phone254, int amount, string accountReference, string description, CancellationToken ct)
    {
        var timestamp = BusinessClock.Now().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var json = await PostAsync("/mpesa/stkpush/v1/processrequest", new
        {
            BusinessShortCode = options.ShortCode, Password = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ShortCode}{options.Passkey}{timestamp}")), Timestamp = timestamp,
            TransactionType = "CustomerPayBillOnline", Amount = amount, PartyA = phone254, PartyB = options.ShortCode, PhoneNumber = phone254,
            CallBackURL = options.Callback("stk/{secret}"), AccountReference = accountReference, TransactionDesc = description,
        }, ct);
        return json.GetProperty("CheckoutRequestID").GetString()!;
    }

    public Task RegisterPaybillUrlsAsync(CancellationToken ct) => PostAsync("/mpesa/c2b/v1/registerurl", new
    {
        ShortCode = options.ShortCode, ResponseType = "Completed",
        ConfirmationURL = options.Callback("paybill/{secret}/confirmation"), ValidationURL = options.Callback("paybill/{secret}/validation"),
    }, ct);
}

/// <summary>Records M-Pesa payments against subscription invoices, or leaves them for an operator to match.</summary>
public sealed class MpesaService(PayrollDbContext db, BillingService billing, IMpesaClient client, MpesaOptions options)
{
    /// <summary>A Paybill payment Safaricom reports. Safe to receive twice: the receipt is recorded once.</summary>
    public async Task<MpesaTransaction?> PaybillAsync(JsonElement p, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // a payment names its invoice, in whichever organisation
        var receipt = Str(p, "TransID");
        if (string.IsNullOrWhiteSpace(receipt) || await db.MpesaTransactions.AnyAsync(t => t.Receipt == receipt, ct)) return null;
        var tx = new MpesaTransaction
        {
            Kind = MpesaKind.Paybill, Receipt = receipt, Amount = decimal.Parse(Str(p, "TransAmount") ?? "0", CultureInfo.InvariantCulture),
            AccountReference = Str(p, "BillRefNumber")?.Trim().ToUpperInvariant(), PhoneMasked = MpesaTransaction.Mask(Str(p, "MSISDN")), PayerName = Str(p, "FirstName"),
            ShortCode = Str(p, "BusinessShortCode"), PaidAt = ParseTime(Str(p, "TransTime")),
        };
        db.MpesaTransactions.Add(tx);
        if (tx.ShortCode != options.ShortCode) Unmatched(tx, $"Paid to short code {tx.ShortCode}, not ours.");
        else if (await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Number == tx.AccountReference, ct) is { } inv) await RecordAsync(tx, inv, ct);
        else Unmatched(tx, $"No invoice numbered '{tx.AccountReference}'.");
        await db.SaveChangesAsync(ct);
        return tx;
    }

    /// <summary>Sends a payment prompt for an open invoice to the customer's phone.</summary>
    public async Task<MpesaTransaction> PromptAsync(SubscriptionInvoice inv, string phone, CancellationToken ct)
    {
        if (!options.Configured) throw new InvalidStateException("M-Pesa payments aren't set up on this server.");
        if (inv.Status != InvoiceStatus.Open || inv.Balance <= 0) throw new InvalidStateException($"Invoice {inv.Number} has nothing to pay.");
        var normalised = KenyaIdentifiers.NormalisePhone(phone) ?? throw new DomainException("Enter an M-Pesa number like 0712 345 678.", "VALIDATION");
        var phone254 = new string(normalised.Where(char.IsAsciiDigit).ToArray());
        var amount = (int)Math.Ceiling(inv.Balance); // M-Pesa takes whole shillings
        var checkout = await client.PromptAsync(phone254, amount, inv.Number, $"Ecosys {inv.Number}", ct);
        var tx = new MpesaTransaction
        {
            Kind = MpesaKind.PhonePrompt, Status = MpesaStatus.Pending, CheckoutRequestId = checkout, Amount = amount, AccountReference = inv.Number,
            PhoneMasked = MpesaTransaction.Mask(phone254), ShortCode = options.ShortCode, InvoiceId = inv.Id, TenantId = inv.TenantId,
        };
        db.MpesaTransactions.Add(tx);
        await db.SaveChangesAsync(ct);
        return tx;
    }

    /// <summary>The result of a payment prompt: paid, cancelled on the phone, timed out.</summary>
    public async Task<MpesaTransaction?> PromptResultAsync(JsonElement body, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // a payment names its invoice, in whichever organisation
        var cb = body.GetProperty("Body").GetProperty("stkCallback");
        var checkout = cb.GetProperty("CheckoutRequestID").GetString();
        var tx = await db.MpesaTransactions.FirstOrDefaultAsync(t => t.CheckoutRequestId == checkout && t.Status == MpesaStatus.Pending, ct);
        if (tx is null) return null;
        var code = cb.GetProperty("ResultCode").ValueKind == JsonValueKind.Number ? cb.GetProperty("ResultCode").GetInt32() : int.Parse(cb.GetProperty("ResultCode").GetString()!);
        tx.ResultDescription = cb.TryGetProperty("ResultDesc", out var desc) ? desc.GetString() : null;
        if (code != 0) { tx.Status = MpesaStatus.Failed; await db.SaveChangesAsync(ct); return tx; }

        var items = cb.GetProperty("CallbackMetadata").GetProperty("Item").EnumerateArray()
            .Where(i => i.TryGetProperty("Value", out _)).ToDictionary(i => i.GetProperty("Name").GetString()!, i => i.GetProperty("Value"));
        tx.Receipt = items["MpesaReceiptNumber"].GetString();
        tx.Amount = items["Amount"].GetDecimal();
        tx.PaidAt = items.TryGetValue("TransactionDate", out var when) ? ParseTime(when.ToString()) : DateTimeOffset.UtcNow;
        if (await db.MpesaTransactions.AnyAsync(t => t.Receipt == tx.Receipt && t.Id != tx.Id, ct))
        {
            // Already reported as a Paybill payment and recorded there.
            tx.Status = MpesaStatus.Matched; tx.Receipt = null; tx.ResultDescription = "Recorded through the Paybill report.";
        }
        else if (await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == tx.InvoiceId, ct) is { } inv) await RecordAsync(tx, inv, ct);
        else Unmatched(tx, "The invoice no longer exists.");
        await db.SaveChangesAsync(ct);
        return tx;
    }

    /// <summary>An operator matching a payment nobody could place.</summary>
    public async Task<MpesaTransaction> MatchAsync(Guid id, Guid invoiceId, string? by, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // a payment names its invoice, in whichever organisation
        var tx = await db.MpesaTransactions.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new NotFoundException(nameof(MpesaTransaction), id);
        if (tx.Status != MpesaStatus.Unmatched) throw new InvalidStateException("Only an unmatched payment can be matched.");
        var inv = await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException(nameof(SubscriptionInvoice), invoiceId);
        await RecordAsync(tx, inv, ct);
        if (tx.Status != MpesaStatus.Matched) throw new InvalidStateException(tx.ResultDescription ?? "That invoice can't take this payment.");
        tx.MatchedByName = by;
        await db.SaveChangesAsync(ct);
        return tx;
    }

    private async Task RecordAsync(MpesaTransaction tx, SubscriptionInvoice inv, CancellationToken ct)
    {
        if (inv.Status != InvoiceStatus.Open || inv.Balance <= 0) { Unmatched(tx, $"Invoice {inv.Number} is already {inv.Status.ToString().ToLowerInvariant()}."); return; }
        var applied = Math.Min(tx.Amount, inv.Balance);
        tx.Excess = tx.Amount - applied;
        await billing.RecordPaymentAsync(inv.Id, applied, BillingPaymentMethod.MPesa, tx.Receipt!, tx.PaidAt, tx.Excess > 0 ? $"M-Pesa; {tx.Excess:N2} paid beyond the balance" : "M-Pesa", BusinessClock.Today(), ct);
        tx.Status = MpesaStatus.Matched; tx.InvoiceId = inv.Id; tx.TenantId = inv.TenantId;
        tx.ResultDescription = tx.Excess > 0 ? $"{tx.Excess:N2} more than the balance: refund or credit it by hand." : null;
    }

    private static void Unmatched(MpesaTransaction tx, string why) { tx.Status = MpesaStatus.Unmatched; tx.ResultDescription = why; }
    private static string? Str(JsonElement p, string name) => p.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;

    /// <summary>Daraja times are "yyyyMMddHHmmss" in East Africa Time.</summary>
    private static DateTimeOffset? ParseTime(string? s) =>
        DateTime.TryParseExact(s, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new DateTimeOffset(local, BusinessClock.Zone.GetUtcOffset(local)) : null;
}
