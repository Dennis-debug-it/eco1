using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Services.Saas;

namespace Ecosys.Payroll.Infrastructure.Documents;

/// <summary>Quotation PDF for a lead, in the same layout as the subscription invoice.</summary>
public static class QuotationRenderer
{
    public static byte[] Render(Quotation q, Lead lead, SaasOptions seller)
    {
        var pdf = new PdfWriter();
        float left = 50, right = pdf.Width - 50, y = 60;
        pdf.Text(left, y, seller.SellerName, 16, bold: true);
        pdf.Text(right, y, "QUOTATION", 14, bold: true, align: TextAlign.Right);
        y += 16;
        if (!string.IsNullOrWhiteSpace(seller.SellerAddress)) { pdf.Text(left, y, seller.SellerAddress, 9); y += 12; }
        if (!string.IsNullOrWhiteSpace(seller.SellerTaxPin)) { pdf.Text(left, y, $"KRA PIN: {seller.SellerTaxPin}", 9); y += 12; }
        if (!string.IsNullOrWhiteSpace(seller.SupportEmail)) pdf.Text(left, y, seller.SupportEmail, 9);

        y = 110;
        pdf.Text(left, y, "Prepared for", 9, bold: true);
        pdf.Text(330, y, "Quotation", 9, bold: true); pdf.Text(right, y, q.Revision > 0 ? $"{q.Number} (rev. {q.Revision})" : q.Number, 9, align: TextAlign.Right);
        y += 13;
        pdf.Text(left, y, lead.Company, 10, maxWidth: 260);
        pdf.Text(330, y, "Date", 9); pdf.Text(right, y, q.IssuedOn.ToString("d MMM yyyy"), 9, align: TextAlign.Right);
        y += 13;
        if (!string.IsNullOrWhiteSpace(q.CustomerName ?? lead.ContactName)) pdf.Text(left, y, $"Attn: {q.CustomerName ?? lead.ContactName}", 9, maxWidth: 260);
        pdf.Text(330, y, "Valid until", 9); pdf.Text(right, y, q.ValidUntil.ToString("d MMM yyyy"), 9, align: TextAlign.Right);
        y += 13;
        if (lead.Employees is > 0) { pdf.Text(330, y, "Employees", 9); pdf.Text(right, y, lead.Employees.Value.ToString("#,0"), 9, align: TextAlign.Right); }

        y = 190;
        pdf.Rect(left, y - 11, right - left, 16, 0.92f);
        pdf.Text(left + 4, y, "Description", 9, bold: true);
        pdf.Text(380, y, "Qty", 9, bold: true, align: TextAlign.Right);
        pdf.Text(460, y, "Unit price", 9, bold: true, align: TextAlign.Right);
        pdf.Text(right - 4, y, $"Amount ({q.Currency})", 9, bold: true, align: TextAlign.Right);
        y += 20;
        foreach (var l in q.Lines)
        {
            pdf.Text(left + 4, y, l.Description, 9, maxWidth: 290);
            pdf.Text(380, y, l.Quantity.ToString("#,0.##"), 9, align: TextAlign.Right);
            pdf.Text(460, y, l.UnitPrice.ToString("N2"), 9, align: TextAlign.Right);
            pdf.Text(right - 4, y, l.Amount.ToString("N2"), 9, align: TextAlign.Right);
            y += 16;
        }
        pdf.Line(left, y - 6, right, y - 6);
        y += 8;
        void Total(string label, decimal v, bool bold = false) { pdf.Text(460, y, label, 9, bold, TextAlign.Right); pdf.Text(right - 4, y, v.ToString("N2"), 9, bold, TextAlign.Right); y += 14; }
        Total("Subtotal", q.Subtotal);
        Total($"VAT {q.VatRate * 100:0.##}%", q.Vat);
        Total("Total", q.Total, bold: true);

        y += 20;
        if (!string.IsNullOrWhiteSpace(q.Notes))
        {
            pdf.Text(left, y, "Notes", 9, bold: true); y += 13;
            foreach (var para in q.Notes.Split('\n'))
                foreach (var line in Wrap(para, 95)) { pdf.Text(left, y, line, 9); y += 12; }
            y += 8;
        }
        pdf.Text(left, y, "Terms", 9, bold: true); y += 13;
        var terms = $"Prices are in {q.Currency} and exclude VAT unless shown. This quotation is valid until {q.ValidUntil:d MMMM yyyy}. "
                    + "Payroll, statutory returns, leave and employee self-service are included in every plan. Subscriptions are invoiced from the date the account is activated.";
        foreach (var line in Wrap(terms, 95)) { pdf.Text(left, y, line, 9); y += 12; }
        return pdf.ToBytes();
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length + word.Length + 1 > width) { yield return line; line = word; }
            else line = line.Length == 0 ? word : line + " " + word;
        }
        if (line.Length > 0) yield return line;
    }
}
