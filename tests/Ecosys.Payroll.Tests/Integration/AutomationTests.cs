using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Payment reminders before an account turns read-only, and alerts about unusual activity.</summary>
public partial class SaasTests
{
    private Task<List<string>> SubjectsAsync(Guid tenantId, string template) =>
        app.WithDbAsync(tenantId, db => db.NotificationMessages.Where(m => m.Template == template).Select(m => m.Subject).ToListAsync());

    [Fact]
    public async Task Customers_get_a_reminder_before_the_due_date_and_a_final_notice_before_read_only()
    {
        var (_, tenantId, inv) = await OwingAsync("Reminded Ltd");
        // Due-date reminder: 3 days before by default, once.
        await RunBillingAsync(inv.DueOn.AddDays(-4), tenantId);
        Assert.Empty(await SubjectsAsync(tenantId, "billing.invoice.reminder"));
        await RunBillingAsync(inv.DueOn.AddDays(-3), tenantId);
        await RunBillingAsync(inv.DueOn.AddDays(-1), tenantId);
        Assert.Equal([$"Reminder: invoice {inv.Number} is due on {inv.DueOn:d MMM yyyy}"], await SubjectsAsync(tenantId, "billing.invoice.reminder"));

        // Grace is 7 days, so the account turns read-only on the 8th day after the due date: final notice 2 days before.
        await RunBillingAsync(inv.DueOn.AddDays(5), tenantId);
        Assert.Empty(await SubjectsAsync(tenantId, "billing.final_notice"));
        await RunBillingAsync(inv.DueOn.AddDays(6), tenantId);
        await RunBillingAsync(inv.DueOn.AddDays(7), tenantId);
        var final = await app.WithDbAsync(tenantId, db => db.NotificationMessages.Where(m => m.Template == "billing.final_notice").ToListAsync());
        Assert.Single(final);
        Assert.Contains($"read-only on {inv.DueOn.AddDays(8):d MMM yyyy}", final[0].Body);
        Assert.Equal(SubscriptionStatus.PastDue, (await SubscriptionAsync(tenantId)).Status);

        await RunBillingAsync(inv.DueOn.AddDays(8), tenantId);
        Assert.Equal(SubscriptionStatus.Suspended, (await SubscriptionAsync(tenantId)).Status);
        await RunBillingAsync(inv.DueOn.AddDays(9), tenantId);
        Assert.Single(await SubjectsAsync(tenantId, "billing.final_notice")); // nothing more once read-only
    }

    [Fact]
    public async Task The_console_can_switch_reminders_off()
    {
        var admin = await OperatorAsync();
        var (_, tenantId, inv) = await OwingAsync("Unreminded Ltd");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{P}/settings", new { paymentReminderDays = 0, finalNoticeDays = 0 }, PayrollApiFixture.Json)).StatusCode);
        try
        {
            await RunBillingAsync(inv.DueOn.AddDays(-2), tenantId);
            await RunBillingAsync(inv.DueOn.AddDays(7), tenantId);
            Assert.Empty(await SubjectsAsync(tenantId, "billing.invoice.reminder"));
            Assert.Empty(await SubjectsAsync(tenantId, "billing.final_notice"));
            Assert.Single(await SubjectsAsync(tenantId, "billing.past_due")); // the existing overdue message still goes
        }
        finally { await admin.PutAsJsonAsync($"{P}/settings", new { }, PayrollApiFixture.Json); }
    }

    [Fact]
    public async Task Many_bank_account_changes_by_one_person_raise_a_critical_alert_for_operators()
    {
        var (_, _, tenantId) = await SignUpAsync("Suspicious Changes Ltd");
        var actor = Guid.NewGuid();
        await app.WithDbAsync(tenantId, async db =>
        {
            for (var i = 0; i < 6; i++)
                db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = tenantId, ActorId = actor, ActorName = "Night Clerk", Action = "employee.bank.changed", EntityType = "EmployeeBankAccount", EntityId = Guid.NewGuid() });
            return await db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.Forbidden, (await (await OperatorAsync(Roles.PlatformFinance)).GetAsync($"{P}/alerts")).StatusCode);
        var ops = await OperatorAsync(Roles.PlatformOperations);
        await ops.PostJson($"{P}/alerts/scan");
        await ops.PostJson($"{P}/alerts/scan"); // same situation: still one alert
        var mine = (await ops.GetJson($"{P}/alerts")).AsArray().Where(a => a!["tenantId"].Str() == tenantId.ToString() && a["kind"].Str() == "bank.changes").ToList();
        var alert = Assert.Single(mine)!;
        Assert.Equal("Critical", alert["severity"].Str());
        Assert.Contains("Night Clerk", alert["detail"].Str());
        Assert.Equal("Suspicious Changes Ltd", alert["organisation"].Str());
        Assert.True((await (await OperatorAsync()).GetJson($"{P}/overview"))["attention"]!["openAlerts"]!.GetValue<int>() >= 1);

        // Operators are emailed once, in the platform organisation; nothing goes to the customer.
        var emails = await app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.Template == "platform.alert" && m.EntityId == alert["id"].Id()).ToListAsync());
        Assert.NotEmpty(emails);
        Assert.All(emails, m => Assert.NotEqual(tenantId, m.TenantId));
        Assert.Equal(emails.Count, emails.Select(m => m.Recipient).Distinct().Count());

        // Critical: acknowledging needs a note.
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostAsJsonAsync($"{P}/alerts/{alert["id"].Id()}/acknowledge", new { note = "" }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostAsJsonAsync($"{P}/alerts/{alert["id"].Id()}/acknowledge", new { note = "Called their HR lead: a bank migration, expected." }, PayrollApiFixture.Json)).StatusCode);
        Assert.DoesNotContain((await ops.GetJson($"{P}/alerts")).AsArray(), a => a!["id"].Str() == alert["id"].Str());
        var acknowledged = (await ops.GetJson($"{P}/alerts?all=true")).AsArray().Single(a => a!["id"].Str() == alert["id"].Str())!;
        Assert.Equal("Called their HR lead: a bank migration, expected.", acknowledged["acknowledgementNote"].Str());
    }
}
