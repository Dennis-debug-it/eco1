using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Key rotation over the real database: to a new key and back again, losing nothing (DATA-01).</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class EncryptionRotationTests(PayrollApiFixture app)
{
    private PayrollDbContext Context(FieldEncryptor ring) => new(new DbContextOptionsBuilder<PayrollDbContext>()
        .UseNpgsql(app.ConnectionString, npg => npg.MigrationsHistoryTable("__ef_migrations", "payroll")).UseSnakeCaseNamingConvention()
        .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, EncryptorModelCacheKeyFactory>().Options,
        new TenantContext(), ring);

    private static async Task<List<string?>> NationalIdsAsync(PayrollDbContext db) =>
        await db.Employees.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => e.NationalId).ToListAsync();

    [Fact]
    public async Task Rotating_to_a_new_key_and_back_keeps_every_value()
    {
        var k1 = app.Services.GetRequiredService<IConfiguration>()["Payroll:Encryption:Key"]!;
        var k2 = FieldEncryptor.GenerateKey();
        var forward = new FieldEncryptor(new Dictionary<int, string> { [1] = k1, [2] = k2 }, 2);
        var back = new FieldEncryptor(new Dictionary<int, string> { [1] = k1, [2] = k2 }, 1);

        await using var before = Context(new FieldEncryptor(k1));
        var ids = await NationalIdsAsync(before);
        Assert.Contains(ids, v => v is not null);

        try
        {
            await using var db = Context(forward);
            var rotation = new EncryptionRotation(db, forward);
            Assert.Contains(await rotation.StaleAsync(), c => c.Stale > 0); // everything is on key 1
            var rewritten = await rotation.RotateAsync();
            Assert.True(rewritten["employees"] > 0);
            Assert.All(await rotation.StaleAsync(), c => Assert.Equal(0, c.Stale));
            Assert.Equal(ids, await NationalIdsAsync(db));
            // The raw column now carries key 2.
            Assert.StartsWith("enc:v2:", await db.Database.SqlQueryRaw<string>("SELECT national_id AS \"Value\" FROM employees WHERE national_id IS NOT NULL LIMIT 1").SingleAsync());
        }
        finally
        {
            // Put the shared test database back on the key the rest of the suite uses.
            await using var db = Context(back);
            var rotation = new EncryptionRotation(db, back);
            await rotation.RotateAsync();
            Assert.All(await rotation.StaleAsync(), c => Assert.Equal(0, c.Stale));
        }
        await using var after = Context(new FieldEncryptor(k1));
        Assert.Equal(ids, await NationalIdsAsync(after));
    }
}
