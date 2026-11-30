using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Ecosys_rewords_system_messages_but_never_drops_a_required_part()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var (_, slug, tenantId) = await SignUpAsync("Worded Mail Ltd");
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/email-templates")).StatusCode);
        try
        {
            var list = await admin.GetJson($"{P}/email-templates");
            var reset = list.AsArray().First(t => t!["key"].Str() == "auth.password.reset.link")!;
            Assert.Contains("link", reset["required"]!.AsArray().Select(x => x.Str()));
            Assert.False(reset["organisationCanEdit"]!.GetValue<bool>());

            // A reset without its link, or with a misspelt field, can't be saved.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/email-templates/auth.password.reset.link", new { subject = "Reset", body = "Please reset your password." }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/email-templates/auth.password.reset.link", new { subject = "Reset", body = "Hi {fist_name}: {link}" }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/email-templates/auth.password.reset.link",
                new { subject = "Password help for {organisation}", body = "Habari {first_name},\n\nSet a new password here: {link}\n\nIt works once, for an hour." }, PayrollApiFixture.Json)).StatusCode);

            // The preview fills sample values and shows the branded HTML; the test goes out at once.
            var preview = await admin.PostJson($"{P}/email-templates/auth.password.reset.link/preview", new { });
            Assert.Equal("Password help for Savanna Logistics Ltd", preview["subject"].Str());
            Assert.Contains("<a href=", preview["html"].Str());
            Assert.Null(preview["problem"]);
            Assert.NotNull((await admin.PostJson($"{P}/email-templates/auth.password.reset.link/preview", new { body = "No link" }))["problem"]);
            var before = app.Notifications.Sends.Count;
            Assert.True((await admin.PostJson($"{P}/email-templates/auth.password.reset.link/test", new { to = "ops-test@ecosys.example" }))["sent"]!.GetValue<bool>());
            Assert.Equal(before + 1, app.Notifications.Sends.Count);

            // The real message uses the new wording, with a working link.
            await app.CreateClient().PostAsJsonAsync($"{B}/auth/password/forgot", new { organisation = slug, email = "owner@worded-mail-ltd.example" }, PayrollApiFixture.Json);
            var mail = await app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.TenantId == tenantId && m.Template == "auth.password.reset.link").OrderByDescending(m => m.CreatedAt).FirstAsync());
            Assert.Equal("Password help for Worded Mail Ltd", mail.Subject);
            Assert.StartsWith("Habari Wanjiru,", mail.Body);
            Assert.Contains("/reset-password?token=", mail.Body);
        }
        finally
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{P}/email-templates/auth.password.reset.link")).StatusCode);
        }
        var shipped = app.Services.GetRequiredService<EmailTemplateService>().Render("auth.password.reset.link", tenantId, "Wanjiru Kamau", new Dictionary<string, string?> { ["link"] = "L" });
        Assert.Equal("Reset your Ecosys Payroll password", shipped.Subject); // back to the shipped wording
        Assert.Contains("platform.email_template.updated", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public async Task An_organisation_rewords_messages_to_its_people_but_not_security_ones()
    {
        var (customer, _, tenantId) = await SignUpAsync("Own Words Ltd");
        var (other, _, otherId) = await SignUpAsync("Other Words Ltd");
        var templates = app.Services.GetRequiredService<EmailTemplateService>();
        var list = await customer.GetJson($"{B}/organisation/email/templates");
        var keys = list.AsArray().Select(t => t!["key"].Str()).ToList();
        Assert.Contains("payslip.issued", keys);
        Assert.Contains("leave.decided", keys);
        Assert.Contains("document.shared", keys);
        Assert.DoesNotContain(keys, k => k.StartsWith("auth.") || k.StartsWith("employee.bank.") || k.StartsWith("billing.") || k.StartsWith("signup."));

        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PutAsJsonAsync($"{B}/organisation/email/templates/auth.mfa.code", new { subject = "Code {code}", body = "{code}" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.PutAsJsonAsync($"{B}/organisation/email/templates/payslip.issued", new { subject = "Payslip", body = "Your net pay is {net_pay}" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await customer.PutAsJsonAsync($"{B}/organisation/email/templates/payslip.issued",
            new { subject = "{period} payslip from Own Words", body = "Hi {first_name}! Your {period} payslip is up: {link}" }, PayrollApiFixture.Json)).StatusCode);

        var preview = await customer.PostJson($"{B}/organisation/email/templates/payslip.issued/preview", new { });
        Assert.Equal("November 2026 payslip from Own Words", preview["subject"].Str());
        Assert.Contains("Sent by Own Words Ltd through Ecosys Payroll.", preview["html"].Str());

        // Theirs for their people; nobody else's changes; and only where they may reword.
        var values = new Dictionary<string, string?> { ["period"] = "December 2026", ["link"] = "https://payroll.test/self-service" };
        Assert.Equal("December 2026 payslip from Own Words", templates.Render("payslip.issued", tenantId, "Joy Achieng", values).Subject);
        Assert.Equal("Your December 2026 payslip is ready", templates.Render("payslip.issued", otherId, "Joy Achieng", values).Subject);
        Assert.Equal("Hi Joy! Your December 2026 payslip is up: https://payroll.test/self-service", templates.Render("payslip.issued", tenantId, "Joy Achieng", values).Body);
        Assert.DoesNotContain((await other.GetJson($"{B}/organisation/email/templates")).AsArray(), t => t!["customised"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.NoContent, (await customer.DeleteAsync($"{B}/organisation/email/templates/payslip.issued")).StatusCode);
        Assert.Equal("Your December 2026 payslip is ready", templates.Render("payslip.issued", tenantId, "Joy Achieng", values).Subject);
    }

    [Fact]
    public async Task The_organisations_logo_heads_its_workspace_and_its_emails()
    {
        var (customer, _, tenantId) = await SignUpAsync("Logo Mark Ltd");
        var (other, _, _) = await SignUpAsync("No Logo Ltd");
        Assert.Equal(HttpStatusCode.NoContent, (await customer.GetAsync($"{B}/organisation/logo")).StatusCode);

        var entityId = await app.WithDbAsync(tenantId, db => db.LegalEntities.Select(e => e.Id).FirstAsync());
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        using (var form = new MultipartFormDataContent { { new ByteArrayContent(png), "file", "logo.png" } })
            Assert.True((await customer.PostAsync($"{B}/organisation/legal-entities/{entityId}/letterhead/logo", form)).IsSuccessStatusCode);

        var logo = await customer.GetAsync($"{B}/organisation/logo");
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        Assert.Equal(png, await logo.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await other.GetAsync($"{B}/organisation/logo")).StatusCode); // never another organisation's

        // Its emails to its people carry it; Ecosys's security emails to them carry Ecosys's letterhead instead.
        var preview = await customer.PostJson($"{B}/organisation/email/templates/payslip.issued/preview", new { });
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(png), preview["html"].Str());
        var look = await app.WithDbAsync(null, db => EmailLook.ForAsync(db, app.Services.GetRequiredService<Infrastructure.Services.Saas.PlatformSettingsService>(), tenantId, "auth.mfa.code", default));
        Assert.NotEqual(png, look.Logo);
    }
}
