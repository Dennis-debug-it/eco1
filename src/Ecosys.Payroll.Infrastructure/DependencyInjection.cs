using Ecosys.Payroll.Engine;
using Ecosys.Payroll.Engine.Jurisdictions.Kenya;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Kerberos/GSS transport encryption is off unless explicitly requested: TLS (SSL Mode) is the supported
    /// encryption, and probing GSS needs libgssapi, which slim container images don't ship.
    /// </summary>
    public static string PayrollConnectionString(IConfiguration config)
    {
        var raw = config.GetConnectionString("Payroll") ?? throw new InvalidOperationException("ConnectionStrings:Payroll is not configured.");
        var b = new Npgsql.NpgsqlConnectionStringBuilder(raw);
        if (!raw.Contains("gss", StringComparison.OrdinalIgnoreCase)) b.GssEncryptionMode = Npgsql.GssEncryptionMode.Disable;
        return b.ConnectionString;
    }

    public static IServiceCollection AddPayrollInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(FieldEncryptor.FromConfiguration(config));
        services.AddScoped<EncryptionRotation>();

        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        services.AddDbContext<PayrollDbContext>((sp, o) =>
        {
            o.UseNpgsql(PayrollConnectionString(config), npg => npg.MigrationsHistoryTable("__ef_migrations", "payroll"))
             .UseSnakeCaseNamingConvention()
             .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, EncryptorModelCacheKeyFactory>();
        });

        services.AddSingleton<IPayrollCalculator, KenyaPayrollCalculator>();
        services.AddSingleton<PayrollCalculatorRegistry>();

        services.AddScoped<AuditService>();
        services.AddScoped<StatutoryRuleService>();
        services.AddScoped<StatutoryVerificationService>();
        services.AddScoped<PayrollInputAssembler>();
        services.AddScoped<JournalBuilder>();
        services.AddScoped<PayrollRunService>();
        services.AddScoped<Documents.PayslipPdfService>();
        services.AddScoped<Services.Returns.NssfReturnService>();
        services.AddScoped<Services.Returns.PayeReturnService>();
        services.AddScoped<Services.Accounting.JournalExportService>();
        services.AddScoped<Services.Integration.ApiKeyService>();
        services.AddScoped<Services.Integration.WebhookService>();
        services.AddSingleton<Services.Integration.IWebhookSender, Services.Integration.HttpWebhookSender>();
        services.AddSingleton<Services.Integration.WebhookDispatcher>();
        if (config.GetValue("Integrations:WebhooksEnabled", true)) services.AddHostedService(sp => sp.GetRequiredService<Services.Integration.WebhookDispatcher>());
        services.AddScoped<Services.Migration.CompanyExportService>();
        services.AddScoped<Services.Migration.MigrationGuard>();
        services.AddScoped<Services.Migration.MigrationModeService>();
        services.AddScoped<Services.Migration.MigrationImportService>();
        services.AddScoped<Services.Migration.EmployeeImporter>();
        services.AddScoped<Services.Migration.OpeningBalanceImporter>();
        services.AddScoped<Services.Migration.YearToDateImporter>();
        services.AddScoped<ReportingService>();
        services.AddScoped<DemoDataSeeder>();
        services.AddScoped<NotificationService>();
        services.AddScoped<OneTimeCodes>();
        services.AddScoped<BankDirectoryService>();
        services.AddScoped<LeaveBalanceService>();
        services.AddScoped<PayslipFacts>();
        services.AddMemoryCache();
        services.AddScoped<LetterheadService>();
        services.AddScoped<Services.Hr.HrAccess>();
        services.AddScoped<Services.Hr.FileStore>();
        services.AddScoped<Services.Hr.WorkCalendar>();
        services.AddScoped<Services.Hr.SystemComponents>();
        services.AddScoped<Services.Hr.LeaveService>();
        services.AddScoped<Services.Hr.SeparationService>();
        services.AddScoped<Services.Hr.PerformanceService>();
        services.AddScoped<Services.Hr.LearningService>();
        services.AddScoped<Services.Hr.DependantService>();
        services.AddScoped<Services.Hr.OfferLetterService>();
        services.AddScoped<Services.Hr.CandidateEmailService>();
        services.AddScoped<Services.Hr.ContractService>();
        services.AddScoped<Services.Hr.HrOperationsService>();
        services.AddScoped<Services.Hr.InternalMoveService>();
        services.AddScoped<DataProtectionService>();
        services.AddScoped<Seed.TenantProvisioner>();
        services.AddScoped<Seed.PlatformAdminProvisioner>();
        services.AddScoped<Services.Saas.SubscriptionService>();
        services.AddScoped<Services.Saas.BillingService>();
        var saas = Services.Saas.SaasOptions.From(config);
        // The settings in force: configuration plus the operator's console changes, read per request.
        services.AddSingleton<Services.Saas.PlatformSettingsService>();
        services.AddSingleton<Services.FeatureFlags>();
        services.AddSingleton<JobMonitor>();
        services.AddSingleton<RequestMetrics>();
        services.AddSingleton<Services.Saas.ApiCallMeter>();
        services.AddScoped<Services.Saas.UsageService>();
        services.AddScoped<Services.Saas.TenantDeletionService>();
        services.AddSingleton(Services.Saas.MpesaOptions.From(config));
        services.AddHttpClient<Services.Saas.IMpesaClient, Services.Saas.DarajaClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<Services.Saas.MpesaService>();
        services.AddScoped<Services.Saas.CrmMailer>();
        var captcha = Security.CaptchaOptions.From(config);
        services.AddSingleton(captcha);
        if (captcha.Enabled) services.AddHttpClient<Security.ICaptchaVerifier, Security.TurnstileVerifier>(c => c.Timeout = TimeSpan.FromSeconds(10));
        else services.AddSingleton<Security.ICaptchaVerifier, Security.NoCaptcha>();
        services.AddSingleton<EmailTemplateService>();
        services.AddScoped<Services.Saas.PlatformDocumentService>();
        if (config.GetValue("Usage:Enabled", true)) services.AddHostedService<Services.Saas.UsageJob>();
        services.AddSingleton(Services.Saas.AlertThresholds.From(config));
        services.AddScoped<Services.Saas.ActivityAlertService>();
        if (config.GetValue("Alerts:Enabled", true)) services.AddHostedService<Services.Saas.ActivityAlertJob>();
        services.AddScoped(sp => sp.GetRequiredService<Services.Saas.PlatformSettingsService>().Current());
        if (saas.Enabled && config.GetValue("Saas:BillingJobEnabled", true)) services.AddHostedService<Services.Saas.BillingJob>();
        services.AddSingleton<Services.Hr.HrReminderJob>();
        if (config.GetValue("Notifications:Enabled", true)) services.AddHostedService(sp => sp.GetRequiredService<Services.Hr.HrReminderJob>());
        services.AddSingleton<Services.Hr.ScheduledMoveJob>();
        if (config.GetValue("Hr:ScheduledMovesEnabled", true)) services.AddHostedService(sp => sp.GetRequiredService<Services.Hr.ScheduledMoveJob>());
        services.AddSingleton(TimeProvider.System);
        // Email goes through SMTP when it is set up (console or configuration); the rest through the configured provider.
        if (config["Notifications:Provider"] == "Ecosys")
            services.AddHttpClient<EcosysNotificationSender>(c =>
            {
                c.BaseAddress = new Uri((config["Notifications:Ecosys:BaseUrl"] ?? throw new InvalidOperationException("Notifications:Ecosys:BaseUrl is required.")).TrimEnd('/') + "/");
                c.Timeout = TimeSpan.FromSeconds(15);
            });
        services.AddScoped<LogNotificationSender>();
        services.AddSingleton<SmtpEmailSender>();
        services.AddScoped<INotificationSender, RoutingNotificationSender>();
        services.AddSingleton<NotificationDispatcher>();
        if (config.GetValue("Notifications:Enabled", true)) services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
        services.AddScoped<AuditIntegrity>();
        if (config.GetValue("Audit:SealJobEnabled", true)) services.AddHostedService<AuditSealJob>();
        return services;
    }
}
