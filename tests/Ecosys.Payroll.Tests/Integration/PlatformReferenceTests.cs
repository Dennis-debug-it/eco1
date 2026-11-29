using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Administrators_maintain_the_shared_bank_directory_from_the_console()
    {
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var (customer, _, _) = await SignUpAsync("Bank Reader Ltd");
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/banks")).StatusCode);

        // An organisation's own bank stays its own.
        await customer.PostJson($"{B}/organisation/banks", new { code = "9871", name = "Private Sacco" });
        Assert.DoesNotContain((await admin.GetJson($"{P}/banks"))["active"]!.AsArray(), b => b!["code"].Str() == "9871");

        await admin.PostJson($"{P}/banks", new { code = "9876", name = "Shared Test Bank", swiftCode = "stbkkena" });
        var import = await admin.PostJson($"{P}/banks/import-branches", new { csv = "bank_code,branch_code,branch_name\n9876,001,Head Office\n9871,001,Not shared\n" });
        Assert.Equal(1, import["added"]!.GetValue<int>()); // the private bank's code isn't in the shared list
        Assert.Single((await admin.GetJson($"{P}/banks/9876/branches")).AsArray());
        Assert.Contains((await customer.GetJson($"{B}/organisation/banks")).AsArray(), b => b!["code"].Str() == "9876" && b["swiftCode"].Str() == "STBKKENA");

        // Retired banks leave everyone's list but aren't deleted.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/banks/9876/active", new { active = false }, PayrollApiFixture.Json)).StatusCode);
        Assert.DoesNotContain((await customer.GetJson($"{B}/organisation/banks")).AsArray(), b => b!["code"].Str() == "9876");
        Assert.Contains((await admin.GetJson($"{P}/banks"))["retired"]!.AsArray(), b => b!["code"].Str() == "9876");
        await admin.PostJson($"{P}/banks", new { code = "9876", name = "Shared Test Bank" }); // re-adding reinstates it
    }

    [Fact]
    public async Task Vat_changes_are_dated_and_invoices_use_the_rate_on_their_issue_date()
    {
        var admin = await OperatorAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/vat", new { rate = 0.18m, effectiveFrom = today, reason = "Too soon" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/vat", new { rate = 16m, effectiveFrom = today.AddDays(30), reason = "Percent, not fraction" }, PayrollApiFixture.Json)).StatusCode);

        var (customer, _, tenantId) = await SignUpAsync("Vat Change Ltd");
        var scheduled = await admin.PostJson($"{P}/vat", new { rate = 0.18m, effectiveFrom = today.AddDays(30), reason = "Finance Act 2027" });
        try
        {
            Assert.Equal(0.16m, (await admin.GetJson($"{P}/vat"))["current"]!.GetValue<decimal>()); // not yet in force
            await ConvertToPaidAsync(customer, tenantId);
            var periodEnd = (await SubscriptionAsync(tenantId)).CurrentPeriodEnd!.Value;
            Assert.True(periodEnd.AddDays(1) > today.AddDays(30));
            await RunBillingAsync(periodEnd.AddDays(1), tenantId);
            var inv = await app.WithDbAsync(tenantId, db => db.SubscriptionInvoices.FirstAsync());
            Assert.Equal(0.18m, inv.VatRate);
            Assert.Equal(Math.Round(inv.Subtotal * 0.18m, 2), inv.Vat);
        }
        finally
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{P}/vat/{scheduled["id"].Id()}")).StatusCode);
        }
        Assert.Contains("platform.vat.scheduled", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public async Task Platform_statutory_rules_change_by_new_version_approved_by_a_second_administrator()
    {
        var author = await OperatorAsync();
        var approver = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var (customer, _, _) = await SignUpAsync("Statutory Reader Ltd");
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/statutory-rules")).StatusCode);

        // A new version of the housing levy with the same figures, far in the future so no payroll in this suite changes.
        var current = (await author.GetJson($"{P}/statutory-rules?jurisdiction=KE")).AsArray()
            .Select(r => r!["version"]!).Where(v => v["ruleCode"].Str() == "KE.AHL" && v["approvalStatus"].Str() == "Approved")
            .OrderByDescending(v => v["version"]!.GetValue<int>()).First();
        var body = System.Text.Json.Nodes.JsonNode.Parse(current.ToJsonString())!.AsObject();
        body["effectiveFrom"] = "2031-01-01"; body["effectiveTo"] = null; body["approvalNote"] = null;
        var draft = await author.PostJson($"{P}/statutory-rules", body);
        Assert.Null(draft["tenantId"]);
        var id = draft["id"].Id();
        await author.PostJson($"{P}/statutory-rules/{id}/submit");

        // Organisations can't see it, approve it or reject it.
        Assert.DoesNotContain((await customer.GetJson($"{B}/statutory-rules?jurisdiction=KE")).AsArray(), r => r!["id"].Id() == id);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PostAsJsonAsync($"{B}/statutory-rules/{id}/approve", new { }, PayrollApiFixture.Json)).StatusCode);
        // Nor can its author.
        Assert.Equal(HttpStatusCode.Forbidden, (await author.PostAsJsonAsync($"{P}/statutory-rules/{id}/approve", new { }, PayrollApiFixture.Json)).StatusCode);

        await approver.PostJson($"{P}/statutory-rules/{id}/approve", new { note = "Checked against the Finance Act" });
        var rules = (await customer.GetJson($"{B}/statutory-rules/effective?jurisdiction=KE&asOf=2031-02-01")).AsArray();
        Assert.Contains(rules, r => r!["ruleCode"].Str() == "KE.AHL" && r["version"]!.GetValue<int>() == draft["version"]!.GetValue<int>());
        var before = (await customer.GetJson($"{B}/statutory-rules/effective?jurisdiction=KE&asOf=2030-12-31")).AsArray();
        Assert.Contains(before, r => r!["ruleCode"].Str() == "KE.AHL" && r["version"]!.GetValue<int>() == current["version"]!.GetValue<int>());
    }
}
