using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Expenses_are_approved_by_someone_else_and_only_approved_ones_count_in_profit_and_loss()
    {
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var admin = await OperatorAsync();
        var ops = await OperatorAsync(Roles.PlatformOperations);
        const int year = 2025; // a year no other test books expenses in
        var before = await admin.GetJson($"{P}/finance/pnl?year={year}");

        Assert.Equal(HttpStatusCode.Forbidden, (await ops.GetAsync($"{P}/finance/expenses")).StatusCode); // no money for operations
        var bad = await finance.PostAsJsonAsync($"{P}/finance/expenses", new { date = "2025-03-10", category = "nonsense", vendor = "X", description = "Y", amount = 10, vat = 0, paymentMethod = "Bank" }, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        async Task<string> Record(string category, decimal amount, decimal vat) =>
            (await finance.PostJson($"{P}/finance/expenses", new { date = "2025-03-10", category, vendor = "Safaricom PLC", description = "Bulk SMS bundle", amount, vat, paymentMethod = "Mpesa", reference = "SFC123" }, HttpStatusCode.Created))["id"].Str();
        var hosting = await Record("hosting", 50_000m, 8_000m);
        var sms = await Record("messaging", 10_000m, 1_600m);
        var wrong = await Record("other", 999m, 0m);

        // A receipt is judged by its content.
        using (var notPdf = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "receipt.pdf" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostAsync($"{P}/finance/expenses/{hosting}/receipt", notPdf)).StatusCode);
        using (var pdf = new MultipartFormDataContent { { new ByteArrayContent("%PDF-1.4 receipt"u8.ToArray()), "file", "aws-march.pdf" } })
            Assert.Equal(HttpStatusCode.OK, (await finance.PostAsync($"{P}/finance/expenses/{hosting}/receipt", pdf)).StatusCode);
        var receipt = await admin.GetAsync($"{P}/finance/expenses/{hosting}/receipt");
        Assert.Equal("application/pdf", receipt.Content.Headers.ContentType!.MediaType);

        // Not by the person who recorded it.
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"{P}/finance/expenses/{hosting}/approve", new { }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/finance/expenses/{hosting}/approve", new { }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/finance/expenses/{sms}/approve", new { }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{P}/finance/expenses/{wrong}/reject", new { }, PayrollApiFixture.Json)).StatusCode); // needs a reason
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"{P}/finance/expenses/{wrong}/reject", new { note = "Duplicate" }, PayrollApiFixture.Json)).StatusCode);

        // Approved is final: changes go through voiding.
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PutAsJsonAsync($"{P}/finance/expenses/{sms}", new { date = "2025-03-10", category = "messaging", vendor = "Safaricom", description = "SMS", amount = 1, vat = 0, paymentMethod = "Bank" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PostAsJsonAsync($"{P}/finance/expenses/{sms}/void", new { reason = "Booked twice" }, PayrollApiFixture.Json)).StatusCode);

        var pnl = await admin.GetJson($"{P}/finance/pnl?year={year}");
        var march = pnl["months"]![2]!;
        var marchBefore = before["months"]![2]!;
        Assert.Equal(50_000m, march["expenses"]!.GetValue<decimal>() - marchBefore["expenses"]!.GetValue<decimal>()); // hosting only
        Assert.Equal(8_000m, march["inputVat"]!.GetValue<decimal>() - marchBefore["inputVat"]!.GetValue<decimal>());
        Assert.Contains(pnl["byCategory"]!.AsArray(), c => c!["category"].Str() == "hosting");
        Assert.Contains("platform.expense.approved", await app.WithDbAsync(null, db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(db.PayrollAuditLogs.Select(a => a.Action))));
    }
}
