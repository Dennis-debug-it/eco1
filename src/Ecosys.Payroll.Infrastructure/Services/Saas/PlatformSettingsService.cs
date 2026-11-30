using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>Whether maintenance mode is on, and what customers are told.</summary>
public sealed record MaintenanceState(bool On, string? Message, DateTimeOffset? Since);

/// <summary>
/// The SaaS settings in force: the server configuration with the operator's console changes laid over it. Read on almost
/// every request, so the stored row is cached briefly; a change made on another server instance applies within 15 seconds.
/// </summary>
public sealed class PlatformSettingsService(IConfiguration config, IServiceScopeFactory scopes, ILogger<PlatformSettingsService> log)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    private readonly SaasOptions _baseline = SaasOptions.From(config);
    private readonly EmailSettings _emailBaseline = EmailSettings.FromConfig(config);
    private readonly object _gate = new();
    private (PlatformSettings? Row, IReadOnlyList<Domain.Billing.VatRateVersion> Vat, DateTimeOffset At)? _cache;

    /// <summary>The server configuration alone, before console changes.</summary>
    public SaasOptions Baseline => _baseline;

    public SaasOptions Current() => Apply(_baseline, Row(), config) with { VatRate = VatRateOn(Domain.Common.BusinessClock.Today()) };

    /// <summary>The VAT rate in force on <paramref name="day"/>: the latest version starting on or before it, else the configuration's.</summary>
    public decimal VatRateOn(DateOnly day)
    {
        Row();
        var versions = _cache?.Vat ?? [];
        return versions.Where(v => v.EffectiveFrom <= day).OrderByDescending(v => v.EffectiveFrom).Select(v => (decimal?)v.Rate).FirstOrDefault() ?? _baseline.VatRate;
    }

    /// <summary>The server configuration's email settings, before console changes.</summary>
    public EmailSettings EmailBaseline => _emailBaseline;

    /// <summary>Outgoing email settings in force: the configuration with the console's changes over it.</summary>
    public EmailSettings Email() => EmailSettings.Apply(_emailBaseline, Row());

    public MaintenanceState Maintenance()
    {
        var r = Row();
        return r is { MaintenanceMode: true } ? new MaintenanceState(true, r.MaintenanceMessage, r.MaintenanceSince) : new MaintenanceState(false, null, null);
    }

    public IReadOnlySet<string> PausedJobs() => Row()?.PausedJobs?.ToHashSet() ?? [];

    /// <summary>Call after saving a change, so this instance applies it at once.</summary>
    public void Invalidate() { lock (_gate) _cache = null; }

    public static SaasOptions Apply(SaasOptions o, PlatformSettings? r, IConfiguration config)
    {
        if (r is null) return o;
        var applied = o with
        {
            SignupEnabled = r.SignupEnabled ?? o.SignupEnabled,
            RequireEmailVerification = r.RequireEmailVerification ?? o.RequireEmailVerification,
            TrialDays = r.TrialDays ?? o.TrialDays,
            GraceDays = r.GraceDays ?? o.GraceDays,
            InvoiceDueDays = r.InvoiceDueDays ?? o.InvoiceDueDays,
            PaymentReminderDays = r.PaymentReminderDays ?? o.PaymentReminderDays,
            FinalNoticeDays = r.FinalNoticeDays ?? o.FinalNoticeDays,
            DefaultPlan = Text(r.DefaultPlan) ?? o.DefaultPlan,
            SellerName = Text(r.SellerName) ?? o.SellerName,
            SellerTaxPin = Text(r.SellerTaxPin) ?? o.SellerTaxPin,
            SellerAddress = Text(r.SellerAddress) ?? o.SellerAddress,
            PaymentInstructions = Text(r.PaymentInstructions) ?? o.PaymentInstructions,
            SupportEmail = Text(r.SupportEmail) ?? o.SupportEmail,
        };
        // With the shared Ecosys identity provider, accounts are created there: sign-up stays off whatever is stored.
        return config["Auth:Mode"] == "Ecosys" ? applied with { SignupEnabled = false } : applied;
    }

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private PlatformSettings? Row()
    {
        lock (_gate) if (_cache is { } c && DateTimeOffset.UtcNow - c.At < Ttl) return c.Row;
        PlatformSettings? row = null;
        IReadOnlyList<Domain.Billing.VatRateVersion> vat = [];
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
            row = db.PlatformSettings.AsNoTracking().FirstOrDefault(s => s.Id == PlatformSettings.SingletonId);
            vat = db.VatRateVersions.AsNoTracking().ToList();
        }
        catch (Exception ex)
        {
            // Never let a settings read take the service down (e.g. before migrations have run): fall back to the configuration.
            log.LogWarning(ex, "Could not read platform settings; using the server configuration.");
        }
        lock (_gate) _cache = (row, vat, DateTimeOffset.UtcNow);
        return row;
    }
}
