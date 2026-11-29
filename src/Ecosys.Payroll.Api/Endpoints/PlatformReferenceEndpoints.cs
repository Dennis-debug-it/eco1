using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record PlatformBankBody(string Code, string Name, string? SwiftCode);
public sealed record PlatformBranchImportBody(string Csv);
public sealed record BankActiveBody(bool Active);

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
    }
}
