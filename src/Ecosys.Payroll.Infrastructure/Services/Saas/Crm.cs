using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Engine.Rules;
using Ecosys.Payroll.Infrastructure.Documents;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>Prices a quotation. Pure: no database, so the console's preview and the saved quotation agree.</summary>
public static class QuotationCalculator
{
    public static int Months(BillingInterval i) => i switch { BillingInterval.Quarterly => 3, BillingInterval.Annual => 12, _ => 1 };

    /// <summary>
    /// The price list's lines for <paramref name="employees"/> on <paramref name="plan"/>, billed as
    /// <paramref name="interval"/>: the base fee for the term (less the plan's discount for paying a term up front) and,
    /// above the included employees, the monthly charge for the rest.
    /// </summary>
    public static List<QuotationLine> FromPlan(Plan plan, int employees, BillingInterval interval)
    {
        var r = RoundingRule.Default;
        var months = Months(interval);
        var discount = interval switch
        {
            BillingInterval.Quarterly => plan.QuarterlyDiscountPercent,
            BillingInterval.Annual => plan.AnnualDiscountPercent,
            _ => 0m,
        } ?? throw new Domain.Common.DomainException($"The {plan.Name} plan isn't offered {interval.ToString().ToLowerInvariant()}.", "VALIDATION");
        var lines = new List<QuotationLine>();
        var term = months == 1 ? "per month" : $"{months} months paid in advance" + (discount > 0 ? $", {discount:0.##}% off" : "");
        var basePrice = r.Apply(plan.MonthlyBaseFee * months * (1 - discount / 100m));
        lines.Add(new QuotationLine { Description = $"{plan.Name} plan, {term} (includes {plan.IncludedEmployees} employees)", Quantity = 1, UnitPrice = basePrice, Amount = basePrice });
        var extra = Math.Max(0, employees - plan.IncludedEmployees);
        if (extra > 0)
            lines.Add(new QuotationLine
            {
                Description = months == 1 ? "Additional employees, per month" : "Additional employees, per month (invoiced monthly in arrears)",
                Quantity = extra, UnitPrice = plan.PricePerAdditionalEmployee, Amount = r.Apply(extra * plan.PricePerAdditionalEmployee),
            });
        return lines;
    }

    /// <summary>Recomputes each line's amount and the totals.</summary>
    public static void Price(Quotation q, decimal vatRate)
    {
        var r = RoundingRule.Default;
        foreach (var l in q.Lines) l.Amount = r.Apply(l.Quantity * l.UnitPrice);
        q.Subtotal = q.Lines.Sum(l => l.Amount);
        q.VatRate = vatRate;
        q.Vat = r.Apply(q.Subtotal * vatRate);
        q.Total = q.Subtotal + q.Vat;
    }
}

/// <summary>Builds and sends quotations and emails to leads, through the outbox, as the platform organisation.</summary>
public sealed class CrmMailer(NotificationService notifications)
{
    /// <summary>The operator sending: a customer's reply to a quotation, letter or email goes to them, not a no-reply sender.</summary>
    public Task<string?> SenderEmailAsync(CancellationToken ct) => notifications.SenderEmailAsync(ct);

    /// <summary>
    /// Queues the quotation to its customer with the PDF attached, worded by the quotation template (a message typed
    /// when sending replaces the template's email text). The caller saves.
    /// </summary>
    public void SendQuotation(Quotation q, Lead lead, DocumentLook look, IReadOnlyDictionary<string, string?> merge, Guid platformTenantId, string? message, string? replyTo = null)
    {
        var to = q.CustomerEmail ?? lead.Email ?? throw new Domain.Common.DomainException("Add the contact's email address to send the quotation.", "VALIDATION");
        var pdf = QuotationRenderer.Render(q, lead, look, merge);
        var t = look.Template;
        var subject = DocumentMerge.Apply(t.EmailSubject ?? "Quotation {number} from {seller}", merge);
        var body = string.IsNullOrWhiteSpace(message)
            ? DocumentMerge.Apply(t.EmailBody ?? "Hello {contact_first_name},\n\nPlease find attached our quotation {number} for {company}, valid until {valid_until}.\n\n{seller}", merge)
            : $"Hello {merge["contact_first_name"]},\n\n{message.Trim()}\n\nThe quotation is attached and valid until {merge["valid_until"]}.\n\n{merge["sender"]}\n{merge["seller"]}";
        Attach(notifications.Enqueue(NotificationChannel.Email, to, q.CustomerName ?? lead.ContactName, "platform.crm.quotation", subject, body, nameof(Quotation), q.Id, platformTenantId, replyTo: replyTo)!,
            $"{q.Number}{(q.Revision > 0 ? $"-rev{q.Revision}" : "")}.pdf", pdf);
    }

    /// <summary>Queues a letter to its recipient with the PDF attached. The caller saves.</summary>
    public void SendLetter(CompanyLetter l, DocumentLook look, Guid platformTenantId, string? replyTo = null)
    {
        if (string.IsNullOrWhiteSpace(l.RecipientEmail)) throw new Domain.Common.DomainException("Add the recipient's email address to send the letter.", "VALIDATION");
        Attach(notifications.Enqueue(NotificationChannel.Email, l.RecipientEmail, l.RecipientName, "platform.document.letter", l.EmailSubject ?? l.Title,
            l.EmailBody ?? $"Please find attached our letter {l.Number}.", nameof(CompanyLetter), l.Id, platformTenantId, replyTo: replyTo)!, $"{l.Number}.pdf", LetterRenderer.Render(l, look));
    }

    private static void Attach(NotificationMessage m, string name, byte[] pdf)
    {
        m.AttachmentName = name; m.AttachmentContentType = "application/pdf"; m.AttachmentContent = Convert.ToBase64String(pdf); m.AttachmentIsBase64 = true;
    }

    /// <summary>Queues an email to the lead's contact. The caller saves.</summary>
    public void Email(Lead lead, string subject, string body, Guid platformTenantId, string? replyTo = null)
    {
        if (string.IsNullOrWhiteSpace(lead.Email)) throw new Domain.Common.DomainException("This lead has no email address.", "VALIDATION");
        notifications.Enqueue(NotificationChannel.Email, lead.Email, lead.ContactName, "platform.crm.email", subject.Trim(), body.Trim(), nameof(Lead), lead.Id, platformTenantId, replyTo: replyTo);
    }
}
