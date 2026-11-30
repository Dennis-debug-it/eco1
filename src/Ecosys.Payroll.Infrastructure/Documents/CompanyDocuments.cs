using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Services.Saas;

namespace Ecosys.Payroll.Infrastructure.Documents;

/// <summary>
/// How Ecosys's own documents look: its letterhead (<see cref="Brand"/>, drawn for the seller as a company) and the
/// template's wording. <see cref="Plain"/> is the look before anything is designed.
/// </summary>
public sealed record DocumentLook(Brand Brand, LegalEntity Seller, DocumentTemplate Template)
{
    public const float Left = Brand.Margin, Right = PdfWriter.A4Width - Brand.Margin, Bottom = PdfWriter.A4Height - 80;

    public static DocumentLook Plain(SaasOptions seller, string templateKey) =>
        new(Brand.Plain, SellerOf(seller, null, true), DocumentTemplateDefaults.For(templateKey) ?? throw new ArgumentException($"No template {templateKey}."));

    public static LegalEntity SellerOf(SaasOptions s, string? phone, bool showPin) => new()
    {
        Name = s.SellerName, RegistrationNumber = "", TaxPin = showPin ? s.SellerTaxPin ?? "" : "", Address = s.SellerAddress, Email = s.SupportEmail, Phone = phone,
    };

    public PdfColor? Accent => Brand.TextColour;

    /// <summary>Letterhead and the document's title; returns the y to continue from.</summary>
    public float Header(PdfWriter pdf, string? title = null)
    {
        var y = Brand.Draw(pdf, Seller, Left, Right);
        var t = title ?? Template.Title;
        if (!string.IsNullOrWhiteSpace(t)) { pdf.Text(Left, y, t, 15, bold: true, color: Accent); y += 22; }
        return y;
    }

    /// <summary>Wrapped paragraphs (blank lines kept), starting a new page when one fills. Returns the y below.</summary>
    public float Paragraphs(PdfWriter pdf, string? text, float y, float size = 9.5f, float width = Right - Left)
    {
        if (string.IsNullOrWhiteSpace(text)) return y;
        var lead = size * 1.4f;
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            if (para.Trim().Length == 0) { y += lead * 0.6f; continue; }
            foreach (var line in Wrap(para.Trim(), size, width))
            {
                if (y > Bottom) { Brand.DrawFooter(pdf, Left, Right); pdf.NewPage(); y = 60; }
                pdf.Text(Left, y, line, size); y += lead;
            }
        }
        return y + lead * 0.4f;
    }

    /// <summary>Space for a signature, then the signatory's name and title.</summary>
    public float Signature(PdfWriter pdf, float y, string? name = null, string? title = null)
    {
        name ??= Template.SignatoryName; title ??= Template.SignatoryTitle;
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(title)) return y;
        if (y > Bottom - 60) { Brand.DrawFooter(pdf, Left, Right); pdf.NewPage(); y = 60; }
        y += 34;
        pdf.Line(Left, y - 12, Left + 160, y - 12, 0.5f, 0.5f);
        if (!string.IsNullOrWhiteSpace(name)) { pdf.Text(Left, y, name, 9.5f, bold: true); y += 12; }
        if (!string.IsNullOrWhiteSpace(title)) { pdf.Text(Left, y, title, 9); y += 12; }
        pdf.Text(Left, y, Seller.Name, 9); return y + 14;
    }

    public void Footer(PdfWriter pdf) => Brand.DrawFooter(pdf, Left, Right);

    /// <summary>Table header band in the brand colour (light), or grey.</summary>
    public void Band(PdfWriter pdf, float y, float height = 16)
    {
        if (Brand.Colour is { } c) pdf.Rect(Left, y - 11, Right - Left, height, c.Tint(0.85f)); else pdf.Rect(Left, y - 11, Right - Left, height, 0.92f);
    }

    public static IEnumerable<string> Wrap(string text, float size, float width, bool bold = false)
    {
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && PdfWriter.Measure(next, size, bold) > width) { yield return line; line = word; }
            else line = next;
        }
        if (line.Length > 0) yield return line;
    }
}

/// <summary>A letter from Ecosys: letterhead, date, addressee, title, body, sign-off and signature.</summary>
public static class LetterRenderer
{
    public static byte[] Render(CompanyLetter l, DocumentLook look)
    {
        var pdf = new PdfWriter();
        var y = look.Brand.Draw(pdf, look.Seller, DocumentLook.Left, DocumentLook.Right);
        pdf.Text(DocumentLook.Right, y, l.LetterDate.ToString("d MMMM yyyy"), 9.5f, align: TextAlign.Right);
        pdf.Text(DocumentLook.Left, y, $"Ref: {l.Number}", 8.5f);
        y += 22;
        if (!string.IsNullOrWhiteSpace(l.RecipientName)) { pdf.Text(DocumentLook.Left, y, l.RecipientName, 9.5f, bold: true); y += 13; }
        pdf.Text(DocumentLook.Left, y, l.RecipientCompany, 9.5f); y += 26;
        pdf.Text(DocumentLook.Left, y, l.Title, 12.5f, bold: true, color: look.Accent); y += 22;
        y = look.Paragraphs(pdf, l.Body, y, 10);
        y = look.Paragraphs(pdf, l.Closing, y + 4, 10);
        look.Signature(pdf, y, l.SignatoryName, l.SignatoryTitle);
        look.Footer(pdf);
        return pdf.ToBytes();
    }
}
