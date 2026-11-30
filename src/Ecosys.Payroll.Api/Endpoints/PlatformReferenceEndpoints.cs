using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Compliance;
using Ecosys.Payroll.Engine.Rules;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record PlatformBankBody(string Code, string Name, string? SwiftCode);
public sealed record PlatformBranchImportBody(string Csv);
public sealed record BankActiveBody(bool Active);
/// <summary><paramref name="Rate"/> as a fraction: 0.16 for 16%.</summary>
public sealed record VatRateBody(decimal Rate, DateOnly EffectiveFrom, string Reason);

/// <summary>
/// Shared reference data every organisation uses: the bank directory. Platform administrators only. Organisations can
/// add or override banks of their own; those stay theirs and aren't shown here.
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapReferenceData(this RouteGroupBuilder g)
    {
        // The console turns tenant isolation off; these turn it back on, because the services rely on it to keep organisations' own rows out.
        // With it on, the operator (signed in to the platform organisation) sees exactly the shared rows.
        g.MapGet("/banks", async (PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            var active = await banks.ListBanksAsync(ct);
            var retired = await db.BankDirectoryBanks.Where(b => b.TenantId == null && !b.IsActive).OrderBy(b => b.Name)
                .Select(b => new DirectoryBank(b.Code, b.Name, b.SwiftCode, true, 0)).ToListAsync(ct);
            return Results.Ok(new { active = active.Where(b => b.IsPlatform), retired });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapGet("/banks/{code}/branches", async (string code, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok((await banks.ListBranchesAsync(code, ct)).Where(b => b.IsPlatform));
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks", async (PlatformBankBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            var row = await banks.UpsertBankAsync(b.Code, b.Name, b.SwiftCode, platform: true, ct);
            return Results.Ok(new { row.Code, row.Name, row.SwiftCode });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks/{code}/active", async (string code, BankActiveBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            await banks.SetBankActiveAsync(code, b.Active, platform: true, ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks/import-branches", async (PlatformBranchImportBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok(await banks.ImportBranchesAsync(b.Csv, platform: true, ct));
        }).Need(PlatformPermissions.ConfigManage);

        // Platform-wide statutory rules: what every organisation's payroll uses unless it has approved its own version.
        // A change is a new dated version, drafted by one administrator and approved by another.
        g.MapGet("/statutory-rules", async (string? jurisdiction, PayrollDbContext db, StatutoryRuleService rules, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            var rows = (await rules.ListAsync(jurisdiction, null, ct)).Where(r => r.TenantId == null).ToList();
            var people = rows.SelectMany(r => new[] { r.CreatedBy, r.ApprovedBy }).Where(x => x is not null).Distinct().ToList();
            var names = await db.Users.IgnoreQueryFilters().Where(u => people.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            // Organisations running their own approved version of a code, so the operator knows who a change won't reach.
            var own = await db.StatutoryRuleVersions.IgnoreQueryFilters().Where(r => r.TenantId != null && !r.IsDeleted && r.ApprovalStatus == RuleApprovalStatus.Approved)
                .GroupBy(r => r.RuleCode).Select(x => new { code = x.Key, organisations = x.Select(r => r.TenantId).Distinct().Count() }).ToDictionaryAsync(x => x.code, x => x.organisations, ct);
            return Results.Ok(rows.Select(r => new
            {
                version = r, draftedBy = r.CreatedBy is { } c ? names.GetValueOrDefault(c) ?? "Seeded rule set" : "Seeded rule set",
                approvedByName = r.ApprovedBy is { } a ? names.GetValueOrDefault(a) : null, organisationsWithOwnVersion = own.GetValueOrDefault(r.RuleCode),
            }));
        }).Need(PlatformPermissions.StatutoryManage);

        g.MapPost("/statutory-rules", async (StatutoryRuleVersionRecord body, PayrollDbContext db, StatutoryRuleService rules, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok(await rules.CreateDraftAsync(body, ct, platform: true));
        }).Need(PlatformPermissions.StatutoryManage);
        g.MapPost("/statutory-rules/{id:guid}/submit", async (Guid id, PayrollDbContext db, StatutoryRuleService rules, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok(await rules.SubmitAsync(id, ct));
        }).Need(PlatformPermissions.StatutoryManage);
        g.MapPost("/statutory-rules/{id:guid}/approve", async (Guid id, RuleDecision? d, PayrollDbContext db, StatutoryRuleService rules, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok(await rules.ApproveAsync(id, d?.Note, ct));
        }).Need(PlatformPermissions.StatutoryApprove);
        g.MapPost("/statutory-rules/{id:guid}/reject", async (Guid id, RuleDecision d, PayrollDbContext db, StatutoryRuleService rules, CancellationToken ct) =>
        {
            using var isolationOn = db.EnforceTenantIsolation();
            return Results.Ok(await rules.RejectAsync(id, d.Note ?? "Rejected", ct));
        }).Need(PlatformPermissions.StatutoryApprove);

        // VAT on subscription invoices, as dated versions. Only future changes can be made or withdrawn.
        g.MapGet("/vat", async (PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var today = BusinessClock.Today();
            var versions = await db.VatRateVersions.OrderByDescending(v => v.EffectiveFrom).ToListAsync(ct);
            return Results.Ok(new
            {
                configured = settings.Baseline.VatRate, current = settings.VatRateOn(today),
                versions = versions.Select(v => new { v.Id, v.Rate, v.EffectiveFrom, v.Reason, v.SetByName, v.CreatedAt, upcoming = v.EffectiveFrom > today }),
            });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/vat", async (VatRateBody b, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            if (b.Rate is < 0 or > 0.5m) throw new DomainException("Enter the rate as a fraction between 0 and 0.5 (0.16 for 16%).", "VALIDATION");
            if (decimal.Round(b.Rate, 4) != b.Rate) throw new DomainException("Use at most four decimal places (0.1650 for 16.5%).", "VALIDATION");
            // From tomorrow at the earliest: invoices may already have been issued today at the current rate.
            if (b.EffectiveFrom <= BusinessClock.Today()) throw new DomainException("A new rate starts tomorrow at the earliest. Rates already in force can't change.", "VALIDATION");
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Give the reason, e.g. the Finance Act that changes it.", "VALIDATION");
            if (await db.VatRateVersions.AnyAsync(v => v.EffectiveFrom == b.EffectiveFrom, ct)) throw new DomainException("A rate already starts on that date. Withdraw it first.", "DUPLICATE");
            var v = new VatRateVersion { Rate = b.Rate, EffectiveFrom = b.EffectiveFrom, Reason = b.Reason.Trim(), SetByName = ctx.UserName };
            db.VatRateVersions.Add(v);
            OperatorAudit(db, ctx, "platform.vat.scheduled", new { v.Rate, v.EffectiveFrom, v.Reason });
            await db.SaveChangesAsync(ct);
            settings.Invalidate();
            return Results.Ok(new { v.Id, v.Rate, v.EffectiveFrom });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapDelete("/vat/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, PlatformSettingsService settings, CancellationToken ct) =>
        {
            var v = await db.VatRateVersions.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(VatRateVersion), id);
            if (v.EffectiveFrom <= BusinessClock.Today()) throw new InvalidStateException("This rate is already in force. Schedule a new rate instead.");
            v.IsDeleted = true; v.DeletedAt = DateTimeOffset.UtcNow;
            OperatorAudit(db, ctx, "platform.vat.withdrawn", new { v.Rate, v.EffectiveFrom });
            await db.SaveChangesAsync(ct);
            settings.Invalidate();
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);
    }
}
