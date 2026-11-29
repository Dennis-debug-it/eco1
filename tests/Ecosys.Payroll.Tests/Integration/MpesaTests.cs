using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>M-Pesa payments reported by Safaricom, recorded against subscription invoices.</summary>
public partial class SaasTests
{
    private const string Mpesa = "/api/payments/mpesa";
    /// <summary>Safaricom sends PascalCase field names, exactly as written here.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Daraja = new();

    /// <summary>A customer with an open invoice, ready to be paid.</summary>
    private async Task<(HttpClient Admin, Guid TenantId, SubscriptionInvoice Invoice)> OwingAsync(string name)
    {
        var (admin, _, tenantId) = await SignUpAsync(name);
        await ConvertToPaidAsync(admin, tenantId);
        await RunBillingAsync((await SubscriptionAsync(tenantId)).CurrentPeriodEnd!.Value.AddDays(1), tenantId);
        return (admin, tenantId, await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().FirstAsync()));
    }

    private static object Paybill(string receipt, decimal amount, string reference, string shortCode = "600999") => new
    {
        TransactionType = "Pay Bill", TransID = receipt, TransTime = "20261129101500", TransAmount = amount.ToString("0.00"),
        BusinessShortCode = shortCode, BillRefNumber = reference, MSISDN = "254712345678", FirstName = "Wanjiru",
    };

    [Fact]
    public async Task A_paybill_payment_quoting_the_invoice_number_is_recorded_once()
    {
        var (_, tenantId, inv) = await OwingAsync("Paybill Payer Ltd");
        var anon = app.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.PostAsJsonAsync($"{Mpesa}/paybill/wrong-secret/confirmation", Paybill("QAZ1", inv.Total, inv.Number), Daraja)).StatusCode);

        var ok = await anon.PostAsJsonAsync($"{Mpesa}/paybill/mpesa-test-secret/confirmation", Paybill("QAZ123WSX", inv.Total, inv.Number.ToLowerInvariant()), Daraja);
        Assert.Contains("\"ResultCode\":0", await ok.Content.ReadAsStringAsync()); // Daraja's own field names
        await anon.PostAsJsonAsync($"{Mpesa}/paybill/mpesa-test-secret/confirmation", Paybill("QAZ123WSX", inv.Total, inv.Number), Daraja); // Safaricom retries

        var paid = await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().FirstAsync(i => i.Id == inv.Id));
        Assert.Equal(InvoiceStatus.Paid, paid.Status);
        Assert.Single(await app.WithDbAsync(tenantId, db => db.SubscriptionPayments.Where(p => p.Reference == "QAZ123WSX").ToListAsync()));
        var tx = await app.WithDbAsync(null, db => db.MpesaTransactions.AsNoTracking().SingleAsync(t => t.Receipt == "QAZ123WSX"));
        Assert.Equal(MpesaStatus.Matched, tx.Status);
        Assert.Equal("2547****678", tx.PhoneMasked); // the full number isn't kept
    }

    [Fact]
    public async Task A_payment_with_a_wrong_reference_waits_for_an_operator_to_match_it()
    {
        var (_, tenantId, inv) = await OwingAsync("Wrong Reference Ltd");
        var anon = app.CreateClient();
        await anon.PostAsJsonAsync($"{Mpesa}/paybill/mpesa-test-secret/confirmation", Paybill("EDC456RFV", inv.Total + 100m, "WRONGREF"), Daraja);

        var finance = await OperatorAsync(Roles.PlatformFinance);
        var row = (await finance.GetJson($"{P}/mpesa?status=Unmatched"))["transactions"]!.AsArray().First(t => t!["receipt"].Str() == "EDC456RFV")!;
        var matched = await finance.PostJson($"{P}/mpesa/{row["id"].Id()}/match", new { invoiceId = inv.Id });
        Assert.Equal("Matched", matched["status"].Str());
        Assert.Equal(100m, matched["excess"].Dec()); // paid too much: refund or credit by hand
        Assert.Equal(InvoiceStatus.Paid, (await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().FirstAsync(i => i.Id == inv.Id))).Status);
    }

    [Fact]
    public async Task A_customer_pays_from_the_billing_page_with_a_prompt_on_their_phone()
    {
        var (admin, tenantId, inv) = await OwingAsync("Phone Prompt Ltd");
        await RollOutAsync(100); // the prompt is behind a feature flag
        var started = await admin.PostJson($"{B}/billing/invoices/{inv.Id}/mpesa", new { phone = "0712 345 678" });
        var prompt = app.Mpesa.Prompts.Single(p => p.Reference == inv.Number);
        Assert.Equal("254712345678", prompt.Phone);
        Assert.Equal((int)Math.Ceiling(inv.Total), prompt.Amount);
        Assert.Equal("Pending", (await admin.GetJson($"{B}/billing/mpesa/{started["id"].Id()}"))["status"].Str());

        var callback = new
        {
            Body = new
            {
                stkCallback = new
                {
                    MerchantRequestID = "m-1", CheckoutRequestID = prompt.CheckoutId, ResultCode = 0, ResultDesc = "The service request is processed successfully.",
                    CallbackMetadata = new { Item = new object[] {
                        new { Name = "Amount", Value = prompt.Amount }, new { Name = "MpesaReceiptNumber", Value = "TGB789YHN" },
                        new { Name = "TransactionDate", Value = 20261129103000 }, new { Name = "PhoneNumber", Value = 254712345678 } } },
                },
            },
        };
        await app.CreateClient().PostAsJsonAsync($"{Mpesa}/stk/mpesa-test-secret", callback, Daraja);
        Assert.Equal("Matched", (await admin.GetJson($"{B}/billing/mpesa/{started["id"].Id()}"))["status"].Str());
        Assert.Equal(InvoiceStatus.Paid, (await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().FirstAsync(i => i.Id == inv.Id))).Status);
    }

    [Fact]
    public async Task A_prompt_cancelled_on_the_phone_leaves_the_invoice_open()
    {
        var (admin, tenantId, inv) = await OwingAsync("Cancelled Prompt Ltd");
        await RollOutAsync(100);
        var started = await admin.PostJson($"{B}/billing/invoices/{inv.Id}/mpesa", new { phone = "+254 712 345 678" });
        var checkout = app.Mpesa.Prompts.Single(p => p.Reference == inv.Number).CheckoutId;
        var callback = new { Body = new { stkCallback = new { MerchantRequestID = "m-2", CheckoutRequestID = checkout, ResultCode = 1032, ResultDesc = "Request cancelled by user" } } };
        await app.CreateClient().PostAsJsonAsync($"{Mpesa}/stk/mpesa-test-secret", callback, Daraja);

        var status = await admin.GetJson($"{B}/billing/mpesa/{started["id"].Id()}");
        Assert.Equal("Failed", status["status"].Str());
        Assert.Equal("Request cancelled by user", status["resultDescription"].Str());
        Assert.Equal(InvoiceStatus.Open, (await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.AsNoTracking().FirstAsync(i => i.Id == inv.Id))).Status);
        // Another organisation can't look at it.
        var (other, _, _) = await SignUpAsync("Other Payer Ltd");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{B}/billing/mpesa/{started["id"].Id()}")).StatusCode);
    }
}
