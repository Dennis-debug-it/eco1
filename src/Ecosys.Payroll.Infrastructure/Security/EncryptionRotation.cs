using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ecosys.Payroll.Infrastructure.Security;

/// <summary>
/// EF caches one model per context type, and the model holds the encryption converters. Keying the cache on the keyring
/// means a process (or a test) with a different keyring builds its own model instead of reusing another keyring's.
/// </summary>
public sealed class EncryptorModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        context is PayrollDbContext p ? (context.GetType(), p.Encryptor, designTime) : (object)(context.GetType(), designTime);
}

/// <summary>One encrypted column and how many values are not yet under the current key.</summary>
public sealed record EncryptedColumn(string Table, string Column, int Stale);

/// <summary>
/// Key rotation (DATA-01). After a new key version is configured and made current, <see cref="RotateAsync"/> rewrites every
/// encrypted column of every row under it (legacy plaintext included), then <see cref="StaleAsync"/> confirms nothing is
/// left on an old key, so the old key can be removed from configuration. Safe to re-run; runs from the
/// <c>rotate-encryption</c> command.
/// </summary>
public sealed class EncryptionRotation(PayrollDbContext db, FieldEncryptor encryptor)
{
    private const int Batch = 500;

    private IEnumerable<(IEntityType Type, List<IProperty> Columns)> EncryptedTypes() =>
        db.Model.GetEntityTypes().Where(t => !t.IsOwned() && t.FindPrimaryKey()?.Properties is [{ Name: "Id" }])
            .Select(t => (t, t.GetDeclaredProperties().Where(p => p.GetValueConverter() is IEncryptedConverter).ToList()))
            .Where(x => x.Item2.Count > 0);

    /// <summary>Values per column not stored under the current key (old key versions and plaintext).</summary>
    public async Task<List<EncryptedColumn>> StaleAsync(CancellationToken ct = default)
    {
        var current = $"enc:v{encryptor.CurrentVersion}:%";
        var result = new List<EncryptedColumn>();
        foreach (var (type, columns) in EncryptedTypes())
        {
            var table = StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema());
            foreach (var p in columns)
            {
                var column = p.GetColumnName(table)!;
                // Identifiers come from the EF model, not from input; the pattern is a parameter.
                var from = table.Schema is null ? Quote(table.Name) : $"{Quote(table.Schema)}.{Quote(table.Name)}";
                var sql = $"SELECT count(*)::int AS \"Value\" FROM {from} WHERE {Quote(column)} IS NOT NULL AND {Quote(column)} NOT LIKE {{0}}";
                var stale = await db.Database.SqlQueryRaw<int>(sql, current).SingleAsync(ct);
                result.Add(new EncryptedColumn(table.Name, column, stale));
            }
        }
        return result;
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    /// <summary>Re-encrypts every encrypted value under the current key. Returns rows rewritten per table.</summary>
    public async Task<Dictionary<string, int>> RotateAsync(CancellationToken ct = default)
    {
        using var isolationOff = db.SuppressTenantIsolation(); // every organisation's rows
        var counts = new Dictionary<string, int>();
        var method = typeof(EncryptionRotation).GetMethod(nameof(RotateTypeAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var (type, columns) in EncryptedTypes())
            counts[type.GetTableName()!] = await (Task<int>)method.MakeGenericMethod(type.ClrType).Invoke(this, [columns.Select(c => c.Name).ToList(), ct])!;
        return counts;
    }

    private async Task<int> RotateTypeAsync<T>(List<string> columns, CancellationToken ct) where T : class
    {
        var rows = 0;
        for (var page = 0; ; page++)
        {
            // Read through the converters (decrypting with whichever key each value used), then write each value back as a
            // parameter, which the converter encrypts with the current key. Direct updates: no audit-timestamp churn.
            var batch = await db.Set<T>().IgnoreQueryFilters().AsNoTracking().OrderBy(e => EF.Property<Guid>(e, "Id")).Skip(page * Batch).Take(Batch)
                .Select(e => new { Id = EF.Property<Guid>(e, "Id"), Entity = e }).ToListAsync(ct);
            foreach (var row in batch)
            {
                var entry = db.Entry(row.Entity);
                var values = columns.ToDictionary(c => c, c => (string?)entry.Property(c).CurrentValue);
                await db.Set<T>().IgnoreQueryFilters().Where(e => EF.Property<Guid>(e, "Id") == row.Id).ExecuteUpdateAsync(s =>
                {
                    foreach (var c in columns) { var name = c; var value = values[c]; s.SetProperty(e => EF.Property<string?>(e, name), value); }
                }, ct);
                rows++;
            }
            db.ChangeTracker.Clear();
            if (batch.Count < Batch) return rows;
        }
    }
}
