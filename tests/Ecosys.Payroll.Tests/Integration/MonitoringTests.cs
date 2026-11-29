using System.Net;
using System.Text.Json;
using Ecosys.Payroll.Api.Endpoints;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

public partial class SaasTests
{
    [Fact]
    public async Task Monitoring_shows_health_and_administrators_can_pause_a_job()
    {
        var ops = await OperatorAsync(Roles.PlatformOperations);
        var finance = await OperatorAsync(Roles.PlatformFinance);
        var admin = await OperatorAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.GetAsync($"{P}/health")).StatusCode);

        var health = await ops.GetJson($"{P}/health");
        Assert.Equal("ok", health["database"]!["status"].Str());
        Assert.Equal(JobMonitor.Known.Count, health["jobs"]!.AsArray().Count);
        Assert.True(health["requests"]!["requests"]!.GetValue<int>() > 0);
        Assert.False(health["backup"]!["configured"]!.GetValue<bool>());
        Assert.DoesNotContain("/api/payroll/employees/", health.ToJsonString()); // no record ids in paths

        // Operations watch; only an administrator pauses.
        Assert.Equal(HttpStatusCode.Forbidden, (await ops.PostAsync($"{P}/jobs/webhooks/pause", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"{P}/jobs/nonsense/pause", null)).StatusCode);
        var monitor = app.Services.GetRequiredService<JobMonitor>();
        try
        {
            await admin.PostJson($"{P}/jobs/webhooks/pause");
            var ran = false;
            await monitor.RunAsync(JobMonitor.Webhooks, () => { ran = true; return Task.FromResult<string?>("x"); });
            Assert.False(ran);
            Assert.True((await ops.GetJson($"{P}/health"))["jobs"]!.AsArray().First(j => j!["job"].Str() == "webhooks")!["paused"]!.GetValue<bool>());
        }
        finally { await admin.PostJson($"{P}/jobs/webhooks/resume"); }
        var ranAfter = false;
        await monitor.RunAsync(JobMonitor.Webhooks, () => { ranAfter = true; return Task.FromResult<string?>("x"); });
        Assert.True(ranAfter);
        Assert.Contains("platform.job.paused", await app.WithDbAsync(null, db => db.PayrollAuditLogs.Select(a => a.Action).ToListAsync()));
    }

    [Fact]
    public void Backup_status_comes_from_the_backup_services_files()
    {
        var dir = Directory.CreateTempSubdirectory("backup-status").FullName;
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:StatusDirectory"] = dir }).Build();
            var now = DateTimeOffset.Parse("2026-11-29T10:00:00+03:00");
            string Read() => JsonSerializer.Serialize(PlatformEndpoints.ReadBackupStatus(config, now), new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Contains("\"overdue\":true", Read()); // nothing yet
            File.WriteAllText(Path.Combine(dir, "status.json"), "{\"lastSuccessAt\":\"2026-11-29T01:30:04+03:00\",\"file\":\"ecosys_payroll-20261129-0130.dump.enc\",\"sizeBytes\":52428800,\"encrypted\":true}");
            var ok = Read();
            Assert.Contains("\"overdue\":false", ok);
            Assert.Contains("\"sizeBytes\":52428800", ok);
            Assert.Contains("\"encrypted\":true", ok);
            File.WriteAllText(Path.Combine(dir, "last-failure"), "2026-11-28T01:30:09+03:00\n");
            Assert.Contains("\"lastFailureAt\":\"2026-11-28", Read());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
