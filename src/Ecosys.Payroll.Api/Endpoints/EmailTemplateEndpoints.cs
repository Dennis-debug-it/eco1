using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record EmailWordingBody(string Subject, string Body);
/// <summary>Unsaved wording to preview or test; null uses the wording in force.</summary>
public sealed record EmailWordingDraft(string? Subject, string? Body, string? To = null);

/// <summary>Previews and test sends shared by Ecosys's and organisations' template editors.</summary>
public static class EmailTemplateTools
{
    public static object Field(EmailField f) => new { f.Name, f.Description, f.Sample };

    /// <summary>The message as a recipient would see it, filled with sample values. A wording that can't be saved still previews, with the reason.</summary>
    public static object Preview(EmailTemplateDefinition t, string subject, string body, EmailLook look)
    {
        var values = EmailTemplateCatalog.Samples(t);
        var s = DocumentMerge.Apply(subject, values).Replace('\n', ' ').Trim();
        var b = DocumentMerge.Apply(body, values).Trim();
        return new { subject = s, text = b, html = EmailHtml.Render(s, b, look, look.Logo is { } logo ? EmailHtml.DataUri(logo) : null), problem = EmailTemplateCatalog.Problem(t, subject, body) };
    }

    /// <summary>Sends the sample straight away, through the same route the real message would take.</summary>
    public static async Task<string?> TestAsync(EmailTemplateDefinition t, string subject, string body, string to, Guid tenantId, string? userName, INotificationSender sender, CancellationToken ct)
    {
        if (EmailTemplateCatalog.Problem(t, subject, body) is { } problem) throw new DomainException(problem, "VALIDATION");
        if (!to.Contains('@') || !MimeKit.MailboxAddress.TryParse(to, out _)) throw new DomainException("Enter the address to send the test to.", "VALIDATION");
        var values = EmailTemplateCatalog.Samples(t);
        var m = new NotificationMessage
        {
            TenantId = tenantId, Channel = NotificationChannel.Email, Recipient = to, RecipientName = userName, Template = t.Outbox,
            Subject = "[Test] " + DocumentMerge.Apply(subject, values).Replace('\n', ' ').Trim(), Body = DocumentMerge.Apply(body, values).Trim(),
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SmtpEmailSender.Timeout + TimeSpan.FromSeconds(5));
        try { await sender.SendAsync(m, timeout.Token); return null; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return ex is OperationCanceledException ? "The mail server didn't answer in time." : ex.Message; }
    }

    public static string Clean(string s) => s.Replace("\r\n", "\n").Trim();
}

/// <summary>
/// The operator console's email templates: the wording of every system message (<see cref="EmailTemplateCatalog"/>).
/// Needs <see cref="PlatformPermissions.ConfigManage"/>. Required parts (a reset's link, a code) can't be removed.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapEmailTemplates(this RouteGroupBuilder g)
    {
        var t = g.MapGroup("/email-templates");

        t.MapGet("", async (EmailTemplateService templates, PayrollDbContext db, CancellationToken ct) =>
        {
            var saved = await db.PlatformEmailTemplates.AsNoTracking().ToDictionaryAsync(x => x.Key, ct);
            var orgCounts = await db.TenantEmailTemplates.GroupBy(x => x.Key).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok(EmailTemplateCatalog.All.Select(d => new
            {
                d.Key, d.Group, d.Name, d.Description, d.OrganisationCanEdit, security = RoutingNotificationSender.PlatformOnly(d.Outbox) && d.Group == EmailTemplateCatalog.Security,
                customised = saved.ContainsKey(d.Key), subject = saved.TryGetValue(d.Key, out var s) ? s.Subject : d.Subject, body = s?.Body ?? d.Body,
                defaultSubject = d.Subject, defaultBody = d.Body, fields = d.AllFields.Select(EmailTemplateTools.Field), required = d.Required,
                organisationsCustomising = orgCounts.GetValueOrDefault(d.Key), updatedAt = s?.UpdatedAt,
            }));
        }).Need(PlatformPermissions.ConfigManage);

        t.MapPut("/{key}", async (string key, EmailWordingBody b, ITenantContext ctx, PayrollDbContext db, EmailTemplateService templates, CancellationToken ct) =>
        {
            var d = EmailTemplateCatalog.Find(key) ?? throw new NotFoundException("Email template", Guid.Empty);
            var (subject, body) = (EmailTemplateTools.Clean(b.Subject ?? ""), EmailTemplateTools.Clean(b.Body ?? ""));
            if (EmailTemplateCatalog.Problem(d, subject, body) is { } problem) throw new DomainException(problem, "VALIDATION");
            var row = await db.PlatformEmailTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            var before = row is null ? null : new { row.Subject, row.Body };
            if (row is null) { row = new PlatformEmailTemplate { Key = key, Subject = subject, Body = body, CreatedBy = ctx.UserId }; db.PlatformEmailTemplates.Add(row); }
            else { row.Subject = subject; row.Body = body; }
            row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.email_template.updated", new { key, before, after = new { subject, body } }, nameof(PlatformEmailTemplate), row.Id);
            await db.SaveChangesAsync(ct);
            templates.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        t.MapDelete("/{key}", async (string key, ITenantContext ctx, PayrollDbContext db, EmailTemplateService templates, CancellationToken ct) =>
        {
            var row = await db.PlatformEmailTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (row is null) return Results.NoContent();
            row.IsDeleted = true; row.DeletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, "platform.email_template.reset", new { key, was = new { row.Subject, row.Body } }, nameof(PlatformEmailTemplate), row.Id);
            await db.SaveChangesAsync(ct);
            templates.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        t.MapPost("/{key}/preview", async (string key, EmailWordingDraft b, PayrollDbContext db, PlatformSettingsService settings, EmailTemplateService templates, CancellationToken ct) =>
        {
            var d = EmailTemplateCatalog.Find(key) ?? throw new NotFoundException("Email template", Guid.Empty);
            var (s0, b0, _) = templates.WordingFor(d, null);
            return Results.Ok(EmailTemplateTools.Preview(d, b.Subject ?? s0, b.Body ?? b0, await SampleLookAsync(d, db, settings, ct)));
        }).Need(PlatformPermissions.ConfigManage);

        t.MapPost("/{key}/test", async (string key, EmailWordingDraft b, ITenantContext ctx, PayrollDbContext db, EmailTemplateService templates, INotificationSender sender, CancellationToken ct) =>
        {
            var d = EmailTemplateCatalog.Find(key) ?? throw new NotFoundException("Email template", Guid.Empty);
            var (s0, b0, _) = templates.WordingFor(d, null);
            var to = (b.To ?? "").Trim();
            var error = await EmailTemplateTools.TestAsync(d, EmailTemplateTools.Clean(b.Subject ?? s0), EmailTemplateTools.Clean(b.Body ?? b0), to, ctx.RequireTenant(), ctx.UserName, sender, ct);
            OperatorAudit(db, ctx, "platform.email_template.tested", new { key, to = FieldEncryptor.Mask(to), ok = error is null, error });
            await db.SaveChangesAsync(ct);
            return error is null ? Results.Ok(new { sent = true }) : throw new DomainException($"The test email wasn't sent: {error}", "EMAIL_FAILED");
        }).Need(PlatformPermissions.ConfigManage);
    }

    /// <summary>Ecosys's look for its own messages; a sample organisation's for messages organisations send their people.</summary>
    private static async Task<EmailLook> SampleLookAsync(EmailTemplateDefinition d, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct)
    {
        var brand = await db.PlatformBrands.AsNoTracking().FirstOrDefaultAsync(x => x.Id == PlatformBrand.SingletonId, ct);
        var ecosys = EmailLook.Ecosys(brand, settings.Current());
        return RoutingNotificationSender.PlatformOnly(d.Outbox) ? ecosys
            : new EmailLook("Savanna Logistics Ltd", ecosys.Colour, null, null, "Sent by Savanna Logistics Ltd through Ecosys Payroll.");
    }
}

/// <summary>
/// An organisation's own wording for the messages it sends its people (payslips, leave, documents, payroll approvals,
/// recruitment). Needs <see cref="Permissions.OrganisationManage"/>. Security and Ecosys's own messages aren't offered.
/// </summary>
public static class OrganisationEmailTemplateEndpoints
{
    public static void MapOrganisationEmailTemplates(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/organisation/email/templates").RequireAuthorization();

        g.MapGet("", (ITenantContext ctx, EmailTemplateService templates) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var tenantId = ctx.RequireTenant();
            return Results.Ok(EmailTemplateCatalog.All.Where(d => d.OrganisationCanEdit).Select(d =>
            {
                var (subject, body, source) = templates.WordingFor(d, tenantId);
                var (ecosysSubject, ecosysBody, _) = templates.WordingFor(d, null);
                return new
                {
                    d.Key, d.Group, d.Name, d.Description, subject, body, customised = source == "organisation", ecosysSubject, ecosysBody,
                    fields = d.AllFields.Where(f => f.Name is not ("seller" or "support_email")).Select(EmailTemplateTools.Field), required = d.Required,
                };
            }));
        });

        g.MapPut("/{key}", async (string key, EmailWordingBody b, ITenantContext ctx, PayrollDbContext db, AuditService audit, EmailTemplateService templates, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var d = Editable(key);
            var (subject, body) = (EmailTemplateTools.Clean(b.Subject ?? ""), EmailTemplateTools.Clean(b.Body ?? ""));
            if (EmailTemplateCatalog.Problem(d, subject, body) is { } problem) throw new DomainException(problem, "VALIDATION");
            var row = await db.TenantEmailTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (row is null) { row = new TenantEmailTemplate { Key = key, Subject = subject, Body = body }; db.TenantEmailTemplates.Add(row); }
            else { row.Subject = subject; row.Body = body; row.UpdatedAt = DateTimeOffset.UtcNow; row.UpdatedBy = ctx.UserId; }
            audit.Record("organisation.email_template.updated", nameof(TenantEmailTemplate), row.Id, new { key, subject, body });
            await db.SaveChangesAsync(ct);
            templates.Invalidate(ctx.RequireTenant());
            return Results.NoContent();
        });

        g.MapDelete("/{key}", async (string key, ITenantContext ctx, PayrollDbContext db, AuditService audit, EmailTemplateService templates, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            Editable(key);
            var row = await db.TenantEmailTemplates.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (row is null) return Results.NoContent();
            row.IsDeleted = true; row.DeletedAt = DateTimeOffset.UtcNow;
            audit.Record("organisation.email_template.reset", nameof(TenantEmailTemplate), row.Id, new { key });
            await db.SaveChangesAsync(ct);
            templates.Invalidate(ctx.RequireTenant());
            return Results.NoContent();
        });

        g.MapPost("/{key}/preview", async (string key, EmailWordingDraft b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, EmailTemplateService templates, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var d = Editable(key);
            var tenantId = ctx.RequireTenant();
            var (s0, b0, _) = templates.WordingFor(d, tenantId);
            return Results.Ok(EmailTemplateTools.Preview(d, b.Subject ?? s0, b.Body ?? b0, await EmailLook.ForAsync(db, settings, tenantId, d.Outbox, ct)));
        });

        g.MapPost("/{key}/test", async (string key, EmailWordingDraft b, ITenantContext ctx, PayrollDbContext db, AuditService audit, EmailTemplateService templates, INotificationSender sender, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var d = Editable(key);
            var tenantId = ctx.RequireTenant();
            var (s0, b0, _) = templates.WordingFor(d, tenantId);
            var to = (b.To ?? "").Trim();
            var error = await EmailTemplateTools.TestAsync(d, EmailTemplateTools.Clean(b.Subject ?? s0), EmailTemplateTools.Clean(b.Body ?? b0), to, tenantId, ctx.UserName, sender, ct);
            audit.Record("organisation.email_template.tested", nameof(TenantEmailTemplate), null, new { key, to = FieldEncryptor.Mask(to), ok = error is null, error });
            await db.SaveChangesAsync(ct);
            return error is null ? Results.Ok(new { sent = true }) : throw new DomainException($"The test email wasn't sent: {error}", "EMAIL_FAILED");
        });
    }

    /// <summary>Only messages to the organisation's own people; never sign-in, security or Ecosys's own.</summary>
    private static EmailTemplateDefinition Editable(string key) =>
        EmailTemplateCatalog.Find(key) is { OrganisationCanEdit: true } d ? d
            : throw new ForbiddenException("This message is sent by Ecosys and can't be reworded by an organisation.");
}
