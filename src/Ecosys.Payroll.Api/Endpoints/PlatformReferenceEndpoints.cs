using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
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
        // The console turns the tenant filter off; the directory service relies on it to keep organisations' own rows out.
        // With it on, the operator (signed in to the platform organisation) sees exactly the shared rows.
        g.MapGet("/banks", async (PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            db.IgnoreTenantFilter = false;
            var active = await banks.ListBanksAsync(ct);
            var retired = await db.BankDirectoryBanks.Where(b => b.TenantId == null && !b.IsActive).OrderBy(b => b.Name)
                .Select(b => new DirectoryBank(b.Code, b.Name, b.SwiftCode, true, 0)).ToListAsync(ct);
            return Results.Ok(new { active = active.Where(b => b.IsPlatform), retired });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapGet("/banks/{code}/branches", async (string code, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            db.IgnoreTenantFilter = false;
            return Results.Ok((await banks.ListBranchesAsync(code, ct)).Where(b => b.IsPlatform));
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks", async (PlatformBankBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            db.IgnoreTenantFilter = false;
            var row = await banks.UpsertBankAsync(b.Code, b.Name, b.SwiftCode, platform: true, ct);
            return Results.Ok(new { row.Code, row.Name, row.SwiftCode });
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks/{code}/active", async (string code, BankActiveBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            db.IgnoreTenantFilter = false;
            await banks.SetBankActiveAsync(code, b.Active, platform: true, ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);

        g.MapPost("/banks/import-branches", async (PlatformBranchImportBody b, PayrollDbContext db, BankDirectoryService banks, CancellationToken ct) =>
        {
            db.IgnoreTenantFilter = false;
            return Results.Ok(await banks.ImportBranchesAsync(b.Csv, platform: true, ct));
        }).Need(PlatformPermissions.ConfigManage);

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
