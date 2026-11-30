using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>Ecosys's document design: its letterhead and each template's wording, saved or as shipped.</summary>
public sealed class PlatformDocumentService(PayrollDbContext db, SaasOptions seller)
{
    public async Task<PlatformBrand?> BrandRowAsync(CancellationToken ct) => await db.PlatformBrands.FirstOrDefaultAsync(b => b.Id == PlatformBrand.SingletonId, ct);

    /// <summary>The saved template, or the shipped one. Null for an unknown key.</summary>
    public async Task<DocumentTemplate?> TemplateAsync(string key, CancellationToken ct) =>
        await db.DocumentTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Key == key, ct) ?? DocumentTemplateDefaults.For(key);

    /// <summary>Every template: saved ones over the shipped ones.</summary>
    public async Task<List<DocumentTemplate>> TemplatesAsync(CancellationToken ct)
    {
        var saved = await db.DocumentTemplates.AsNoTracking().ToListAsync(ct);
        return [.. DocumentTemplateDefaults.All.Where(d => saved.All(s => s.Key != d.Key)).Concat(saved).OrderBy(t => t.Kind).ThenBy(t => t.Name)];
    }

    public async Task<DocumentLook> LookAsync(string key, CancellationToken ct, DocumentTemplate? template = null, PlatformBrand? brand = null)
    {
        brand ??= await BrandRowAsync(ct);
        template ??= await TemplateAsync(key, ct) ?? throw new Domain.Common.DomainException($"There is no document template '{key}'.", "VALIDATION");
        return Look(brand, template, seller);
    }

    public static DocumentLook Look(PlatformBrand? b, DocumentTemplate template, SaasOptions seller)
    {
        var showPin = (b?.ShowTaxPin ?? true) && !string.IsNullOrWhiteSpace(seller.SellerTaxPin);
        PdfImage? logo = null;
        if (b?.Logo is { Length: > 0 } bytes) try { logo = PdfImage.Load(bytes); } catch (NotSupportedException) { /* a bad image never stops a document */ }
        var brand = b is null ? Brand.Plain with { ShowRegistration = showPin }
            : new Brand(LetterheadLayout.Standard, logo, null, PdfColor.FromHex(b.BrandColour), b.Tagline, b.Website, b.PostalAddress, b.FooterText, showPin);
        return new DocumentLook(brand, DocumentLook.SellerOf(seller, b?.Phone, showPin), template);
    }

    /// <summary>Merge values for a quotation.</summary>
    public Dictionary<string, string?> QuotationValues(Quotation q, Lead lead, string? sender) => new()
    {
        ["company"] = lead.Company, ["contact"] = q.CustomerName ?? lead.ContactName ?? "Sir or Madam", ["contact_first_name"] = FirstName(q.CustomerName ?? lead.ContactName),
        ["number"] = q.Revision > 0 ? $"{q.Number} (rev. {q.Revision})" : q.Number, ["date"] = q.IssuedOn.ToString("d MMMM yyyy"), ["valid_until"] = q.ValidUntil.ToString("d MMMM yyyy"),
        ["total"] = $"{q.Currency} {q.Total:N2}", ["currency"] = q.Currency, ["plan"] = q.PlanCode, ["seller"] = seller.SellerName, ["support_email"] = seller.SupportEmail, ["sender"] = sender,
    };

    /// <summary>Merge values for a letter.</summary>
    public Dictionary<string, string?> LetterValues(string company, string? contact, string number, DateOnly date, string? sender) => new()
    {
        ["company"] = company, ["contact"] = contact ?? "Sir or Madam", ["contact_first_name"] = FirstName(contact), ["number"] = number, ["date"] = date.ToString("d MMMM yyyy"),
        ["seller"] = seller.SellerName, ["support_email"] = seller.SupportEmail, ["sender"] = sender, ["currency"] = "KES",
    };

    private static string FirstName(string? name) => string.IsNullOrWhiteSpace(name) ? "there" : name.Trim().Split(' ')[0];
}
