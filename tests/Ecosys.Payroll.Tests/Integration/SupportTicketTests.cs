using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Tickets_go_from_the_customer_to_the_console_and_internal_notes_stay_internal()
    {
        var (owner, slug, tenantId) = await SignUpAsync("Ticket Raiser Ltd");
        await owner.PostJson($"{B}/auth/users", new { email = "worker@ticket-raiser.example", displayName = "Shop Worker", password = StrongPassword, roles = new[] { Roles.Employee } }, HttpStatusCode.Created);
        var worker = await LoginAsync(slug, "worker@ticket-raiser.example", StrongPassword);
        var ticket = new { subject = "PAYE looks wrong for March", category = "Payroll", priority = "High", body = "Two employees show PAYE of zero." };
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.PostAsJsonAsync($"{B}/support/tickets", ticket, PayrollApiFixture.Json)).StatusCode); // self-service only

        var raised = await owner.PostJson($"{B}/support/tickets", ticket);
        var id = raised["id"].Id();
        Assert.StartsWith("T-", raised["number"].Str());

        var ops = await OperatorAsync(Roles.PlatformOperations);
        Assert.Contains((await ops.GetJson($"{P}/tickets?status=active")).AsArray(), t => t!["ticket"]!["id"].Id() == id);
        await ops.PostAsJsonAsync($"{P}/tickets/{id}/messages", new { body = "Probably the pension relief cap; check the v3 rule.", @internal = true }, PayrollApiFixture.Json);
        await ops.PostAsJsonAsync($"{P}/tickets/{id}/messages", new { body = "Thanks, we're looking into it now." }, PayrollApiFixture.Json);

        var seen = await owner.GetJson($"{B}/support/tickets/{id}");
        Assert.Equal("InProgress", seen["ticket"]!["status"].Str());
        Assert.NotNull(seen["ticket"]!["assignedToName"]);
        Assert.DoesNotContain(seen["messages"]!.AsArray(), m => m!["body"].Str().Contains("pension relief"));    // the internal note
        Assert.Contains(seen["messages"]!.AsArray(), m => m!["fromEcosys"]!.GetValue<bool>());
        var answered = await app.WithDbAsync(tenantId, db => db.NotificationMessages.Where(m => m.Template == "support.ticket.answered").ToListAsync());
        Assert.NotEmpty(answered);
        // Replies by email reach a person, never the no-reply sender: the customer's go to the support inbox, and the
        // inbox's notice of a new ticket answers straight to the customer.
        Assert.All(answered, m => Assert.Equal("support@ecosys.example", m.ReplyTo));
        var raisedNotice = await app.WithDbAsync(tenantId, db => db.NotificationMessages.Where(m => m.Template == "support.ticket.new" && m.EntityId == id).SingleAsync());
        Assert.Equal("owner@ticket-raiser-ltd.example", raisedNotice.ReplyTo);

        // Waiting on the customer, then their reply reopens it; resolved, then closed for good.
        await ops.PutJson($"{P}/tickets/{id}", new { status = "WaitingOnCustomer" });
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync($"{B}/support/tickets/{id}/messages", new { body = "Employee numbers are E004 and E009." }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal("Open", (await owner.GetJson($"{B}/support/tickets/{id}"))["ticket"]!["status"].Str());
        await ops.PutJson($"{P}/tickets/{id}", new { status = "Resolved" });
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{B}/support/tickets/{id}/close", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"{B}/support/tickets/{id}/messages", new { body = "One more thing" }, PayrollApiFixture.Json)).StatusCode);

        var (other, _, _) = await SignUpAsync("Other Org Ltd");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{B}/support/tickets/{id}")).StatusCode);
    }
}
