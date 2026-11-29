using Ecosys.Payroll.Domain.Organisation;

namespace Ecosys.Payroll.Tests.Engine;

public class FeatureFlagTests
{
    private static readonly FeatureFlagDefinition Flag = new("test-flag", "Test", "A flag for tests", DefaultOn: false);
    private static readonly List<Guid> Orgs = Enumerable.Range(0, 2_000).Select(_ => Guid.NewGuid()).ToList();

    [Fact]
    public void Rollout_percentages_pick_a_stable_share_and_only_ever_add_organisations()
    {
        var onAt = new Dictionary<int, HashSet<Guid>>();
        foreach (var pct in new[] { 0, 10, 25, 50, 100 })
            onAt[pct] = Orgs.Where(o => FeatureFlagCatalog.IsOn(Flag, new FeatureFlag { Key = Flag.Key, Percentage = pct }, o)).ToHashSet();

        Assert.Empty(onAt[0]);
        Assert.Equal(Orgs.Count, onAt[100].Count);
        Assert.InRange(onAt[25].Count, 400, 600); // about a quarter
        Assert.True(onAt[10].IsSubsetOf(onAt[25]) && onAt[25].IsSubsetOf(onAt[50]));
        Assert.Equal(FeatureFlagCatalog.Bucket(Flag.Key, Orgs[0]), FeatureFlagCatalog.Bucket(Flag.Key, Orgs[0])); // same answer every time, on every server
        // A different flag doesn't start with the same organisations.
        Assert.NotEqual(Orgs.Select(o => FeatureFlagCatalog.Bucket("a", o) < 10), Orgs.Select(o => FeatureFlagCatalog.Bucket("b", o) < 10));
    }

    [Fact]
    public void Pilots_exclusions_rollback_and_the_default()
    {
        var pilot = Orgs[0]; var excluded = Orgs[1];
        var state = new FeatureFlag { Key = Flag.Key, Percentage = 100, IncludeTenantIds = [pilot], ExcludeTenantIds = [excluded] };
        Assert.False(FeatureFlagCatalog.IsOn(Flag, null, pilot)); // untouched: the code's default
        Assert.True(FeatureFlagCatalog.IsOn(Flag with { DefaultOn = true }, null, pilot));
        Assert.False(FeatureFlagCatalog.IsOn(Flag, state, excluded));
        state.Percentage = 0;
        Assert.True(FeatureFlagCatalog.IsOn(Flag, state, pilot));
        state.RolledBack = true;
        Assert.False(FeatureFlagCatalog.IsOn(Flag, state, pilot)); // rollback beats everything
    }
}
