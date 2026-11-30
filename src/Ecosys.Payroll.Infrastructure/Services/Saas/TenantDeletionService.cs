using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;

namespace Ecosys.Payroll.Infrastructure.Services.Saas;

/// <summary>
/// Deletes every record an organisation holds, in one transaction. Built from the database model, so a table added later
/// is included without anyone remembering to add it. Kept: the subscription, its invoices and payments (tax records),
/// and the organisation row itself (name and sign-in code) so those invoices still say who they were for.
/// </summary>
public sealed class TenantDeletionService(PayrollDbContext db)
{
    /// <summary>Tax records the law requires us to keep after the customer's own data is gone.</summary>
    public static readonly Type[] Retained = [typeof(Subscription), typeof(SubscriptionInvoice), typeof(SubscriptionPayment)];

    private sealed record Unit(string Table, string Sql);

    /// <summary>
    /// Deletes the organisation's records. <paramref name="beforeCommit"/> runs inside the same transaction (record the
    /// outcome there), so either everything is deleted and recorded, or nothing is.
    /// </summary>
    public async Task<Dictionary<string, int>> PurgeAsync(Guid tenantId, Func<Dictionary<string, int>, Task> beforeCommit, CancellationToken ct)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // works across every organisation
        var owned = TenantTables().ToList();
        var ownedTypes = owned.Select(o => o.Type).ToHashSet();
        var counts = new Dictionary<string, int>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The audit trail is append-only in the database; this transaction alone may clear this organisation's rows from it.
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('ecosys.purge_tenant', {0}, true)", [tenantId.ToString()], ct);
        // Clear optional links between the organisation's own rows first, so no table waits on another (or on itself).
        foreach (var (type, table, tenantColumn) in owned)
            foreach (var fk in type.GetForeignKeys().Where(f => ownedTypes.Contains(f.PrincipalEntityType) && f.Properties.All(p => p.IsNullable)))
            {
                var cols = fk.Properties.Select(p => Q(p.GetColumnName())).ToList();
                // Identifiers come from the model and are quoted; the organisation id is a parameter.
                var sql = $"UPDATE {table} SET {string.Join(", ", cols.Select(c => $"{c} = NULL"))} WHERE {tenantColumn} = {{0}} AND {cols[0]} IS NOT NULL";
                await db.Database.ExecuteSqlRawAsync(sql, [tenantId], ct);
            }

        // Then delete. Required links decide the order; try each table and come back to the ones still referenced.
        var units = owned.Select(o => new Unit(o.Table, $"DELETE FROM {o.Table} WHERE {o.TenantColumn} = {{0}}")).Concat(ChildTablesWithoutTenant(ownedTypes)).ToList();
        while (units.Count > 0)
        {
            var progressed = false;
            foreach (var u in units.ToList())
            {
                await tx.CreateSavepointAsync("unit", ct);
                try
                {
                    var n = await db.Database.ExecuteSqlRawAsync(u.Sql, [tenantId], ct);
                    await tx.ReleaseSavepointAsync("unit", ct);
                    counts[u.Table] = counts.GetValueOrDefault(u.Table) + n;
                    units.Remove(u);
                    progressed = true;
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
                {
                    await tx.RollbackToSavepointAsync("unit", ct);
                }
            }
            if (!progressed) throw new InvalidOperationException($"Couldn't delete {string.Join(", ", units.Select(u => u.Table))}: something outside the organisation still refers to them.");
        }
        var deleted = counts.Where(c => c.Value > 0).OrderBy(c => c.Key).ToDictionary(c => c.Key, c => c.Value);
        await beforeCommit(deleted);
        await tx.CommitAsync(ct);
        return deleted;
    }

    /// <summary>Every table with a tenant column, except what is kept. One entry per table (types sharing a table appear once).</summary>
    private IEnumerable<(IEntityType Type, string Table, string TenantColumn)> TenantTables() =>
        db.Model.GetEntityTypes()
            .Where(e => e.GetTableName() is not null && !e.IsOwned() && e.FindProperty("TenantId") is not null && !Retained.Contains(e.ClrType) && e.BaseType is null)
            .Select(e => (e, Table(e), Q(e.FindProperty("TenantId")!.GetColumnName())))
            .GroupBy(x => x.Item2).Select(g => g.First());

    /// <summary>Tables without a tenant column whose rows hang off the organisation's rows: deleted through their parent.</summary>
    private IEnumerable<Unit> ChildTablesWithoutTenant(HashSet<IEntityType> owned)
    {
        foreach (var e in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null && !e.IsOwned() && e.FindProperty("TenantId") is null && e.BaseType is null))
            foreach (var fk in e.GetForeignKeys().Where(f => owned.Contains(f.PrincipalEntityType) && f.Properties.Count == 1))
            {
                var parent = fk.PrincipalEntityType;
                yield return new Unit(Table(e), $"DELETE FROM {Table(e)} WHERE {Q(fk.Properties[0].GetColumnName())} IN (SELECT {Q(fk.PrincipalKey.Properties[0].GetColumnName())} FROM {Table(parent)} WHERE {Q(parent.FindProperty("TenantId")!.GetColumnName())} = {{0}})");
            }
    }

    private static string Table(IEntityType e) => e.GetSchema() is { } s ? $"{Q(s)}.{Q(e.GetTableName()!)}" : Q(e.GetTableName()!);
    private static string Q(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
