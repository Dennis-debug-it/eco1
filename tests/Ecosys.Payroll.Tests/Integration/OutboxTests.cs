using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Several API replicas dispatch the same outbox (OPS-01): each message must go out once.</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class OutboxTests(PayrollApiFixture app)
{
    [Fact]
    public async Task Competing_dispatchers_send_each_notification_once()
    {
        var tenant = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == "demo").Select(t => t.Id).FirstAsync());
        var ids = await app.WithDbAsync(tenant, async db =>
        {
            var messages = Enumerable.Range(0, 30).Select(i => new NotificationMessage
            {
                TenantId = tenant, Channel = NotificationChannel.Email, Recipient = $"replica{i}@example.test", Template = "test.claim",
                Subject = "Claim test", Body = "Claim test", NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            }).ToList();
            db.NotificationMessages.AddRange(messages);
            await db.SaveChangesAsync();
            return messages.Select(m => m.Id).ToList();
        });

        // Three "replicas" polling at once, until nothing is left.
        var dispatcher = app.Services.GetRequiredService<NotificationDispatcher>();
        for (var pass = 0; pass < 10; pass++)
        {
            var sent = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => dispatcher.DispatchOnceAsync(default))));
            if (sent.Sum() == 0) break;
        }

        Assert.All(ids, id => Assert.Equal(1, app.Notifications.Sends.GetValueOrDefault(id)));
        Assert.Equal(30, await app.WithDbAsync(null, db => db.NotificationMessages.CountAsync(m => ids.Contains(m.Id) && m.Status == NotificationStatus.Sent && m.Attempts == 1)));
    }
}
