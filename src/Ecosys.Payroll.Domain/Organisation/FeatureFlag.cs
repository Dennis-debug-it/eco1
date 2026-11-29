using System.Text;
using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

/// <summary>A change that can be switched on gradually, declared in code by <see cref="FeatureFlagCatalog"/>.</summary>
public sealed record FeatureFlagDefinition(string Key, string Name, string Description, bool DefaultOn);

/// <summary>
/// Every feature flag the code reads. A flag lives here (with what it does when nobody has touched it) so the console can
/// only roll out flags that gate something. Remove a flag here once it is on for everyone and the old path is deleted.
/// </summary>
public static class FeatureFlagCatalog
{
    public const string MpesaPrompt = "mpesa-prompt";

    public static readonly IReadOnlyList<FeatureFlagDefinition> All =
    [
        new(MpesaPrompt, "Pay with M-Pesa prompt",
            "The Pay with M-Pesa button on the Billing page, which sends a payment prompt to the customer's phone. Paying the Paybill directly works either way.",
            DefaultOn: false),
    ];

    public static FeatureFlagDefinition? Find(string key) => All.FirstOrDefault(f => f.Key == key);

    /// <summary>
    /// An organisation's fixed place (0-99) in a flag's rollout. Stable across servers and restarts, and different per
    /// flag, so raising the percentage only ever adds organisations and the same few aren't first for everything.
    /// </summary>
    public static int Bucket(string key, Guid tenantId)
    {
        uint hash = 2166136261; // FNV-1a
        foreach (var b in Encoding.UTF8.GetBytes($"{key}:{tenantId:N}")) { hash ^= b; hash *= 16777619; }
        return (int)(hash % 100);
    }

    public static bool IsOn(FeatureFlagDefinition flag, FeatureFlag? state, Guid tenantId)
    {
        if (state is null) return flag.DefaultOn;
        if (state.RolledBack) return false;
        if (state.ExcludeTenantIds.Contains(tenantId)) return false;
        if (state.IncludeTenantIds.Contains(tenantId)) return true;
        return Bucket(flag.Key, tenantId) < state.Percentage;
    }
}

/// <summary>
/// How far the operator has rolled a flag out. No row: the flag's default. Platform-level.
/// Rolling back switches it off for every organisation at once, keeping the rollout to resume later.
/// </summary>
public class FeatureFlag : Entity
{
    public required string Key { get; set; }
    /// <summary>Share of organisations (0-100) that get it, by <see cref="FeatureFlagCatalog.Bucket"/>.</summary>
    public int Percentage { get; set; }
    /// <summary>Always on for these organisations (e.g. pilots), whatever the percentage.</summary>
    public List<Guid> IncludeTenantIds { get; set; } = [];
    /// <summary>Never on for these organisations.</summary>
    public List<Guid> ExcludeTenantIds { get; set; } = [];
    public bool RolledBack { get; set; }
    public string? RollbackReason { get; set; }
    public DateTimeOffset? RolledBackAt { get; set; }
    public string? RolledBackByName { get; set; }
    public string? ChangedByName { get; set; }
    public DateTimeOffset? ChangedAt { get; set; }
}
