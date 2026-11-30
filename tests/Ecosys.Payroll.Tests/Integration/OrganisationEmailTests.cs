using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Ecosys.Payroll.Tests.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task An_organisation_puts_its_name_on_its_emails_or_uses_its_own_verified_mail_server()
    {
        var (customer, _, tenantId) = await SignUpAsync("Sender Name Ltd");
        var admin = await OperatorAsync();
        await using var platformServer = FakeSmtpServer.Start();
        await using var ownServer = FakeSmtpServer.Start();
        try
        {
            // The platform sends by SMTP (here, a local test server).
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/email", new { smtpEnabled = true, host = "127.0.0.1", port = platformServer.Port, security = "None", fromAddress = "noreply@ecosys.example" }, PayrollApiFixture.Json)).StatusCode);

            // Its own name and reply-to, on the platform's server.
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.PutAsJsonAsync($"{B}/organisation/email", new { fromName = "Bad <name>", useOwnServer = false }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await customer.PutAsJsonAsync($"{B}/organisation/email", new { fromName = "Sender Name HR", replyTo = "hr@sendername.example", useOwnServer = false }, PayrollApiFixture.Json)).StatusCode);
            var view = await customer.GetJson($"{B}/organisation/email");
            Assert.Equal("platform", view["sending"]!["via"].Str());
            Assert.Equal("Sender Name HR", view["sending"]!["fromName"].Str());

            await SendAsync(tenantId, "leave.decided", config: null);
            var light = await platformServer.NextMessageAsync();
            Assert.Contains("From: Sender Name HR <noreply@ecosys.example>", light);
            Assert.Contains("Reply-To: hr@sendername.example", light);

            // Its own server must be public and on a mail port; it is used only once a test through it succeeds.
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.PutAsJsonAsync($"{B}/organisation/email", new { useOwnServer = true, host = "127.0.0.1", port = 587, fromAddress = "payroll@sendername.example" }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.PutAsJsonAsync($"{B}/organisation/email", new { useOwnServer = true, host = "smtp.example.com", port = 22, fromAddress = "payroll@sendername.example" }, PayrollApiFixture.Json)).StatusCode);

            // (Stored directly here: a local test server can't pass the public-address check.)
            await app.WithDbAsync(tenantId, async db =>
            {
                var s = await db.TenantEmailSettings.SingleAsync();
                s.UseOwnServer = true; s.SmtpHost = "127.0.0.1"; s.SmtpPort = ownServer.Port; s.SmtpSecurity = SmtpSecurity.None; s.FromAddress = "payroll@sendername.example"; s.SmtpPassword = "org-smtp-secret";
                return await db.SaveChangesAsync();
            });
            var allowPrivate = new Dictionary<string, string?> { ["Integrations:AllowPrivateWebhookTargets"] = "true" };
            await SendAsync(tenantId, "leave.decided", allowPrivate);
            Assert.Contains("noreply@ecosys.example", await platformServer.NextMessageAsync()); // not verified yet: still the platform's

            await app.WithDbAsync(tenantId, async db => { (await db.TenantEmailSettings.SingleAsync()).VerifiedAt = DateTimeOffset.UtcNow; return await db.SaveChangesAsync(); });
            await SendAsync(tenantId, "payslip.issued", allowPrivate);
            Assert.Contains("From: Sender Name HR <payroll@sendername.example>", await ownServer.NextMessageAsync());

            // Sign-in codes and bank-change alerts never go through the organisation's server.
            await SendAsync(tenantId, "auth.mfa.code", allowPrivate);
            await SendAsync(tenantId, "employee.bank.changed", allowPrivate);
            Assert.Contains("Subject: auth.mfa.code", await platformServer.NextMessageAsync());
            Assert.Contains("Subject: employee.bank.changed", await platformServer.NextMessageAsync());
            Assert.Equal(1, ownServer.Messages);

            // The password is write-only, encrypted and never exported.
            var again = await customer.GetJson($"{B}/organisation/email");
            Assert.True(again["settings"]!["passwordSet"]!.GetValue<bool>());
            Assert.DoesNotContain("org-smtp-secret", again.ToJsonString());
            Assert.StartsWith("enc:v", await app.WithDbAsync(null, db => db.Database.SqlQueryRaw<string>("SELECT smtp_password AS \"Value\" FROM tenant_email_settings WHERE tenant_id = {0}", tenantId).SingleAsync()));

            // Changing the server settings needs a new test before they are used.
            Assert.Equal(HttpStatusCode.NoContent, (await customer.PutAsJsonAsync($"{B}/organisation/email", new { fromName = "Sender Name HR", useOwnServer = false }, PayrollApiFixture.Json)).StatusCode);
            Assert.Null(await app.WithDbAsync(tenantId, db => db.TenantEmailSettings.Select(s => s.VerifiedAt).SingleAsync()));
        }
        finally
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/email", new { }, PayrollApiFixture.Json)).StatusCode);
        }
    }

    /// <summary>Sends one message for the tenant through the real routing sender (the test host records the outbox instead).</summary>
    private async Task SendAsync(Guid tenantId, string template, Dictionary<string, string?>? config)
    {
        using var scope = app.Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TenantContext>();
        ctx.TenantId = tenantId; ctx.IsSystem = true;
        var baseConfig = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var cfg = config is null ? baseConfig : new ConfigurationBuilder().AddConfiguration(baseConfig).AddInMemoryCollection(config).Build();
        var settings = scope.ServiceProvider.GetRequiredService<Infrastructure.Services.Saas.PlatformSettingsService>();
        settings.Invalidate();
        var router = new RoutingNotificationSender(settings, scope.ServiceProvider.GetRequiredService<SmtpEmailSender>(), scope.ServiceProvider, cfg, scope.ServiceProvider.GetRequiredService<PayrollDbContext>());
        await router.SendAsync(new NotificationMessage { TenantId = tenantId, Channel = NotificationChannel.Email, Recipient = "staff@sendername.example", Template = template, Subject = template, Body = "Body" }, default);
    }
}
