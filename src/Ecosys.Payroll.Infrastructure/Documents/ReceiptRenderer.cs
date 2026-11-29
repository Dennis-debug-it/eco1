using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Infrastructure.Services.Saas;

namespace Ecosys.Payroll.Infrastructure.Documents;

/// <summary>Proof of one payment against a subscription invoice, for the customer's records.</summary>
public static class ReceiptRenderer
{
    public static string Number(SubscriptionPayment p) => $"RCT-{p.Id.ToString("N")[..8].ToUpperInvariant()}";

    public static byte[] Render(SubscriptionPayment p, SubscriptionInvoice inv, string customerName, SaasOptions seller)
    {
        var pdf = new PdfWriter();
        float left = 50, right = pdf.Width - 50, y = 60;
        pdf.Text(left, y, seller.SellerName, 16, bold: true);
        pdf.Text(right, y, "RECEIPT", 14, bold: true, align: TextAlign.Right);
        y += 16;
        if (!string.IsNullOrWhiteSpace(seller.SellerAddress)) { pdf.Text(left, y, seller.SellerAddress, 9); y += 12; }
        if (!string.IsNullOrWhiteSpace(seller.SellerTaxPin)) { pdf.Text(left, y, $"KRA PIN: {seller.SellerTaxPin}", 9); y += 12; }
        if (!string.IsNullOrWhiteSpace(seller.SupportEmail)) pdf.Text(left, y, seller.SupportEmail, 9);

        y = 110;
        pdf.Text(left, y, "Received from", 9, bold: true);
        pdf.Text(330, y, "Receipt", 9, bold: true); pdf.Text(right, y, Number(p), 9, align: TextAlign.Right);
        y += 13;
        pdf.Text(left, y, inv.BillingName ?? customerName, 10, maxWidth: 260);
        pdf.Text(330, y, "Date received", 9); pdf.Text(right, y, p.ReceivedAt.ToString("d MMM yyyy"), 9, align: TextAlign.Right);
        y += 13;
        if (!string.IsNullOrWhiteSpace(inv.BillingTaxPin)) pdf.Text(left, y, $"KRA PIN: {inv.BillingTaxPin}", 9);
        pdf.Text(330, y, "Method", 9); pdf.Text(right, y, Method(p.Method), 9, align: TextAlign.Right);
        y += 13;
        pdf.Text(330, y, "Reference", 9); pdf.Text(right, y, p.Reference, 9, align: TextAlign.Right);

        y = 190;
        pdf.Rect(left, y - 11, right - left, 16, 0.92f);
        pdf.Text(left + 4, y, "For", 9, bold: true);
        pdf.Text(right - 4, y, $"Amount ({inv.Currency})", 9, bold: true, align: TextAlign.Right);
        y += 20;
        pdf.Text(left + 4, y, $"Invoice {inv.Number}: {inv.PlanName} plan, {inv.PeriodStart:d MMM yyyy} – {inv.PeriodEnd:d MMM yyyy}", 9, maxWidth: 380);
        pdf.Text(right - 4, y, p.Amount.ToString("N2"), 9, bold: true, align: TextAlign.Right);
        y += 16;
        pdf.Line(left, y - 6, right, y - 6);
        y += 8;
        pdf.Text(460, y, "Invoice total", 9, align: TextAlign.Right); pdf.Text(right - 4, y, inv.Total.ToString("N2"), 9, align: TextAlign.Right); y += 14;
        pdf.Text(460, y, "Paid to date", 9, align: TextAlign.Right); pdf.Text(right - 4, y, inv.AmountPaid.ToString("N2"), 9, align: TextAlign.Right); y += 14;
        pdf.Text(460, y, "Balance", 9, bold: true, align: TextAlign.Right); pdf.Text(right - 4, y, inv.Balance.ToString("N2"), 9, bold: true, align: TextAlign.Right);
        y += 30;
        pdf.Text(left, y, "Thank you. This receipt confirms money received; the tax invoice is the invoice above.", 8);
        return pdf.ToBytes();
    }

    private static string Method(BillingPaymentMethod m) => m switch
    {
        BillingPaymentMethod.MPesa => "M-Pesa", BillingPaymentMethod.BankTransfer => "Bank transfer", _ => m.ToString(),
    };
}
