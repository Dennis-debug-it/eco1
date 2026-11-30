using System.Text;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecosys.Payroll.Tests.Engine;

public class EmailTemplateCatalogTests
{
    [Fact]
    public void Every_shipped_wording_is_valid_and_keys_are_unique()
    {
        Assert.Equal(EmailTemplateCatalog.All.Count, EmailTemplateCatalog.All.Select(t => t.Key).Distinct().Count());
        foreach (var t in EmailTemplateCatalog.All)
            Assert.True(EmailTemplateCatalog.Problem(t, t.Subject, t.Body) is null, $"{t.Key}: {EmailTemplateCatalog.Problem(t, t.Subject, t.Body)}");
    }

    [Fact]
    public void Security_and_ecosys_messages_are_never_offered_to_organisations()
    {
        foreach (var t in EmailTemplateCatalog.All.Where(t => t.OrganisationCanEdit))
            Assert.False(RoutingNotificationSender.PlatformOnly(t.Outbox), $"{t.Key} goes through Ecosys's server only, so an organisation can't reword it.");
        Assert.All(EmailTemplateCatalog.All.Where(t => t.Group == EmailTemplateCatalog.Security), t => Assert.False(t.OrganisationCanEdit));
    }

    [Fact]
    public void Required_parts_cannot_be_removed_and_unknown_fields_are_refused()
    {
        var reset = EmailTemplateCatalog.Get("auth.password.reset.link");
        Assert.Contains("{link}", EmailTemplateCatalog.Problem(reset, "Reset your password", "Hello {first_name}, please reset your password.")!);
        Assert.Contains("{fist_name}", EmailTemplateCatalog.Problem(reset, "Reset", "Hello {fist_name}: {link}")!);
        Assert.Null(EmailTemplateCatalog.Problem(reset, "Reset your password", "Hello {first_name}, choose a new password: {link}"));
        Assert.NotNull(EmailTemplateCatalog.Problem(reset, "Two\nlines", "{link}"));
        Assert.Contains("{code}", EmailTemplateCatalog.Problem(EmailTemplateCatalog.Get("auth.mfa.code"), "Your code", "Use the code we sent.")!);
        // No message offers a pay figure to put in an email.
        Assert.DoesNotContain(EmailTemplateCatalog.All.Where(t => t.Group is EmailTemplateCatalog.Payroll or EmailTemplateCatalog.Hr).SelectMany(t => t.AllFields),
            f => f.Name.Contains("salary") || f.Name.Contains("net") || f.Name.Contains("gross") || f.Name.Contains("pay_amount"));
    }

    [Fact]
    public void Html_version_escapes_text_keeps_paragraphs_and_links_addresses()
    {
        var look = new EmailLook("Ecosys <Ltd>", "#0B5D4F", null, "Footer & co", null);
        var html = EmailHtml.Render("Hi", "Hello <b>Amina</b>,\n\nChoose a password: https://payroll.example/reset?token=abc&x=1.\nThanks", look, null);
        Assert.Contains("Hello &lt;b&gt;Amina&lt;/b&gt;,", html);
        Assert.DoesNotContain("<b>Amina", html);
        Assert.Contains("<a href=\"https://payroll.example/reset?token=abc&amp;x=1\"", html);
        Assert.Contains("Ecosys &lt;Ltd&gt;", html);
        Assert.Contains("Footer &amp; co", html);
        Assert.Equal(2, html.Split("<p ").Length - 1);
        Assert.Null(EmailLook.Hex("red;background:url(x)"));
        Assert.Equal("#0B5D4F", EmailLook.Hex("0b5d4f"));
    }

    [Fact]
    public async Task Smtp_sends_the_branded_html_with_the_logo_inside_and_the_plain_text_alongside()
    {
        await using var server = FakeSmtpServer.Start();
        var settings = new EmailSettings(true, "127.0.0.1", server.Port, Domain.Organisation.SmtpSecurity.None, null, null, "noreply@ecosys.example", "Ecosys", null);
        var logo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var m = new NotificationMessage { TenantId = Guid.NewGuid(), Channel = NotificationChannel.Email, Recipient = "a@example.test", Template = "payslip.issued", Subject = "Your payslip", Body = "Hello Amina, sign in at https://payroll.example." };
        await new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance).SendAsync(settings, m, default, new EmailLook("Ecosys", "#0B5D4F", logo, "Footer", null));
        var data = await server.NextMessageAsync();
        Assert.Contains("multipart/alternative", data);
        Assert.Contains("text/plain", data);
        Assert.Contains("text/html", data);
        Assert.Contains("multipart/related", data); // the logo travels inside the message
        Assert.Contains("cid:", data);
        Assert.Contains("image/png", data);
    }
}
