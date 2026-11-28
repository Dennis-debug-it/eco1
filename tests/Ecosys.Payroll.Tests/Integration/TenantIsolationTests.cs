using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>
/// Two organisations, every list endpoint: an administrator of one must never receive the other's identifiers. Walks the
/// route table, so a new endpoint is covered without anyone remembering to add it here.
/// </summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class TenantIsolationTests(PayrollApiFixture app)
{
    /// <summary>GET routes under /api/payroll without route parameters.</summary>
    private List<string> ListRoutes() => app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
        .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'))
        .Where(p => p.StartsWith("/api/payroll/") && !p.Contains('{'))
        .Distinct().Order().ToList();

    private static async Task<(List<string> Leaks, int Checked)> LeaksAsync(HttpClient client, IEnumerable<string> routes, IReadOnlyCollection<string> forbidden)
    {
        var leaks = new List<string>();
        var checkedCount = 0;
        foreach (var route in routes)
        {
            var res = await client.GetAsync(route);
            if (res.StatusCode != HttpStatusCode.OK) continue; // needs parameters, or not for this role
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (!(type.Contains("json") || type.StartsWith("text/"))) continue;
            var body = await res.Content.ReadAsStringAsync();
            checkedCount++;
            leaks.AddRange(forbidden.Where(f => body.Contains(f, StringComparison.OrdinalIgnoreCase)).Select(f => $"{route} returned {f}"));
        }
        return (leaks, checkedCount);
    }

    [Fact]
    public async Task No_list_endpoint_returns_another_organisations_records()
    {
        var routes = ListRoutes();
        Assert.True(routes.Count > 50, $"Only {routes.Count} routes found; is the route table being read?");

        var demo = await app.WithDbAsync(null, async db =>
        {
            var t = await db.Tenants.FirstAsync(x => x.Slug == "demo");
            var le = await db.LegalEntities.Where(l => l.TenantId == t.Id).Select(l => l.Id).FirstAsync();
            var emp = await db.Employees.Where(e => e.TenantId == t.Id).OrderBy(e => e.EmployeeNumber).Select(e => e.Id).FirstAsync();
            return new[] { t.Id.ToString(), le.ToString(), emp.ToString() };
        });
        var rivalAdmin = await app.LoginAsync("admin@rival.test", "rival");
        var (fromRival, rivalChecked) = await LeaksAsync(rivalAdmin, routes, demo);
        Assert.Empty(fromRival);
        Assert.True(rivalChecked > 40, $"Only {rivalChecked} endpoints answered the rival administrator.");

        var rival = new[] { app.RivalTenantId.ToString(), app.RivalLegalEntityId.ToString(), app.RivalEmployeeId.ToString(), "Secret Person" };
        var demoAdmin = await app.LoginAsync("admin@demo.ecosys");
        var (fromDemo, demoChecked) = await LeaksAsync(demoAdmin, routes, rival);
        Assert.Empty(fromDemo);
        Assert.True(demoChecked > 40, $"Only {demoChecked} endpoints answered the demo administrator.");
    }
}
