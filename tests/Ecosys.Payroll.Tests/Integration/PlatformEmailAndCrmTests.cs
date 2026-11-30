using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Email_delivery_is_set_in_the_console_and_the_password_is_write_only_and_encrypted()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/email")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PutAsJsonAsync($"{P}/email", new { smtpEnabled = true }, PayrollApiFixture.Json)).StatusCode);
        try
        {
            async Task<HttpStatusCode> Put(object body) => (await admin.PutAsJsonAsync($"{P}/email", body, PayrollApiFixture.Json)).StatusCode;
            Assert.Equal(HttpStatusCode.BadRequest, await Put(new { smtpEnabled = true, fromAddress = "noreply@ecosys.example" })); // no server
            Assert.Equal(HttpStatusCode.BadRequest, await Put(new { smtpEnabled = true, host = "https://smtp.example.com", fromAddress = "noreply@ecosys.example" }));
            Assert.Equal(HttpStatusCode.BadRequest, await Put(new { smtpEnabled = true, host = "smtp.example.com", fromAddress = "not-an-address" }));
            Assert.Equal(HttpStatusCode.BadRequest, await Put(new { smtpEnabled = true, host = "smtp.example.com", port = 70000, fromAddress = "noreply@ecosys.example" }));

            Assert.Equal(HttpStatusCode.NoContent, await Put(new
            {
                smtpEnabled = true, host = "smtp.example.com", port = 587, security = "StartTls", username = "apikey", password = "s3cret-smtp-pass",
                fromAddress = "noreply@ecosys.example", fromName = "Ecosys Payroll", replyTo = "support@ecosys.example",
            }));
            var view = await admin.GetJson($"{P}/email");
            Assert.True(view["stored"]!["passwordSet"]!.GetValue<bool>());
            Assert.DoesNotContain("s3cret-smtp-pass", view.ToJsonString());
            Assert.Equal("SMTP (smtp.example.com:587)", view["effective"]!["route"].Str());
            Assert.True(view["effective"]!["ready"]!.GetValue<bool>());

            // Stored encrypted; read back decrypted by the settings service.
            var raw = await app.WithDbAsync(null, db => db.Database.SqlQueryRaw<string>("SELECT smtp_password AS \"Value\" FROM platform_settings").SingleAsync());
            Assert.StartsWith("enc:v", raw);

            // Saving without a password keeps it; clearing removes it.
            Assert.Equal(HttpStatusCode.NoContent, await Put(new { smtpEnabled = true, host = "smtp.example.com", username = "apikey", fromAddress = "noreply@ecosys.example" }));
            Assert.True((await admin.GetJson($"{P}/email"))["stored"]!["passwordSet"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.NoContent, await Put(new { smtpEnabled = true, host = "smtp.example.com", fromAddress = "noreply@ecosys.example", clearPassword = true }));
            Assert.False((await admin.GetJson($"{P}/email"))["stored"]!["passwordSet"]!.GetValue<bool>());

            // A test goes out at once through the sender (recorded here) and is audited without the address in full.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/email/test", new { to = "nobody" }, PayrollApiFixture.Json)).StatusCode);
            var before = app.Notifications.Sends.Count;
            var sent = await admin.PostJson($"{P}/email/test", new { to = "ops-check@ecosys.example" });
            Assert.True(sent["sent"]!.GetValue<bool>());
            Assert.Equal(before + 1, app.Notifications.Sends.Count);
            var audit = await app.WithDbAsync(null, db => db.PayrollAuditLogs.Where(a => a.Action == "platform.email.tested" || a.Action == "platform.email.updated").Select(a => a.Details).ToListAsync());
            Assert.Contains(audit, d => d!.Contains("\"ok\":true"));
            Assert.DoesNotContain(audit, d => d!.Contains("s3cret-smtp-pass") || d.Contains("ops-check@ecosys.example"));
        }
        finally
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/email", new { clearPassword = true }, PayrollApiFixture.Json)).StatusCode);
        }
        Assert.False((await admin.GetJson($"{P}/email"))["effective"]!["smtp"]!.GetValue<bool>()); // back to the configuration
    }

    [Fact]
    public async Task Failed_emails_are_listed_without_their_contents_and_can_be_sent_again()
    {
        var admin = await OperatorAsync();
        var platform = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == Infrastructure.Seed.PlatformAdminProvisioner.PlatformSlug).Select(t => t.Id).FirstAsync());
        var id = await app.WithDbAsync(platform, async db =>
        {
            var m = new NotificationMessage
            {
                TenantId = platform, Channel = NotificationChannel.Email, Recipient = "bounce@customer.example", Template = "auth.code", Subject = "Your code", Body = "Code 998877",
                Status = NotificationStatus.Failed, Attempts = 6, LastError = "535 Authentication failed",
            };
            db.NotificationMessages.Add(m);
            await db.SaveChangesAsync();
            return m.Id;
        });
        var view = await admin.GetJson($"{P}/email");
        var problem = view["problems"]!.AsArray().First(p => p!["id"].Str() == id.ToString())!;
        Assert.Equal("535 Authentication failed", problem["lastError"].Str());
        Assert.DoesNotContain("bounce@customer.example", view.ToJsonString());
        Assert.DoesNotContain("998877", view.ToJsonString());

        Assert.True((await admin.PostJson($"{P}/email/retry"))["requeued"]!.GetValue<int>() >= 1);
        var m = await app.WithDbAsync(null, db => db.NotificationMessages.FirstAsync(x => x.Id == id));
        Assert.Equal(NotificationStatus.Pending, m.Status);
        Assert.Equal(0, m.Attempts);
    }

    [Fact]
    public async Task Leads_move_through_the_pipeline_and_quotations_go_out_with_the_pdf()
    {
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var ops = await OperatorAsync(Roles.PlatformOperations);

        // Operations work leads, but never see prices.
        var created = await ops.PostJson($"{P}/crm/leads", new
        {
            company = "Savannah Logistics Ltd", contactName = "Achieng Otieno", email = "achieng@savannah.example", phone = "+254700111222", employees = 120, source = "Referral",
            interestedPlanCode = "growth", estimatedMonthlyValue = 50000,
        }, HttpStatusCode.Created);
        var leadId = created["id"].Str();
        var asOps = await ops.GetJson($"{P}/crm/leads/{leadId}");
        Assert.Null(asOps["lead"]!["estimatedMonthlyValue"]);
        Assert.Equal("New", asOps["lead"]!["stage"].Str());
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/crm/quotations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsJsonAsync($"{P}/crm/leads/{leadId}/quotations", new { }, PayrollApiFixture.Json)).StatusCode);

        // A call moves a new lead to Contacted and sets the follow-up.
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync($"{P}/crm/leads/{leadId}/activities",
            new { kind = "Call", summary = "Intro call: 120 staff, two companies", nextFollowUpOn = "2026-12-03" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal("Contacted", (await ops.GetJson($"{P}/crm/leads/{leadId}"))["lead"]!["stage"].Str());

        // An email from the console goes through the outbox, as the platform organisation, unmetered.
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync($"{P}/crm/leads/{leadId}/activities",
            new { kind = "Email", summary = "Following up", details = "Hello Achieng, here is what we discussed.", send = true }, PayrollApiFixture.Json)).StatusCode);
        Assert.True(await app.WithDbAsync(null, db => db.NotificationMessages.AnyAsync(m => m.Template == "platform.crm.email" && m.EntityId == Guid.Parse(leadId))));

        // Finance quotes from the price list.
        var q = await finance.PostJson($"{P}/crm/leads/{leadId}/quotations", new { interval = "Monthly" }, HttpStatusCode.Created);
        var qid = q["id"].Str();
        Assert.Equal("growth", q["planCode"].Str());
        Assert.True(q["total"]!.GetValue<decimal>() > 0);
        var lines = q["lines"]!.AsArray().Select(l => new { description = l!["description"].Str(), quantity = l["quantity"]!.GetValue<decimal>(), unitPrice = l["unitPrice"]!.GetValue<decimal>() }).ToList();
        lines.Add(new { description = "Onboarding and data migration", quantity = 1m, unitPrice = 25_000m });
        var edited = await finance.PutJson($"{P}/crm/quotations/{qid}", new { lines, validUntil = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd"), notes = "Includes two training sessions." });
        Assert.Equal(q["subtotal"]!.GetValue<decimal>() + 25_000m, edited["subtotal"]!.GetValue<decimal>());

        var pdf = await finance.GetAsync($"{P}/crm/quotations/{qid}/pdf");
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);

        var sent = await finance.PostJson($"{P}/crm/quotations/{qid}/send", new { message = "As promised, our quotation." });
        Assert.Equal("Sent", sent["status"].Str());
        var mail = await app.WithDbAsync(null, db => db.NotificationMessages.SingleAsync(m => m.Template == "platform.crm.quotation" && m.EntityId == Guid.Parse(qid)));
        Assert.Equal("achieng@savannah.example", mail.Recipient);
        Assert.True(mail.AttachmentIsBase64);
        Assert.Equal("application/pdf", mail.AttachmentContentType);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(mail.AttachmentContent!))[..4]);
        Assert.Contains(Domain.Billing.UsageMeters.OwnTemplatePrefixes, p => mail.Template.StartsWith(p)); // Ecosys's own email: never billed to anyone

        // Sent is frozen; a revision replaces it when sent.
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PutAsJsonAsync($"{P}/crm/quotations/{qid}", new { lines, validUntil = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd") }, PayrollApiFixture.Json)).StatusCode);
        var rev = await finance.PostJson($"{P}/crm/quotations/{qid}/revise", null, HttpStatusCode.Created);
        Assert.Equal(1, rev["revision"]!.GetValue<int>());
        Assert.Equal(q["number"].Str(), rev["number"].Str());
        await finance.PostJson($"{P}/crm/quotations/{rev["id"].Str()}/send");
        Assert.Equal("Withdrawn", (await finance.GetJson($"{P}/crm/quotations/{qid}"))["status"].Str());

        var detail = await finance.GetJson($"{P}/crm/leads/{leadId}");
        Assert.Equal("Proposal", detail["lead"]!["stage"].Str());
        Assert.Null(detail["lead"]!["estimatedMonthlyValue"]); // operations can't set money, so their figure was ignored
        Assert.Null((await ops.GetJson($"{P}/crm/leads/{leadId}"))["quotations"]![0]!["total"]); // status yes, price no
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync($"{P}/crm/leads/{leadId}/stage", new { stage = "Lost" }, PayrollApiFixture.Json)).StatusCode); // needs a reason
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.DeleteAsync($"{P}/crm/leads/{leadId}")).StatusCode); // quoted: stays on record

        Assert.Equal(HttpStatusCode.NoContent, (await finance.PostAsJsonAsync($"{P}/crm/quotations/{rev["id"].Str()}/outcome", new { accepted = true }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync($"{P}/crm/leads/{leadId}/stage", new { stage = "Won", note = "Signed" }, PayrollApiFixture.Json)).StatusCode);
        var won = await ops.GetJson($"{P}/crm/leads/{leadId}");
        Assert.Equal("Won", won["lead"]!["stage"].Str());
        Assert.Contains(won["activities"]!.AsArray(), a => a!["summary"].Str().Contains("accepted"));
        var summary = await finance.GetJson($"{P}/crm/summary");
        Assert.True(summary["wonThisMonth"]!.GetValue<int>() >= 1);
        Assert.Null((await ops.GetJson($"{P}/crm/summary"))["pipelineMonthlyValue"]);

        Assert.Contains("platform.crm.quotation.sent", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public async Task Winning_a_lead_opens_its_organisation_and_emails_the_administrator_a_link()
    {
        var admin = await OperatorAsync();
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var leadId = (await admin.PostJson($"{P}/crm/leads", new { company = "Mto Mills Ltd", contactName = "Baraka Kiprop", email = "baraka@mtomills.example", source = "Event", interestedPlanCode = "starter" }, HttpStatusCode.Created))["id"].Str();
        var body = new { slug = "mto-mills", kraPin = NextPin(), trial = true };

        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/crm/leads/{leadId}/convert", body, PayrollApiFixture.Json)).StatusCode); // can't open organisations
        var made = await admin.PostJson($"{P}/crm/leads/{leadId}/convert", body);
        Assert.Null(made["temporaryPassword"]);
        var orgId = Guid.Parse(made["organisationId"].Str());

        var lead = await admin.GetJson($"{P}/crm/leads/{leadId}");
        Assert.Equal("Won", lead["lead"]!["stage"].Str());
        Assert.Equal("mto-mills", lead["organisation"]!["slug"].Str());
        Assert.Equal("Trialing", (await SubscriptionAsync(orgId)).Status.ToString());
        var welcome = await app.WithDbAsync(null, db => db.NotificationMessages.SingleAsync(m => m.Template == "platform.welcome" && m.TenantId == orgId));
        Assert.Equal("baraka@mtomills.example", welcome.Recipient);
        Assert.Contains("/reset-password?token=", welcome.Body);
        Assert.Contains("platform.crm.lead.converted", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Where(a => a.EntityId == Guid.Parse(leadId)).Select(a => a.Action).ToListAsync()));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{P}/crm/leads/{leadId}/convert", body with { slug = "mto-mills-2" }, PayrollApiFixture.Json)).StatusCode);
    }
}
