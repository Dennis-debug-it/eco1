using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    private const string Flag = FeatureFlagCatalog.MpesaPrompt;

    private async Task RollOutAsync(int percentage, Guid[]? include = null, Guid[]? exclude = null)
    {
        var admin = await OperatorAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/feature-flags/{Flag}", new { percentage, includeTenantIds = include ?? [], excludeTenantIds = exclude ?? [] }, PayrollApiFixture.Json)).StatusCode);
        var flag = (await admin.GetJson($"{P}/feature-flags")).AsArray().Single(f => f!["key"].Str() == Flag)!;
        if (flag["state"].Str() == "RolledBack") await admin.PostAsync($"{P}/feature-flags/{Flag}/resume", null);
    }

    private async Task<bool> FlagOnAsync(HttpClient customer) =>
        (await customer.GetJson($"{B}/billing/status"))["flags"]!.AsArray().Any(f => f.Str() == Flag);

    [Fact]
    public async Task A_feature_rolls_out_to_pilots_first_and_rolls_back_for_everyone_at_once()
    {
        var (pilot, _, pilotId) = await SignUpAsync("Pilot Customer Ltd");
        var (other, _, otherId) = await SignUpAsync("Ordinary Customer Ltd");
        var admin = await OperatorAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await (await OperatorAsync(Roles.PlatformOperations)).GetAsync($"{P}/feature-flags")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"{P}/feature-flags/no-such-flag", new { percentage = 10 }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{P}/feature-flags/{Flag}", new { percentage = 0, includeTenantIds = new[] { pilotId }, excludeTenantIds = new[] { pilotId } }, PayrollApiFixture.Json)).StatusCode);

        await RollOutAsync(0, include: [pilotId]);
        Assert.True(await FlagOnAsync(pilot));
        Assert.False(await FlagOnAsync(other));

        await RollOutAsync(100, include: [pilotId], exclude: [otherId]);
        Assert.False(await FlagOnAsync(other)); // still out, whatever the percentage
        var view = (await admin.GetJson($"{P}/feature-flags")).AsArray().Single(f => f!["key"].Str() == Flag)!;
        Assert.Equal("RollingOut", view["state"].Str());
        Assert.Equal("Ordinary Customer Ltd", view["exclude"]![0]!["name"].Str());

        // Rollback: off for everyone, pilots included, and the server refuses the feature too.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/feature-flags/{Flag}/rollback", new { reason = " " }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/feature-flags/{Flag}/rollback", new { reason = "Prompts timing out at Safaricom" }, PayrollApiFixture.Json)).StatusCode);
        Assert.False(await FlagOnAsync(pilot));
        var (payer, _, inv) = await OwingAsync("Rolled Back Payer Ltd");
        Assert.Equal(HttpStatusCode.Conflict, (await payer.PostAsJsonAsync($"{B}/billing/invoices/{inv.Id}/mpesa", new { phone = "0712345678" }, PayrollApiFixture.Json)).StatusCode);

        // Resume restores the rollout as it was.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"{P}/feature-flags/{Flag}/resume", null)).StatusCode);
        Assert.True(await FlagOnAsync(pilot));
        Assert.False(await FlagOnAsync(other));
        var actions = await app.WithDbAsync(null, db => db.PayrollAuditLogs.Where(a => a.EntityType == nameof(FeatureFlag)).Select(a => a.Action).ToListAsync());
        Assert.Contains("platform.flag.rolled_back", actions);
        Assert.Contains("platform.flag.resumed", actions);
    }

    [Fact]
    public async Task The_phone_prompt_is_refused_where_the_feature_is_off()
    {
        var (admin, tenantId, inv) = await OwingAsync("Not Yet Prompted Ltd");
        await RollOutAsync(100, exclude: [tenantId]);
        var refused = await admin.PostAsJsonAsync($"{B}/billing/invoices/{inv.Id}/mpesa", new { phone = "0712345678" }, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.DoesNotContain(app.Mpesa.Prompts, p => p.Reference == inv.Number);
    }
}
