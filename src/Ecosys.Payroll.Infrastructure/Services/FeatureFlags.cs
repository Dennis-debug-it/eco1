using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>
/// Which feature flags are on for an organisation. Flag states are cached for 15 seconds per server, so a rollout
/// change or a rollback reaches every server within that time. Call <see cref="Invalidate"/> after a change.
/// </summary>
public sealed class FeatureFlags(IServiceScopeFactory scopes)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    private readonly Lock _gate = new();
    private (Dictionary<string, FeatureFlag> States, DateTimeOffset At)? _cache;

    public void Invalidate() { lock (_gate) _cache = null; }

    public async Task<IReadOnlyDictionary<string, FeatureFlag>> StatesAsync(CancellationToken ct = default)
    {
        lock (_gate) if (_cache is { } c && DateTimeOffset.UtcNow - c.At < Ttl) return c.States;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
        var states = await db.FeatureFlags.AsNoTracking().ToDictionaryAsync(f => f.Key, ct);
        lock (_gate) _cache = (states, DateTimeOffset.UtcNow);
        return states;
    }

    public async Task<bool> IsOnAsync(string key, Guid tenantId, CancellationToken ct = default)
    {
        var flag = FeatureFlagCatalog.Find(key) ?? throw new ArgumentException($"Unknown feature flag '{key}': declare it in FeatureFlagCatalog.", nameof(key));
        return FeatureFlagCatalog.IsOn(flag, (await StatesAsync(ct)).GetValueOrDefault(key), tenantId);
    }

    /// <summary>The keys of every flag on for this organisation, for the web app.</summary>
    public async Task<List<string>> OnForAsync(Guid tenantId, CancellationToken ct = default)
    {
        var states = await StatesAsync(ct);
        return FeatureFlagCatalog.All.Where(f => FeatureFlagCatalog.IsOn(f, states.GetValueOrDefault(f.Key), tenantId)).Select(f => f.Key).ToList();
    }
}
