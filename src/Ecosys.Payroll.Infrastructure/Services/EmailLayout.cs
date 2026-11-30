using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>
/// How an email looks: Ecosys's letterhead (logo, colour, footer from the Document designer) on Ecosys's own and
/// security messages; the organisation's name and letterhead colour on messages it sends its people.
/// </summary>
public sealed record EmailLook(string Heading, string Colour, byte[]? Logo, string? Footer, string? SentVia)
{
    public const string DefaultColour = "#0B5D4F";

    /// <summary>The look for a message: by whom it is sent (Ecosys, or the organisation) and with what brand.</summary>
    public static async Task<EmailLook> ForAsync(PayrollDbContext db, PlatformSettingsService settings, Guid tenantId, string template, CancellationToken ct)
    {
        var brand = await db.PlatformBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == PlatformBrand.SingletonId, ct);
        var ecosysColour = Hex(brand?.BrandColour) ?? DefaultColour;
        var tenant = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => new { t.Name, t.Slug }).FirstOrDefaultAsync(ct);
        if (RoutingNotificationSender.PlatformOnly(template) || tenant is null || tenant.Slug == PlatformAdminProvisioner.PlatformSlug)
            return Ecosys(brand, settings.Current());
        var sender = await db.TenantEmailSettings.AsNoTracking().Where(s => s.TenantId == tenantId).Select(s => s.FromName).FirstOrDefaultAsync(ct);
        var mark = await OrganisationMark.FindAsync(db, tenantId, ct);
        // The logo travels inside every email, so a very large one is left out and the name shown instead.
        var logo = mark?.Logo is { Length: > 0 and <= MaxEmailLogoBytes } l ? l : null;
        return new EmailLook(sender ?? tenant.Name, Hex(mark?.Colour) ?? ecosysColour, logo, null, $"Sent by {sender ?? tenant.Name} through Ecosys Payroll.");
    }

    public const int MaxEmailLogoBytes = 512 * 1024;

    public static EmailLook Ecosys(PlatformBrand? brand, SaasOptions seller) =>
        new(seller.SellerName, Hex(brand?.BrandColour) ?? DefaultColour, brand?.Logo is { Length: > 0 } l ? l : null, brand?.FooterText, null);

    /// <summary>Only a well-formed #RRGGBB reaches the HTML.</summary>
    public static string? Hex(string? colour) => PdfColor.FromHex(colour) is null ? null : "#" + colour!.Trim().TrimStart('#').ToUpperInvariant();
}

/// <summary>
/// An organisation's logo and brand colour, from its letterhead: its oldest active company with a logo (an organisation
/// with several companies shows its main one), else the first letterhead with a colour. Used on its emails and in its
/// workspace.
/// </summary>
public sealed record OrganisationMark(byte[]? Logo, string? ContentType, string? Colour, Guid? LogoFileId)
{
    public static async Task<OrganisationMark?> FindAsync(PayrollDbContext db, Guid tenantId, CancellationToken ct)
    {
        var heads = await db.Letterheads.AsNoTracking().Where(l => l.TenantId == tenantId)
            .Join(db.LegalEntities.Where(e => e.IsActive), l => l.LegalEntityId, e => e.Id, (l, e) => new { l.LogoFileId, l.BrandColour, e.CreatedAt })
            .OrderBy(x => x.CreatedAt).ToListAsync(ct);
        if (heads.Count == 0) return null;
        var withLogo = heads.FirstOrDefault(h => h.LogoFileId != null);
        var colour = (withLogo?.BrandColour is { } c ? c : null) ?? heads.Select(h => h.BrandColour).FirstOrDefault(x => x != null);
        if (withLogo?.LogoFileId is not { } fileId) return new OrganisationMark(null, null, colour, null);
        var file = await db.StoredFiles.AsNoTracking().Where(f => f.Id == fileId && f.TenantId == tenantId).Select(f => new { f.Content, f.ContentType }).FirstOrDefaultAsync(ct);
        return new OrganisationMark(file?.Content, file?.ContentType, colour, file is null ? null : fileId);
    }
}

/// <summary>
/// Turns a plain-text message into a simple, widely supported HTML email (tables, inline styles, no scripts or remote
/// content). Text is escaped, paragraphs and line breaks kept, and web addresses become links. The plain text goes
/// alongside it unchanged.
/// </summary>
public static partial class EmailHtml
{
    /// <param name="logoSrc">"cid:…" for a sent email, a data: URI for a preview; null for none.</param>
    public static string Render(string subject, string body, EmailLook look, string? logoSrc)
    {
        var c = look.Colour;
        var html = new StringBuilder();
        html.Append("<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        html.Append("<title>").Append(E(subject)).Append("</title></head>");
        html.Append("<body style=\"margin:0;padding:0;background:#f4f6f9;font-family:'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#16202b;\">");
        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#f4f6f9;padding:24px 12px;\"><tr><td align=\"center\">");
        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:600px;background:#ffffff;border:1px solid #dde3ea;border-radius:8px;overflow:hidden;\">");
        html.Append($"<tr><td style=\"height:4px;background:{c};font-size:0;line-height:0;\">&nbsp;</td></tr>");
        html.Append("<tr><td style=\"padding:20px 28px 8px;\">");
        if (logoSrc is not null) html.Append($"<img src=\"{E(logoSrc)}\" alt=\"{E(look.Heading)}\" style=\"display:block;max-height:48px;max-width:200px;border:0;\">");
        else html.Append($"<div style=\"font-size:18px;font-weight:700;color:{c};\">{E(look.Heading)}</div>");
        html.Append("</td></tr><tr><td style=\"padding:8px 28px 24px;font-size:15px;line-height:1.55;\">");
        foreach (var para in Regex.Split(body.Replace("\r", "").Trim(), @"\n\s*\n"))
            html.Append("<p style=\"margin:0 0 14px;\">").Append(string.Join("<br>", para.Split('\n').Select(l => Links(E(l), c)))).Append("</p>");
        html.Append("</td></tr>");
        var foot = string.Join("<br>", new[] { look.Footer, look.SentVia }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => E(s!)));
        if (foot.Length > 0) html.Append($"<tr><td style=\"padding:14px 28px;border-top:1px solid #eef1f4;font-size:12px;color:#5b6b7c;line-height:1.5;\">{foot}</td></tr>");
        html.Append("</table></td></tr></table></body></html>");
        return html.ToString();
    }

    public static string DataUri(byte[] image) => $"data:{(image.Length > 0 && image[0] == 0x89 ? "image/png" : "image/jpeg")};base64,{Convert.ToBase64String(image)}";

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Web addresses (already escaped) as links in the brand colour.</summary>
    private static string Links(string escaped, string colour) =>
        UrlRx().Replace(escaped, m =>
        {
            var url = m.Value.TrimEnd('.', ',', ')', ';');
            var rest = m.Value[url.Length..];
            return $"<a href=\"{url}\" style=\"color:{colour};font-weight:600;overflow-wrap:anywhere;\">{url}</a>{rest}";
        });

    [GeneratedRegex(@"https?://[^\s<>""']+")]
    private static partial Regex UrlRx();
}
