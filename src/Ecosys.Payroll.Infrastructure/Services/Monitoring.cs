using System.Collections.Concurrent;
using Ecosys.Payroll.Infrastructure.Services.Saas;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>
/// What each background job last did on this server instance, and whether the operator has paused it. A pause is stored
/// in <see cref="Domain.Organisation.PlatformSettings"/>, so every instance honours it (within 15 seconds).
/// </summary>
public sealed class JobMonitor(PlatformSettingsService settings)
{
    public const string Billing = "billing", HrReminders = "hr-reminders", Notifications = "notifications", Webhooks = "webhooks", Usage = "usage", Alerts = "alerts", Moves = "internal-moves";

    public static readonly IReadOnlyDictionary<string, string> Known = new Dictionary<string, string>
    {
        [Billing] = "Billing cycle (invoices, trial ends, overdue accounts)", [HrReminders] = "HR reminders (expiring documents and probation)",
        [Notifications] = "Email, SMS and WhatsApp delivery", [Webhooks] = "Webhook delivery to customers' systems",
        [Usage] = "Usage metering (daily snapshot per organisation)",
        [Alerts] = "Unusual-activity alerts (every ten minutes)",
        [Moves] = "Internal moves taking effect on their start date (hourly)",
    };

    public sealed class State
    {
        public DateTimeOffset? LastStartedAt { get; set; }
        public DateTimeOffset? LastSucceededAt { get; set; }
        public DateTimeOffset? LastFailedAt { get; set; }
        /// <summary>Exception type only: messages can carry data from the records being processed.</summary>
        public string? LastError { get; set; }
        public string? LastResult { get; set; }
        public long Runs { get; set; }
        public long Failures { get; set; }
        public DateTimeOffset? LastSkippedAt { get; set; }
    }

    private readonly ConcurrentDictionary<string, State> _states = new();

    public bool IsPaused(string job) => settings.PausedJobs().Contains(job);

    /// <summary>Runs one pass of <paramref name="job"/> unless it is paused, recording the outcome. Exceptions still reach the caller.</summary>
    public async Task RunAsync(string job, Func<Task<string?>> pass)
    {
        var s = _states.GetOrAdd(job, _ => new State());
        if (IsPaused(job)) { s.LastSkippedAt = DateTimeOffset.UtcNow; return; }
        s.LastStartedAt = DateTimeOffset.UtcNow;
        try
        {
            s.LastResult = await pass();
            s.LastSucceededAt = DateTimeOffset.UtcNow; s.Runs++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            s.LastFailedAt = DateTimeOffset.UtcNow; s.LastError = ex.GetType().Name; s.Runs++; s.Failures++;
            throw;
        }
    }

    public IReadOnlyList<object> Snapshot(IReadOnlySet<string> enabled) => Known.Select(k =>
    {
        var s = _states.GetValueOrDefault(k.Key);
        return (object)new
        {
            job = k.Key, name = k.Value, enabled = enabled.Contains(k.Key), paused = IsPaused(k.Key),
            s?.LastStartedAt, s?.LastSucceededAt, s?.LastFailedAt, s?.LastError, s?.LastResult, runs = s?.Runs ?? 0, failures = s?.Failures ?? 0, s?.LastSkippedAt,
        };
    }).ToList();
}

/// <summary>
/// Recent API requests on this instance, for response times and error rates. Paths are stored with ids replaced, so no
/// record identifiers are kept; nothing from request or response bodies is kept.
/// </summary>
public sealed class RequestMetrics
{
    public sealed record Sample(DateTimeOffset At, double Ms, int Status);
    public sealed record Error(DateTimeOffset At, string Method, string Path, string Type);

    private const int Capacity = 5000;
    private readonly ConcurrentQueue<Sample> _samples = new();
    private readonly ConcurrentQueue<Error> _errors = new();
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    public void Record(double ms, int status)
    {
        _samples.Enqueue(new Sample(DateTimeOffset.UtcNow, ms, status));
        while (_samples.Count > Capacity && _samples.TryDequeue(out _)) { }
    }

    public void RecordError(string method, string path, Exception ex)
    {
        _errors.Enqueue(new Error(DateTimeOffset.UtcNow, method, Normalise(path), ex.GetType().Name));
        while (_errors.Count > 50 && _errors.TryDequeue(out _)) { }
    }

    public object Summary(TimeSpan window)
    {
        var since = DateTimeOffset.UtcNow - window;
        var recent = _samples.Where(s => s.At >= since).ToList();
        var ms = recent.Select(s => s.Ms).Order().ToList();
        double Pct(double p) => ms.Count == 0 ? 0 : Math.Round(ms[Math.Min(ms.Count - 1, (int)Math.Ceiling(p * ms.Count) - 1)], 1);
        return new
        {
            windowMinutes = (int)window.TotalMinutes, requests = recent.Count, p50Ms = Pct(0.5), p95Ms = Pct(0.95),
            serverErrors = recent.Count(s => s.Status >= 500), clientErrors = recent.Count(s => s.Status is >= 400 and < 500),
            recentErrors = _errors.Reverse().Take(20).ToList(),
        };
    }

    /// <summary>"/api/payroll/employees/3f2a…/documents" → "/api/payroll/employees/{id}/documents".</summary>
    public static string Normalise(string path) =>
        string.Join('/', path.Split('/').Select(seg => Guid.TryParse(seg, out _) || (seg.Length > 0 && seg.All(char.IsAsciiDigit)) ? "{id}" : seg));
}
