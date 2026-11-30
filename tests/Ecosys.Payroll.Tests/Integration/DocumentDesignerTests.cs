using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task The_document_design_and_wording_carry_into_quotations_and_letters()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/documents/design")).StatusCode);
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/documents/brand", new { brandColour = "teal" }, PayrollApiFixture.Json)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/documents/brand", new { brandColour = "#0B5D4F", tagline = "Payroll done right", footerText = "Ecosys Ltd · Nairobi", showTaxPin = true }, PayrollApiFixture.Json)).StatusCode);
            using (var notImage = new MultipartFormDataContent { { new ByteArrayContent("%PDF-1.4"u8.ToArray()), "file", "logo.png" } })
                Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"{P}/documents/brand/logo", notImage)).StatusCode);

            // The quotation template's wording, with merge fields, goes into the email.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/documents/templates/quotation", new { name = "Quotation", title = "QUOTATION", isActive = false }, PayrollApiFixture.Json)).StatusCode);
            await admin.PutJson($"{P}/documents/templates/quotation", new
            {
                name = "Quotation", title = "PRICE OFFER", opening = "Prepared for {company}.", closing = "Valid until {valid_until}.", signatoryName = "Jane Mwangi", signatoryTitle = "Head of Sales",
                emailSubject = "Your offer {number} from {seller}", emailBody = "Hi {contact_first_name}, here is {number} for {company} ({total}).", isActive = true,
            });
            var design = await admin.GetJson($"{P}/documents/design");
            Assert.Contains(design["templates"]!.AsArray(), t => t!["key"].Str() == "quotation" && t["customised"]!.GetValue<bool>() && t["title"].Str() == "PRICE OFFER");

            foreach (var key in new[] { "quotation", "invoice", "receipt", "letter-welcome" })
            {
                var preview = await admin.PostAsJsonAsync($"{P}/documents/preview", new { key, template = key == "letter-welcome" ? new { name = "W", title = "Hello {company}", opening = "Dear {contact}", isActive = true } : null }, PayrollApiFixture.Json);
                Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
                Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await preview.Content.ReadAsByteArrayAsync())[..4]);
            }

            var leadId = (await admin.PostJson($"{P}/crm/leads", new { company = "Tana Water Ltd", contactName = "Halima Abdi", email = "halima@tana.example", source = "Website", interestedPlanCode = "growth" }, HttpStatusCode.Created))["id"].Str();
            var q = await admin.PostJson($"{P}/crm/leads/{leadId}/quotations", new { interval = "Monthly", employees = 40 }, HttpStatusCode.Created);
            await admin.PostJson($"{P}/crm/quotations/{q["id"].Str()}/send", new { });
            var mail = await app.WithDbAsync(null, db => db.NotificationMessages.SingleAsync(m => m.Template == "platform.crm.quotation" && m.EntityId == Guid.Parse(q["id"].Str())));
            Assert.StartsWith($"Your offer {q["number"].Str()} from ", mail.Subject);
            Assert.Contains("Hi Halima, here is", mail.Body);
            Assert.Contains("Tana Water Ltd (KES ", mail.Body);

            // A letter from a template, to the lead: merged, editable as a draft, frozen once sent, in the lead's timeline.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/documents/letters", new { templateKey = "quotation", leadId }, PayrollApiFixture.Json)).StatusCode);
            var letter = await ops.PostJson($"{P}/documents/letters", new { templateKey = "letter-welcome", leadId }, HttpStatusCode.Created);
            Assert.StartsWith("Dear Halima Abdi,", letter["body"].Str());
            Assert.Contains("Tana Water Ltd", letter["body"].Str());
            var id = letter["id"].Str();
            await ops.PutJson($"{P}/documents/letters/{id}", new { recipientCompany = "Tana Water Ltd", recipientName = "Halima Abdi", recipientEmail = "halima@tana.example", title = "Welcome aboard", body = "Dear Halima,\n\nWelcome.", closing = "Regards,", emailSubject = "Welcome", emailBody = "Attached." });
            var pdf = await ops.GetAsync($"{P}/documents/letters/{id}/pdf");
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
            Assert.Equal("Sent", (await ops.PostJson($"{P}/documents/letters/{id}/send"))["status"].Str());
            var sent = await app.WithDbAsync(null, db => db.NotificationMessages.SingleAsync(m => m.Template == "platform.document.letter" && m.EntityId == Guid.Parse(id)));
            Assert.Equal("halima@tana.example", sent.Recipient);
            Assert.True(sent.AttachmentIsBase64);
            Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutAsJsonAsync($"{P}/documents/letters/{id}", new { recipientCompany = "X", title = "X", body = "X" }, PayrollApiFixture.Json)).StatusCode);
            Assert.Contains((await ops.GetJson($"{P}/crm/leads/{leadId}"))["activities"]!.AsArray(), a => a!["summary"].Str().Contains(letter["number"].Str()));
        }
        finally
        {
            await admin.DeleteAsync($"{P}/documents/templates/quotation"); // back to the shipped wording for other tests
        }
    }
}
