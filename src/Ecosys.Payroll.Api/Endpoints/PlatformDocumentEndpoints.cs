using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Documents;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record BrandBody(string? BrandColour, string? Tagline, string? Website, string? Phone, string? PostalAddress, string? FooterText, bool ShowTaxPin = true);
public sealed record TemplateBody(string Name, string Title, string? Opening, string? Closing, string? SignatoryName, string? SignatoryTitle, string? EmailSubject, string? EmailBody, bool IsActive = true);
public sealed record NewTemplateBody(string Name);
/// <summary>Renders a sample with unsaved changes: either may be null to use what is saved.</summary>
public sealed record PreviewBody(string Key, TemplateBody? Template, BrandBody? Brand);
public sealed record NewLetterBody(string TemplateKey, Guid? LeadId, Guid? OrganisationId, string? RecipientCompany, string? RecipientName, string? RecipientEmail);
public sealed record LetterBody(string RecipientCompany, string? RecipientName, string? RecipientEmail, string Title, string Body, string? Closing, string? SignatoryName, string? SignatoryTitle,
    string? EmailSubject, string? EmailBody, DateOnly? LetterDate);

/// <summary>
/// The document designer (Ecosys's letterhead and the wording of quotations, invoices, receipts and letters; needs
/// <see cref="PlatformPermissions.ConfigManage"/>) and company letters to leads and customers (<see cref="PlatformPermissions.CrmManage"/>).
/// </summary>
public static partial class PlatformEndpoints
{
    private const int MaxLogoBytes = 1024 * 1024;

    private static void MapDocuments(this RouteGroupBuilder g)
    {
        var d = g.MapGroup("/documents");

        d.MapGet("/design", async (PlatformDocumentService docs, PayrollDbContext db, CancellationToken ct) =>
        {
            var b = await docs.BrandRowAsync(ct);
            var savedKeys = await db.DocumentTemplates.Select(t => t.Key).ToListAsync(ct);
            return Results.Ok(new
            {
                brand = new { b?.BrandColour, b?.Tagline, b?.Website, b?.Phone, b?.PostalAddress, b?.FooterText, showTaxPin = b?.ShowTaxPin ?? true, hasLogo = b?.Logo is { Length: > 0 } },
                templates = (await docs.TemplatesAsync(ct)).Select(t => TemplateView(t, savedKeys.Contains(t.Key))),
                fields = DocumentMerge.Fields.Select(f => new { field = $"{{{f.Key}}}", description = f.Value }),
            });
        }).Need(PlatformPermissions.ConfigManage);

        d.MapPut("/brand", async (BrandBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var colour = Clean(b.BrandColour);
            if (colour is not null && PdfColor.FromHex(colour) is null) throw new DomainException("The brand colour should look like #0B5D4F.", "VALIDATION");
            if (b.FooterText is { Length: > 200 }) throw new DomainException("Keep the footer under 200 characters.", "VALIDATION");
            var row = await BrandRowAsync(db, ct);
            row.BrandColour = colour; row.Tagline = Clean(b.Tagline); row.Website = Clean(b.Website); row.Phone = Clean(b.Phone); row.PostalAddress = Clean(b.PostalAddress);
            row.FooterText = Clean(b.FooterText); row.ShowTaxPin = b.ShowTaxPin; row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.documents.brand", new { row.BrandColour, row.Tagline, row.Website, row.Phone, row.PostalAddress, row.FooterText, row.ShowTaxPin }, nameof(PlatformBrand), row.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        d.MapPost("/brand/logo", async (HttpRequest http, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var form = await http.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? throw new DomainException("Choose an image.", "VALIDATION");
            if (file.Length > MaxLogoBytes) throw new DomainException("Use a logo under 1 MB.", "VALIDATION");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            try { PdfImage.Load(bytes); } catch (NotSupportedException ex) { throw new DomainException(ex.Message, "VALIDATION"); }
            var row = await BrandRowAsync(db, ct);
            row.Logo = bytes; row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.documents.logo", new { bytes = bytes.Length }, nameof(PlatformBrand), row.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { bytes = bytes.Length });
        }).Need(PlatformPermissions.ConfigManage).DisableAntiforgery();

        d.MapDelete("/brand/logo", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var row = await BrandRowAsync(db, ct);
            row.Logo = null;
            OperatorAudit(db, ctx, "platform.documents.logo.removed", new { }, nameof(PlatformBrand), row.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        d.MapGet("/brand/logo", async (PlatformDocumentService docs, CancellationToken ct) =>
            await docs.BrandRowAsync(ct) is { Logo: { Length: > 0 } logo }
                ? Results.File(logo, logo[0] == 0x89 ? "image/png" : "image/jpeg")
                : Results.NotFound()).Need(PlatformPermissions.ConfigManage, PlatformPermissions.CrmManage);

        d.MapPost("/templates", async (NewTemplateBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var name = Clean(b.Name) ?? throw new DomainException("Name the template.", "VALIDATION");
            var key = $"letter-{Guid.NewGuid():N}"[..15];
            var t = new DocumentTemplate { Key = key, Kind = DocumentKind.Letter, Name = name, Title = name, Opening = "Dear {contact},\n\n", Closing = "Yours sincerely,", EmailSubject = name + ", {company}", EmailBody = "Hello {contact_first_name},\n\nPlease find our letter attached.\n\n{sender}\n{seller}" };
            db.DocumentTemplates.Add(t);
            OperatorAudit(db, ctx, "platform.documents.template.created", new { key, name }, nameof(DocumentTemplate), t.Id);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/platform/documents/templates/{key}", TemplateView(t, true));
        }).Need(PlatformPermissions.ConfigManage);

        d.MapPut("/templates/{key}", async (string key, TemplateBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var shipped = DocumentTemplateDefaults.For(key);
            var t = await db.DocumentTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (t is null)
            {
                if (shipped is null) throw new NotFoundException("Template", Guid.Empty);
                t = new DocumentTemplate { Key = key, Kind = shipped.Kind, Name = shipped.Name, Title = shipped.Title, IsSystem = shipped.IsSystem };
                db.DocumentTemplates.Add(t);
            }
            ApplyTemplate(t, b);
            if (t.IsSystem && !t.IsActive) throw new DomainException("Quotation, invoice and receipt templates are always in use.", "VALIDATION");
            t.UpdatedAt = DateTimeOffset.UtcNow; t.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.documents.template.updated", new { key, t.Name, t.IsActive }, nameof(DocumentTemplate), t.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(TemplateView(t, true));
        }).Need(PlatformPermissions.ConfigManage);

        // Back to the shipped wording (shipped templates) or removed (letters added here). Letters already written keep their text.
        d.MapDelete("/templates/{key}", async (string key, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var t = await db.DocumentTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (t is null) return Results.NoContent();
            t.IsDeleted = true; t.DeletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, DocumentTemplateDefaults.For(key) is null ? "platform.documents.template.deleted" : "platform.documents.template.reset", new { key, t.Name }, nameof(DocumentTemplate), t.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        // A sample document with unsaved changes, so the designer shows the result as it is edited.
        d.MapPost("/preview", async (PreviewBody b, ITenantContext ctx, PlatformDocumentService docs, SaasOptions seller, CancellationToken ct) =>
        {
            var saved = await docs.TemplateAsync(b.Key, ct) ?? throw new NotFoundException("Template", Guid.Empty);
            var template = saved;
            if (b.Template is { } tb) { template = new DocumentTemplate { Key = saved.Key, Kind = saved.Kind, Name = "", Title = "", IsSystem = saved.IsSystem }; ApplyTemplate(template, tb); }
            var brandRow = await docs.BrandRowAsync(ct);
            if (b.Brand is { } bb)
                brandRow = new PlatformBrand
                {
                    Logo = brandRow?.Logo, BrandColour = Clean(bb.BrandColour), Tagline = Clean(bb.Tagline), Website = Clean(bb.Website), Phone = Clean(bb.Phone),
                    PostalAddress = Clean(bb.PostalAddress), FooterText = Clean(bb.FooterText), ShowTaxPin = bb.ShowTaxPin,
                };
            var look = PlatformDocumentService.Look(brandRow, template, seller);
            return Results.File(Sample(look, docs, seller, ctx.UserName), "application/pdf", $"preview-{b.Key}.pdf");
        }).Need(PlatformPermissions.ConfigManage);

        // ---- Company letters ------------------------------------------------------------

        d.MapGet("/letter-templates", async (PlatformDocumentService docs, CancellationToken ct) =>
            Results.Ok((await docs.TemplatesAsync(ct)).Where(t => t.Kind == DocumentKind.Letter && t.IsActive).Select(t => new { t.Key, t.Name })))
            .Need(PlatformPermissions.CrmManage);

        d.MapGet("/letters", async (Guid? leadId, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.CompanyLetters.AsQueryable();
            if (leadId is { } l) q = q.Where(x => x.LeadId == l);
            var rows = await q.OrderByDescending(x => x.CreatedAt).Take(500).ToListAsync(ct);
            return Results.Ok(rows.Select(LetterView));
        }).Need(PlatformPermissions.CrmManage);

        d.MapGet("/letters/{id:guid}", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
            Results.Ok(LetterView(await db.CompanyLetters.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Letter", id)))).Need(PlatformPermissions.CrmManage);

        d.MapPost("/letters", async (NewLetterBody b, ITenantContext ctx, PayrollDbContext db, PlatformDocumentService docs, CancellationToken ct) =>
        {
            var t = await docs.TemplateAsync(b.TemplateKey ?? "", ct);
            if (t is not { Kind: DocumentKind.Letter, IsActive: true }) throw new DomainException("Choose a letter template.", "VALIDATION");
            string company; string? name = Clean(b.RecipientName), email = Clean(b.RecipientEmail);
            if (b.LeadId is { } leadId)
            {
                var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct) ?? throw new NotFoundException("Lead", leadId);
                company = lead.Company; name ??= lead.ContactName; email ??= lead.Email;
            }
            else if (b.OrganisationId is { } orgId)
            {
                var org = await db.Tenants.FirstOrDefaultAsync(x => x.Id == orgId && x.Slug != PlatformAdminProvisioner.PlatformSlug, ct) ?? throw new NotFoundException("Organisation", orgId);
                company = org.Name;
                if (name is null || email is null)
                {
                    var admin = (await db.Users.Where(u => u.TenantId == orgId && u.IsActive).Select(u => new { u.DisplayName, u.Email, u.Roles }).ToListAsync(ct))
                        .FirstOrDefault(u => u.Roles.Contains(Roles.TenantAdministrator));
                    name ??= admin?.DisplayName; email ??= admin?.Email;
                }
            }
            else company = Clean(b.RecipientCompany) ?? throw new DomainException("Who is the letter to?", "VALIDATION");

            var number = await db.NextLetterNumberAsync(ct);
            var today = BusinessClock.Today();
            var values = docs.LetterValues(company, name, number, today, ctx.UserName);
            var letter = new CompanyLetter
            {
                Number = number, TemplateKey = t.Key, LeadId = b.LeadId, OrganisationId = b.OrganisationId, RecipientCompany = company, RecipientName = name, RecipientEmail = email,
                Title = DocumentMerge.Apply(t.Title, values), Body = DocumentMerge.Apply(t.Opening, values), Closing = DocumentMerge.Apply(t.Closing, values),
                SignatoryName = t.SignatoryName ?? ctx.UserName, SignatoryTitle = t.SignatoryTitle, EmailSubject = DocumentMerge.Apply(t.EmailSubject, values),
                EmailBody = DocumentMerge.Apply(t.EmailBody, values), LetterDate = today, Status = CompanyLetterStatus.Draft, CreatedBy = ctx.UserId,
            };
            db.CompanyLetters.Add(letter);
            OperatorAudit(db, ctx, "platform.documents.letter.created", new { number, template = t.Key, company }, nameof(CompanyLetter), letter.Id);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/platform/documents/letters/{letter.Id}", LetterView(letter));
        }).Need(PlatformPermissions.CrmManage);

        d.MapPut("/letters/{id:guid}", async (Guid id, LetterBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var l = await db.CompanyLetters.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Letter", id);
            l.EnsureDraft();
            var email = Clean(b.RecipientEmail);
            if (email is not null && (!email.Contains('@') || !MimeKit.MailboxAddress.TryParse(email, out _))) throw new DomainException("The email address isn't valid.", "VALIDATION");
            l.RecipientCompany = Clean(b.RecipientCompany) ?? throw new DomainException("Who is the letter to?", "VALIDATION");
            l.RecipientName = Clean(b.RecipientName); l.RecipientEmail = email;
            l.Title = Clean(b.Title) ?? throw new DomainException("Give the letter a title.", "VALIDATION");
            l.Body = Clean(b.Body) ?? throw new DomainException("Write the letter.", "VALIDATION");
            if (l.Body.Length > 20_000) throw new DomainException("Keep the letter under 20,000 characters.", "VALIDATION");
            l.Closing = Clean(b.Closing); l.SignatoryName = Clean(b.SignatoryName); l.SignatoryTitle = Clean(b.SignatoryTitle);
            l.EmailSubject = Clean(b.EmailSubject); l.EmailBody = Clean(b.EmailBody); l.LetterDate = b.LetterDate ?? l.LetterDate;
            l.UpdatedAt = DateTimeOffset.UtcNow; l.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.documents.letter.updated", new { l.Number }, nameof(CompanyLetter), l.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(LetterView(l));
        }).Need(PlatformPermissions.CrmManage);

        d.MapGet("/letters/{id:guid}/pdf", async (Guid id, PayrollDbContext db, PlatformDocumentService docs, CancellationToken ct) =>
        {
            var l = await db.CompanyLetters.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Letter", id);
            return Results.File(LetterRenderer.Render(l, await LetterLookAsync(docs, l, ct)), "application/pdf", $"{l.Number}.pdf");
        }).Need(PlatformPermissions.CrmManage);

        d.MapPost("/letters/{id:guid}/send", async (Guid id, ITenantContext ctx, PayrollDbContext db, PlatformDocumentService docs, CrmMailer mailer, CancellationToken ct) =>
        {
            var l = await db.CompanyLetters.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Letter", id);
            l.EnsureDraft();
            mailer.SendLetter(l, await LetterLookAsync(docs, l, ct), ctx.RequireTenant(), await mailer.SenderEmailAsync(ct));
            l.Status = CompanyLetterStatus.Sent; l.SentAt = DateTimeOffset.UtcNow; l.SentBy = ctx.UserName;
            if (l.LeadId is { } leadId && await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct) is { } lead)
            {
                lead.LastActivityAt = DateTimeOffset.UtcNow;
                db.LeadActivities.Add(new LeadActivity { LeadId = leadId, Kind = LeadActivityKind.Email, Summary = $"Letter {l.Number} sent to {l.RecipientEmail}: {l.Title}", ByName = ctx.UserName });
            }
            OperatorAudit(db, ctx, "platform.documents.letter.sent", new { l.Number, to = FieldEncryptor.Mask(l.RecipientEmail) }, nameof(CompanyLetter), l.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(LetterView(l));
        }).Need(PlatformPermissions.CrmManage);

        d.MapDelete("/letters/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var l = await db.CompanyLetters.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Letter", id);
            l.EnsureDraft();
            l.IsDeleted = true; l.DeletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, "platform.documents.letter.deleted", new { l.Number }, nameof(CompanyLetter), l.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.CrmManage);
    }

    /// <summary>A letter keeps its own words; only the letterhead (and the template's signature fallbacks) come from the design.</summary>
    private static async Task<DocumentLook> LetterLookAsync(PlatformDocumentService docs, CompanyLetter l, CancellationToken ct) =>
        await docs.LookAsync(l.TemplateKey, ct, await docs.TemplateAsync(l.TemplateKey, ct) ?? new DocumentTemplate { Key = l.TemplateKey, Kind = DocumentKind.Letter, Name = l.Title, Title = l.Title });

    private static async Task<PlatformBrand> BrandRowAsync(PayrollDbContext db, CancellationToken ct)
    {
        var row = await db.PlatformBrands.FirstOrDefaultAsync(b => b.Id == PlatformBrand.SingletonId, ct);
        if (row is null) { row = new PlatformBrand { Id = PlatformBrand.SingletonId }; db.PlatformBrands.Add(row); }
        return row;
    }

    private static void ApplyTemplate(DocumentTemplate t, TemplateBody b)
    {
        t.Name = Clean(b.Name) ?? throw new DomainException("Name the template.", "VALIDATION");
        t.Title = Clean(b.Title) ?? throw new DomainException("Give the document a heading.", "VALIDATION");
        foreach (var (label, text, max) in new[] { ("opening", b.Opening, 20_000), ("closing", b.Closing, 5_000), ("email", b.EmailBody, 5_000) })
            if (text is { } s && s.Length > max) throw new DomainException($"The {label} text is too long.", "VALIDATION");
        t.Opening = Clean(b.Opening); t.Closing = Clean(b.Closing); t.SignatoryName = Clean(b.SignatoryName); t.SignatoryTitle = Clean(b.SignatoryTitle);
        t.EmailSubject = Clean(b.EmailSubject); t.EmailBody = Clean(b.EmailBody); t.IsActive = b.IsActive;
    }

    /// <summary>The template drawn with sample content.</summary>
    private static byte[] Sample(DocumentLook look, PlatformDocumentService docs, SaasOptions seller, string? sender)
    {
        var today = BusinessClock.Today();
        var lead = new Lead { Company = "Sample Holdings Ltd", ContactName = "Amina Wanjiru", Employees = 120 };
        switch (look.Template.Kind)
        {
            case DocumentKind.Quotation:
                var q = new Quotation
                {
                    Number = "Q-000000", IssuedOn = today, ValidUntil = today.AddDays(30), CustomerName = lead.ContactName, PlanCode = "growth",
                    Lines = [new() { Description = "Growth plan, per month (includes 25 employees)", Quantity = 1, UnitPrice = 7_500 }, new() { Description = "Additional employees, per month", Quantity = 95, UnitPrice = 200 }],
                };
                QuotationCalculator.Price(q, 0.16m);
                return QuotationRenderer.Render(q, lead, look, docs.QuotationValues(q, lead, sender));
            case DocumentKind.Invoice:
                var inv = SampleInvoice(today);
                return InvoiceRenderer.Render(inv, lead.Company, seller, look);
            case DocumentKind.Receipt:
                var paid = SampleInvoice(today);
                paid.AmountPaid = paid.Total; paid.Status = Domain.Billing.InvoiceStatus.Paid;
                return ReceiptRenderer.Render(new Domain.Billing.SubscriptionPayment { Amount = paid.Total, Method = Domain.Billing.BillingPaymentMethod.MPesa, Reference = "SFX1234ABC", ReceivedAt = DateTimeOffset.UtcNow }, paid, lead.Company, seller, look);
            default:
                var values = docs.LetterValues(lead.Company, lead.ContactName, "L-000000", today, sender);
                var t = look.Template;
                return LetterRenderer.Render(new CompanyLetter
                {
                    Number = "L-000000", TemplateKey = t.Key, RecipientCompany = lead.Company, RecipientName = lead.ContactName, Title = DocumentMerge.Apply(t.Title, values),
                    Body = DocumentMerge.Apply(t.Opening, values), Closing = DocumentMerge.Apply(t.Closing, values), SignatoryName = t.SignatoryName ?? sender, SignatoryTitle = t.SignatoryTitle, LetterDate = today,
                }, look);
        }
    }

    private static Domain.Billing.SubscriptionInvoice SampleInvoice(DateOnly today) => new()
    {
        Number = "INV-000000", PlanCode = "growth", PlanName = "Growth", IssuedOn = today, DueOn = today.AddDays(14), PeriodStart = new DateOnly(today.Year, today.Month, 1), PeriodEnd = new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1),
        BillableEmployees = 120, Currency = "KES", Lines = [new() { Description = "Growth plan (includes 25 employees)", Quantity = 1, UnitPrice = 7_500, Amount = 7_500 }, new() { Description = "Additional employees (120 on the books)", Quantity = 95, UnitPrice = 200, Amount = 19_000 }],
        Subtotal = 26_500, VatRate = 0.16m, Vat = 4_240, Total = 30_740,
    };

    private static object TemplateView(DocumentTemplate t, bool saved) => new
    {
        t.Key, kind = t.Kind.ToString(), t.Name, t.Title, t.Opening, t.Closing, t.SignatoryName, t.SignatoryTitle, t.EmailSubject, t.EmailBody, t.IsSystem, t.IsActive,
        customised = saved,
    };

    private static object LetterView(CompanyLetter l) => new
    {
        l.Id, l.Number, l.TemplateKey, l.LeadId, l.OrganisationId, l.RecipientCompany, l.RecipientName, l.RecipientEmail, l.Title, l.Body, l.Closing, l.SignatoryName, l.SignatoryTitle,
        l.EmailSubject, l.EmailBody, status = l.Status.ToString(), l.LetterDate, l.SentAt, l.SentBy, l.CreatedAt,
    };
}
