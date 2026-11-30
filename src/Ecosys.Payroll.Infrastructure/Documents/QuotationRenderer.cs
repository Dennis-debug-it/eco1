using Ecosys.Payroll.Domain.Organisation;

namespace Ecosys.Payroll.Infrastructure.Documents;

/// <summary>Quotation PDF for a lead, in Ecosys's document design.</summary>
public static class QuotationRenderer
{
    public static byte[] Render(Quotation q, Lead lead, DocumentLook look, IReadOnlyDictionary<string, string?> merge)
    {
        var pdf = new PdfWriter();
        const float left = DocumentLook.Left, right = DocumentLook.Right;
        var y = look.Header(pdf);
        var top = y;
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
        y = Math.Max(y, top + 39) + 20;

        y = look.Paragraphs(pdf, DocumentMerge.Apply(look.Template.Opening, merge), y);
        y += 10;
        look.Band(pdf, y);
        pdf.Text(left + 4, y, "Description", 9, bold: true);
        pdf.Text(380, y, "Qty", 9, bold: true, align: TextAlign.Right);
        pdf.Text(460, y, "Unit price", 9, bold: true, align: TextAlign.Right);
        pdf.Text(right - 4, y, $"Amount ({q.Currency})", 9, bold: true, align: TextAlign.Right);
        y += 20;
        foreach (var l in q.Lines)
        {
            if (y > DocumentLook.Bottom) { look.Footer(pdf); pdf.NewPage(); y = 60; }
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
        y += 16;
        if (!string.IsNullOrWhiteSpace(q.Notes)) { pdf.Text(left, y, "Notes", 9, bold: true); y += 13; y = look.Paragraphs(pdf, q.Notes, y, 9); }
        if (!string.IsNullOrWhiteSpace(look.Template.Closing)) { pdf.Text(left, y, "Terms", 9, bold: true); y += 13; y = look.Paragraphs(pdf, DocumentMerge.Apply(look.Template.Closing, merge), y, 9); }
        look.Signature(pdf, y);
        look.Footer(pdf);
        return pdf.ToBytes();
    }
}
