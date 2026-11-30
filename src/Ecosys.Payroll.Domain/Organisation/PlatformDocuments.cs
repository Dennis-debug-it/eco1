using System.Text.RegularExpressions;
using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

/// <summary>Ecosys's own letterhead on quotations, invoices, receipts and letters. One row; platform-level.</summary>
public class PlatformBrand : Entity
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-00000000b4a9");

    public byte[]? Logo { get; set; }
    /// <summary>#RRGGBB, used for rules, headings and the table header.</summary>
    public string? BrandColour { get; set; }
    public string? Tagline { get; set; }
    public string? Website { get; set; }
    public string? Phone { get; set; }
    public string? PostalAddress { get; set; }
    public string? FooterText { get; set; }
    public bool ShowTaxPin { get; set; } = true;
}

public enum DocumentKind { Quotation, Invoice, Receipt, Letter }

/// <summary>
/// The wording of one kind of company document. Quotation, invoice and receipt have one template each (system, can't be
/// removed); letters can have many (a welcome letter, a proposal cover letter, a contract renewal notice…). Text may use
/// the merge fields in <see cref="DocumentMerge.Fields"/>.
/// </summary>
public class DocumentTemplate : Entity
{
    public required string Key { get; set; }
    public DocumentKind Kind { get; set; }
    public required string Name { get; set; }
    /// <summary>The heading on the document, e.g. "QUOTATION".</summary>
    public required string Title { get; set; }
    /// <summary>Above the figures; for a letter, its body.</summary>
    public string? Opening { get; set; }
    /// <summary>Below the figures: terms, notes, sign-off.</summary>
    public string? Closing { get; set; }
    public string? SignatoryName { get; set; }
    public string? SignatoryTitle { get; set; }
    public string? EmailSubject { get; set; }
    public string? EmailBody { get; set; }
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>Templates as shipped, used until an operator saves a change.</summary>
public static class DocumentTemplateDefaults
{
    public const string Quotation = "quotation", Invoice = "invoice", Receipt = "receipt";

    public static IReadOnlyList<DocumentTemplate> All =>
    [
        new()
        {
            Key = Quotation, Kind = DocumentKind.Quotation, Name = "Quotation", Title = "QUOTATION", IsSystem = true,
            Opening = "Thank you for considering Ecosys Payroll for {company}. Our prices for the services discussed are below.",
            Closing = "Prices are in {currency} and exclude VAT unless shown. This quotation is valid until {valid_until}. Payroll, statutory returns, leave and employee self-service are included in every plan. Subscriptions are invoiced from the date the account is activated.",
            EmailSubject = "Quotation {number} from {seller}",
            EmailBody = "Hello {contact_first_name},\n\nThank you for your interest in Ecosys Payroll. Please find attached our quotation {number} for {company}.\n\nThe quotation is valid until {valid_until}. Reply to this email with any questions, or to go ahead.\n\n{sender}\n{seller}",
        },
        new()
        {
            Key = Invoice, Kind = DocumentKind.Invoice, Name = "Invoice", Title = "TAX INVOICE", IsSystem = true,
            Closing = "Thank you for your business. Please quote the invoice number with your payment.",
        },
        new()
        {
            Key = Receipt, Kind = DocumentKind.Receipt, Name = "Receipt", Title = "RECEIPT", IsSystem = true,
            Closing = "Thank you. This receipt confirms money received; the tax invoice is the invoice it pays.",
        },
        new()
        {
            Key = "letter-welcome", Kind = DocumentKind.Letter, Name = "Welcome letter", Title = "Welcome to Ecosys Payroll",
            Opening = "Dear {contact},\n\nThank you for choosing Ecosys Payroll for {company}. We are delighted to have you with us.\n\nYour account is ready and our onboarding team will contact you to load your company details, employees and opening balances, and to run a parallel payroll with you before your first live run.\n\nIf you need anything at all, reply to this letter's email or write to us at {support_email}.",
            Closing = "Yours sincerely,",
            EmailSubject = "Welcome to Ecosys Payroll, {company}",
            EmailBody = "Hello {contact_first_name},\n\nPlease find attached our welcome letter.\n\n{sender}\n{seller}",
        },
        new()
        {
            Key = "letter-proposal", Kind = DocumentKind.Letter, Name = "Proposal cover letter", Title = "Proposal",
            Opening = "Dear {contact},\n\nFollowing our conversation, this letter sets out how Ecosys Payroll would run payroll and HR for {company}.\n\nWhat you get: accurate monthly payroll with PAYE, SHIF, NSSF and Housing Levy worked out for you; payslips by email and self-service; leave, expenses and HR records in one place; and statutory returns ready to file.\n\nNext steps: confirm the plan, and we will open your account and start onboarding within two working days.",
            Closing = "Kind regards,",
            EmailSubject = "Our proposal for {company}",
            EmailBody = "Hello {contact_first_name},\n\nAs promised, our proposal is attached.\n\n{sender}\n{seller}",
        },
    ];

    public static DocumentTemplate? For(string key) => All.FirstOrDefault(t => t.Key == key);
}

/// <summary>Fills merge fields like {company}. Unknown fields stay as written, so a typo is visible in the preview.</summary>
public static partial class DocumentMerge
{
    public static readonly IReadOnlyDictionary<string, string> Fields = new Dictionary<string, string>
    {
        ["company"] = "The customer's company", ["contact"] = "Contact's full name", ["contact_first_name"] = "Contact's first name",
        ["number"] = "Document number", ["date"] = "Today's date", ["valid_until"] = "Quotation valid until", ["total"] = "Quotation total",
        ["currency"] = "Currency", ["plan"] = "Plan", ["seller"] = "Ecosys's company name", ["support_email"] = "Support email", ["sender"] = "Your name",
    };

    public static string Apply(string? text, IReadOnlyDictionary<string, string?> values) =>
        string.IsNullOrEmpty(text) ? "" : FieldRx().Replace(text, m => values.TryGetValue(m.Groups[1].Value, out var v) && v is not null ? v : m.Value);

    /// <summary>The merge fields a text uses.</summary>
    public static HashSet<string> FieldsIn(string? text) => string.IsNullOrEmpty(text) ? [] : FieldRx().Matches(text).Select(m => m.Groups[1].Value).ToHashSet();

    [GeneratedRegex(@"\{([a-z_]+)\}")]
    private static partial Regex FieldRx();
}

public enum CompanyLetterStatus { Draft, Sent }

/// <summary>A letter from Ecosys to a lead or customer, from a template. Frozen once sent: what the recipient received.</summary>
public class CompanyLetter : Entity
{
    public required string Number { get; set; }
    public required string TemplateKey { get; set; }
    public Guid? LeadId { get; set; }
    /// <summary>The customer organisation it was written to, if any (not a tenant row: the letter is Ecosys's record).</summary>
    public Guid? OrganisationId { get; set; }
    public required string RecipientCompany { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientEmail { get; set; }
    public required string Title { get; set; }
    public required string Body { get; set; }
    public string? Closing { get; set; }
    public string? SignatoryName { get; set; }
    public string? SignatoryTitle { get; set; }
    public string? EmailSubject { get; set; }
    public string? EmailBody { get; set; }
    public CompanyLetterStatus Status { get; set; }
    public DateOnly LetterDate { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? SentBy { get; set; }

    public void EnsureDraft()
    {
        if (Status != CompanyLetterStatus.Draft) throw new DomainException("A sent letter is what the recipient received and can't change. Write a new one.", "LETTER_FROZEN");
    }
}
