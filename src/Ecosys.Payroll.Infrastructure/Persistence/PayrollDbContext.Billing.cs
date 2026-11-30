using Ecosys.Payroll.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Infrastructure.Persistence;

public partial class PayrollDbContext
{
    public const string InvoiceNumberSequence = "subscription_invoice_number";
    public const string TicketNumberSequence = "support_ticket_number";
    public const string QuotationNumberSequence = "quotation_number";
    public const string ExpenseNumberSequence = "platform_expense_number";
    public const string LetterNumberSequence = "company_letter_number";

    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<SubscriptionInvoice> SubscriptionInvoices => Set<SubscriptionInvoice>();
    public DbSet<SubscriptionPayment> SubscriptionPayments => Set<SubscriptionPayment>();
    public DbSet<TenantFeatureOverride> TenantFeatureOverrides => Set<TenantFeatureOverride>();
    public DbSet<Domain.Organisation.PlatformSettings> PlatformSettings => Set<Domain.Organisation.PlatformSettings>();
    public DbSet<VatRateVersion> VatRateVersions => Set<VatRateVersion>();
    public DbSet<Domain.Identity.SupportAccessGrant> SupportAccessGrants => Set<Domain.Identity.SupportAccessGrant>();
    public DbSet<Domain.Organisation.Announcement> Announcements => Set<Domain.Organisation.Announcement>();
    public DbSet<Domain.Organisation.PlatformAlert> PlatformAlerts => Set<Domain.Organisation.PlatformAlert>();
    public DbSet<Domain.Organisation.FeatureFlag> FeatureFlags => Set<Domain.Organisation.FeatureFlag>();
    public DbSet<TenantUsageSnapshot> TenantUsageSnapshots => Set<TenantUsageSnapshot>();
    public DbSet<ApiCallCount> ApiCallCounts => Set<ApiCallCount>();
    public DbSet<Domain.Identity.SupportTicket> SupportTickets => Set<Domain.Identity.SupportTicket>();
    public DbSet<Domain.Organisation.DeletionRequest> DeletionRequests => Set<Domain.Organisation.DeletionRequest>();
    public DbSet<MpesaTransaction> MpesaTransactions => Set<MpesaTransaction>();
    public DbSet<Domain.Organisation.RestoreRequest> RestoreRequests => Set<Domain.Organisation.RestoreRequest>();
    public DbSet<Domain.Identity.SupportTicketMessage> SupportTicketMessages => Set<Domain.Identity.SupportTicketMessage>();
    public DbSet<Domain.Organisation.PlatformEmailTemplate> PlatformEmailTemplates => Set<Domain.Organisation.PlatformEmailTemplate>();
    public DbSet<Domain.Organisation.TenantEmailTemplate> TenantEmailTemplates => Set<Domain.Organisation.TenantEmailTemplate>();
    public DbSet<Domain.Organisation.TenantEmailSettings> TenantEmailSettings => Set<Domain.Organisation.TenantEmailSettings>();
    public DbSet<Domain.Organisation.PlatformBrand> PlatformBrands => Set<Domain.Organisation.PlatformBrand>();
    public DbSet<Domain.Organisation.DocumentTemplate> DocumentTemplates => Set<Domain.Organisation.DocumentTemplate>();
    public DbSet<Domain.Organisation.CompanyLetter> CompanyLetters => Set<Domain.Organisation.CompanyLetter>();
    public DbSet<PlatformExpense> PlatformExpenses => Set<PlatformExpense>();
    public DbSet<Domain.Organisation.Lead> Leads => Set<Domain.Organisation.Lead>();
    public DbSet<Domain.Organisation.LeadActivity> LeadActivities => Set<Domain.Organisation.LeadActivity>();
    public DbSet<Domain.Organisation.Quotation> Quotations => Set<Domain.Organisation.Quotation>();
    public DbSet<Domain.Organisation.AnnouncementDismissal> AnnouncementDismissals => Set<Domain.Organisation.AnnouncementDismissal>();

    private void ConfigureBilling(ModelBuilder b)
    {
        b.HasSequence<long>(InvoiceNumberSequence).StartsAt(1001);
        b.HasSequence<long>(TicketNumberSequence).StartsAt(1001);
        b.HasSequence<long>(QuotationNumberSequence).StartsAt(1001);
        b.HasSequence<long>(ExpenseNumberSequence).StartsAt(1001);
        b.HasSequence<long>(LetterNumberSequence).StartsAt(1001);
        // Ecosys's own document design and letters: platform-level.
        b.Entity<Domain.Organisation.PlatformBrand>(e => e.HasQueryFilter(x => !x.IsDeleted));
        b.Entity<Domain.Organisation.DocumentTemplate>(e => { e.HasQueryFilter(x => !x.IsDeleted); e.HasIndex(x => x.Key).IsUnique().HasFilter("is_deleted = false"); });
        b.Entity<Domain.Organisation.CompanyLetter>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => x.Number).IsUnique();
            e.HasIndex(x => x.LeadId);
            e.Property(x => x.RecipientEmail).HasConversion(encryptor.Converter());
        });
        // Ecosys's own expenses: platform-level.
        b.Entity<PlatformExpense>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => x.Number).IsUnique();
            e.HasIndex(x => new { x.Status, x.Date });
        });
        b.Entity<Domain.Organisation.PlatformEmailTemplate>(e => { e.HasQueryFilter(x => !x.IsDeleted); e.HasIndex(x => x.Key).IsUnique().HasFilter("is_deleted = false"); });
        TenantEntity<Domain.Organisation.TenantEmailTemplate>(b, e => e.HasIndex(x => new { x.TenantId, x.Key }).IsUnique().HasFilter("is_deleted = false"));
        TenantEntity<Domain.Organisation.TenantEmailSettings>(b, e =>
        {
            e.HasIndex(x => x.TenantId).IsUnique();
            e.Property(x => x.SmtpPassword).HasConversion(encryptor.Converter());
        });
        // The operator's sales pipeline: platform-level, not any organisation's records.
        b.Entity<Domain.Organisation.Lead>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.Property(x => x.Email).HasConversion(encryptor.Converter());
            e.Property(x => x.Phone).HasConversion(encryptor.Converter());
            e.Property(x => x.EstimatedMonthlyValue).HasPrecision(18, 2);
            e.HasIndex(x => new { x.Stage, x.NextFollowUpOn });
            e.HasIndex(x => x.OwnerId);
        });
        b.Entity<Domain.Organisation.LeadActivity>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => new { x.LeadId, x.OccurredAt });
            e.HasOne<Domain.Organisation.Lead>().WithMany().HasForeignKey(x => x.LeadId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<Domain.Organisation.Quotation>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => new { x.Number, x.Revision }).IsUnique(); // a revision keeps its quotation's number
            e.HasIndex(x => new { x.LeadId, x.Status });
            e.Property(x => x.CustomerEmail).HasConversion(encryptor.Converter());
            e.Property(x => x.Lines).HasColumnType("jsonb").HasConversion(JsonConverter(() => new List<Domain.Organisation.QuotationLine>()), JsonComparer<List<Domain.Organisation.QuotationLine>>());
            e.Property(x => x.VatRate).HasPrecision(6, 4);
            e.HasOne<Domain.Organisation.Lead>().WithMany().HasForeignKey(x => x.LeadId).OnDelete(DeleteBehavior.Restrict);
        });
        TenantEntity<Domain.Identity.SupportTicket>(b, e => { e.HasIndex(x => x.Number).IsUnique(); e.HasIndex(x => new { x.Status, x.LastActivityAt }); e.HasIndex(x => x.AssignedToId); });
        TenantEntity<Domain.Identity.SupportTicketMessage>(b, e => e.HasIndex(x => x.TicketId));

        // Platform price list: readable by every tenant (sign-up, plan changes), written only by the operator.
        b.Entity<Plan>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Features).HasColumnType("jsonb");
            e.Property(x => x.UsagePrices).HasColumnType("jsonb").HasConversion(JsonConverter(() => new List<UsagePrice>()), JsonComparer<List<UsagePrice>>()).HasDefaultValueSql("'[]'::jsonb");
            e.Property(x => x.QuarterlyDiscountPercent).HasPrecision(5, 2);
            e.Property(x => x.AnnualDiscountPercent).HasPrecision(5, 2);
            e.HasQueryFilter(x => !x.IsDeleted);
        });
        TenantEntity<Subscription>(b, e =>
        {
            e.HasIndex(x => x.TenantId).IsUnique();
            e.HasIndex(x => x.Status);
            e.HasOne<Plan>().WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.IsReadOnly);
            e.Ignore(x => x.PaidThrough);
        });
        TenantEntity<SubscriptionInvoice>(b, e =>
        {
            e.HasIndex(x => x.Number).IsUnique();
            // One invoice per kind per period: a term's up-front invoice and its first month's arrears invoice share a start date.
            e.HasIndex(x => new { x.SubscriptionId, x.PeriodStart, x.Kind }).IsUnique();
            e.HasIndex(x => new { x.Status, x.DueOn });
            e.Property(x => x.Lines).HasColumnType("jsonb").HasConversion(JsonConverter(() => new List<InvoiceLine>()), JsonComparer<List<InvoiceLine>>());
            e.HasOne<Subscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.Balance);
        });
        TenantEntity<TenantFeatureOverride>(b, e => e.HasIndex(x => new { x.TenantId, x.Feature }).IsUnique());
        TenantEntity<Domain.Identity.SupportAccessGrant>(b, e => { e.HasIndex(x => new { x.TenantId, x.Status }); e.HasIndex(x => x.OperatorUserId); });
        b.Entity<VatRateVersion>(e =>
        {
            e.HasIndex(x => x.EffectiveFrom).IsUnique().HasFilter("is_deleted = false"); // a withdrawn rate frees its date
            e.Property(x => x.Rate).HasPrecision(6, 4);
            e.HasQueryFilter(x => !x.IsDeleted);
        });
        b.Entity<Domain.Organisation.Announcement>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.Property(x => x.PlanCodes).HasColumnType("jsonb");
            e.Property(x => x.TenantIds).HasColumnType("jsonb");
            e.HasIndex(x => new { x.Status, x.StartsAt });
        });
        b.Entity<Domain.Organisation.FeatureFlag>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => x.Key).IsUnique();
            e.Property(x => x.IncludeTenantIds).HasColumnType("jsonb");
            e.Property(x => x.ExcludeTenantIds).HasColumnType("jsonb");
        });
        b.Entity<Domain.Organisation.PlatformAlert>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => new { x.AcknowledgedAt, x.LastSeenAt });
        });
        TenantEntity<TenantUsageSnapshot>(b, e => { e.HasIndex(x => new { x.TenantId, x.Day }).IsUnique(); e.HasIndex(x => x.Day); });
        TenantEntity<ApiCallCount>(b, e => e.HasIndex(x => new { x.TenantId, x.Day }).IsUnique());
        TenantEntity<Domain.Organisation.AnnouncementDismissal>(b, e => e.HasIndex(x => new { x.UserId, x.AnnouncementId }).IsUnique());
        b.Entity<MpesaTransaction>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.HasIndex(x => x.Receipt).IsUnique().HasFilter("receipt IS NOT NULL"); // each M-Pesa payment is recorded once
            e.HasIndex(x => x.CheckoutRequestId);
            e.HasIndex(x => new { x.Status, x.CreatedAt });
        });
        b.Entity<Domain.Organisation.DeletionRequest>(e => { e.HasQueryFilter(x => !x.IsDeleted); e.HasIndex(x => x.OrganisationId); });
        b.Entity<Domain.Organisation.RestoreRequest>(e => { e.HasQueryFilter(x => !x.IsDeleted); e.HasIndex(x => x.OrganisationId); });
        // Platform-level, one row: not a tenant's record.
        b.Entity<Domain.Organisation.PlatformSettings>(e =>
        {
            e.HasQueryFilter(x => !x.IsDeleted);
            e.Property(x => x.PausedJobs).HasColumnType("jsonb");
            e.Property(x => x.SmtpPassword).HasConversion(encryptor.Converter());
        });
        TenantEntity<SubscriptionPayment>(b, e =>
        {
            e.HasIndex(x => x.InvoiceId);
            e.HasIndex(x => x.Reference);
            e.HasOne<SubscriptionInvoice>().WithMany().HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>Next letter number, e.g. L-001001.</summary>
    public async Task<string> NextLetterNumberAsync(CancellationToken ct) =>
        $"L-{await Database.SqlQueryRaw<long>($"SELECT nextval('{LetterNumberSequence}') AS \"Value\"").SingleAsync(ct):000000}";

    /// <summary>Next expense number, e.g. EXP-001001.</summary>
    public async Task<string> NextExpenseNumberAsync(CancellationToken ct) =>
        $"EXP-{await Database.SqlQueryRaw<long>($"SELECT nextval('{ExpenseNumberSequence}') AS \"Value\"").SingleAsync(ct):000000}";

    /// <summary>Next quotation number, e.g. Q-001001.</summary>
    public async Task<string> NextQuotationNumberAsync(CancellationToken ct) =>
        $"Q-{await Database.SqlQueryRaw<long>($"SELECT nextval('{QuotationNumberSequence}') AS \"Value\"").SingleAsync(ct):000000}";

    /// <summary>Next platform-wide ticket number, e.g. T-001001.</summary>
    public async Task<string> NextTicketNumberAsync(CancellationToken ct) =>
        $"T-{await Database.SqlQueryRaw<long>($"SELECT nextval('{TicketNumberSequence}') AS \"Value\"").SingleAsync(ct):000000}";

    /// <summary>Next platform-wide invoice number, e.g. INV-001001. Gap-free numbering is not guaranteed (a rolled-back issue skips one).</summary>
    public async Task<string> NextInvoiceNumberAsync(CancellationToken ct) =>
        $"INV-{await Database.SqlQueryRaw<long>($"SELECT nextval('{InvoiceNumberSequence}') AS \"Value\"").SingleAsync(ct):000000}";
}
