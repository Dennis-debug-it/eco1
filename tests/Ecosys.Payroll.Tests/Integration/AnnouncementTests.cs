using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Announcements_reach_their_audience_and_release_notes_stay_on_whats_new()
    {
        var (starter, _, starterId) = await SignUpAsync("Starter Reader Ltd", plan: "starter");
        var (growth, _, _) = await SignUpAsync("Growth Reader Ltd");
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var body = new { title = "New leave report", body = "Leave balances can now be exported to Excel.", kind = "Release", audience = "Plans", planCodes = new[] { "starter" }, administratorsOnly = false, emailAdministrators = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/announcements", body, PayrollApiFixture.Json)).StatusCode);

        var draft = await ops.PostJson($"{P}/announcements", body);
        Assert.Empty((await starter.GetJson($"{B}/announcements")).AsArray()); // drafts aren't shown
        var published = await ops.PostJson($"{P}/announcements/{draft["id"].Id()}/publish");
        Assert.True(published["emailsQueued"]!.GetValue<int>() >= 1);
        Assert.Contains(await app.WithDbAsync(starterId, db => db.NotificationMessages.Select(m => m.Template).ToListAsync()), t => t == "platform.announcement");

        var id = draft["id"].Id();
        Assert.Contains((await starter.GetJson($"{B}/announcements")).AsArray(), a => a!["id"].Id() == id);
        Assert.DoesNotContain((await growth.GetJson($"{B}/announcements")).AsArray(), a => a!["id"].Id() == id); // another plan
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PutAsJsonAsync($"{P}/announcements/{id}", body, PayrollApiFixture.Json)).StatusCode); // published: no edits

        // Dismissed banners stay dismissed; the release note stays on "What's new".
        Assert.Equal(HttpStatusCode.NoContent, (await starter.PostAsync($"{B}/announcements/{id}/dismiss", null)).StatusCode);
        Assert.DoesNotContain((await starter.GetJson($"{B}/announcements")).AsArray(), a => a!["id"].Id() == id);
        Assert.Contains((await starter.GetJson($"{B}/whats-new")).AsArray(), a => a!["id"].Id() == id);

        await ops.PostAsync($"{P}/announcements/{id}/withdraw", null);
        Assert.DoesNotContain((await starter.GetJson($"{B}/whats-new")).AsArray(), a => a!["id"].Id() == id);
    }
}
