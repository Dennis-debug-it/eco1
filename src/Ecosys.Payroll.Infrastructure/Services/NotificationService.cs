using System.Net.Http.Json;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>
/// Queues notifications in the outbox as part of the caller's unit of work (the caller saves).
/// Message bodies deliberately carry no salary figures — recipients sign in to see details.
/// </summary>
public sealed class NotificationService(PayrollDbContext db, ITenantContext tenant, EmailTemplateService templates)
{
    private string PortalUrl => templates.PortalUrl;

    /// <summary>Queues a message and returns it (null when there is no recipient), so a caller can add an attachment.</summary>
    /// <param name="replyTo">Where replies go, for a message that invites one; otherwise the sender settings decide.</param>
    public NotificationMessage? Enqueue(NotificationChannel channel, string recipient, string? name, string template, string subject, string body, string? entityType = null, Guid? entityId = null, Guid? tenantId = null, string? dedupeKey = null, string? replyTo = null)
    {
        if (string.IsNullOrWhiteSpace(recipient)) return null;
        var m = new NotificationMessage
        {
            TenantId = tenantId ?? tenant.RequireTenant(), Channel = channel, Recipient = recipient.Trim(), RecipientName = name, Template = template,
            Subject = subject, Body = body, EntityType = entityType, EntityId = entityId, NextAttemptAt = DateTimeOffset.UtcNow, DedupeKey = dedupeKey,
            ReplyTo = string.IsNullOrWhiteSpace(replyTo) ? null : replyTo.Trim(),
        };
        db.NotificationMessages.Add(m);
        return m;
    }

    /// <summary>
    /// Queues a system message worded by its template (<see cref="EmailTemplateCatalog"/>): the organisation's wording where
    /// it may have one, else Ecosys's, else the shipped one.
    /// </summary>
    public NotificationMessage? Send(NotificationChannel channel, string recipient, string? name, string key, IReadOnlyDictionary<string, string?> values,
        string? entityType = null, Guid? entityId = null, Guid? tenantId = null, string? dedupeKey = null, string? replyTo = null)
    {
        if (string.IsNullOrWhiteSpace(recipient)) return null;
        var tid = tenantId ?? tenant.RequireTenant();
        var r = templates.Render(key, tid, name, values);
        return Enqueue(channel, recipient, name, r.OutboxTemplate, r.Subject, r.Body, entityType, entityId, tid, dedupeKey, replyTo);
    }

    /// <summary>The signed-in person's own email address: replies to a message they sent go back to them.</summary>
    public async Task<string?> SenderEmailAsync(CancellationToken ct) => tenant.UserId is not { } id ? null
        : await db.Users.Where(u => u.Id == id).Select(u => u.Email).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Where a candidate's reply goes: the organisation's reply-to (a shared HR inbox, Settings > Email sender) if it set
    /// one, otherwise the person in HR who sent the email.
    /// </summary>
    public async Task<string?> HiringReplyToAsync(CancellationToken ct)
    {
        var tid = tenant.RequireTenant();
        var shared = await db.TenantEmailSettings.Where(s => s.TenantId == tid).Select(s => s.ReplyTo).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(shared) ? await SenderEmailAsync(ct) : shared;
    }

    /// <summary>Email, plus WhatsApp when there is a phone number.</summary>
    private void SendBoth(string? email, string? phone, string? name, string key, IReadOnlyDictionary<string, string?> values, string entityType, Guid entityId, Guid? tenantId = null)
    {
        if (!string.IsNullOrWhiteSpace(email)) Send(NotificationChannel.Email, email, name, key, values, entityType, entityId, tenantId);
        if (!string.IsNullOrWhiteSpace(phone)) Send(NotificationChannel.WhatsApp, phone, name, key, values, entityType, entityId, tenantId);
    }

    /// <summary>A time as people here read it, e.g. "14:32 EAT".</summary>
    public static string LocalTime(DateTimeOffset t) => $"{Domain.Common.BusinessClock.ToLocal(t):HH:mm} {Domain.Common.BusinessClock.Abbreviation}";

    /// <summary>Tells the next people in the chain: reviewers when a review is required and not yet done, otherwise approvers.</summary>
    public async Task PayrollSubmittedAsync(PayrollRun run, CancellationToken ct, bool forReview = false)
    {
        var role = forReview ? Roles.PayrollReviewer : Roles.PayrollApprover;
        var recipients = (await db.Users.Where(u => u.IsActive).ToListAsync(ct))
            .Where(u => u.Roles.Contains(role) && u.Id != run.PreparedBy && u.Id != run.SubmittedBy && u.Id != run.ReviewedBy
                        && (u.LegalEntityIds.Count == 0 || u.LegalEntityIds.Contains(run.LegalEntityId)));
        var values = new Dictionary<string, string?>
        {
            ["reference"] = run.Reference, ["employees"] = run.EmployeeCount.ToString(), ["link"] = $"{PortalUrl}/payroll/{run.Id}",
            ["stage"] = run.ReviewedBy is null ? "has been submitted for approval" : "has been reviewed and awaits approval",
        };
        foreach (var u in recipients) SendBoth(u.Email, u.Phone, u.DisplayName, forReview ? "payroll.review" : "payroll.submitted", values, nameof(PayrollRun), run.Id);
    }

    public async Task PayrollDecidedAsync(PayrollRun run, bool approved, string? comment, CancellationToken ct)
    {
        var ids = new[] { run.PreparedBy, run.SubmittedBy }.Where(x => x is not null).Select(x => x!.Value).Distinct().ToList();
        foreach (var u in await db.Users.Where(u => ids.Contains(u.Id) && u.IsActive).ToListAsync(ct))
            SendBoth(u.Email, u.Phone, u.DisplayName, approved ? "payroll.approved" : "payroll.rejected", new Dictionary<string, string?> { ["reference"] = run.Reference, ["comment"] = comment }, nameof(PayrollRun), run.Id);
    }

    public async Task PayslipsIssuedAsync(PayrollRun run, string periodName, CancellationToken ct)
    {
        var empIds = run.Employees.Select(e => e.EmployeeId).ToList();
        var employees = await db.Employees.Where(e => empIds.Contains(e.Id)).Select(e => new { e.Id, e.FirstName, e.Email, e.Phone }).ToListAsync(ct);
        foreach (var e in employees)
            SendBoth(e.Email, e.Phone, e.FirstName, "payslip.issued", new Dictionary<string, string?> { ["period"] = periodName, ["link"] = $"{PortalUrl}/self-service" }, nameof(PayrollRun), run.Id);
    }

    /// <summary>
    /// Tells the employee, through the contact details already on file, that their pay account changed — the main way
    /// a diverted salary is caught before payday. Carries only the bank and the last digits, never amounts.
    /// </summary>
    public void BankDetailsChanged(Domain.Employees.Employee e, Domain.Employees.EmployeeBankAccount account, bool verified) =>
        SendBoth(e.Email, e.Phone, e.FirstName, verified ? "employee.bank.verified" : "employee.bank.added",
            new Dictionary<string, string?> { ["account"] = $"{account.BankName ?? account.Method.ToString()} account {FieldEncryptor.Mask(account.AccountNumber)}" },
            nameof(Domain.Employees.EmployeeBankAccount), account.Id, e.TenantId);

    /// <summary>
    /// Tells the employee at their previous address that the email on their record changed. Whoever controls the address
    /// receives the invitations and password links for that person's self-service, which shows their payslips, so a change
    /// they didn't ask for must reach them. Only email: the new address is masked.
    /// </summary>
    public void EmployeeEmailChanged(Domain.Employees.Employee e, string oldEmail, string by, string organisation) =>
        Send(NotificationChannel.Email, oldEmail, e.FirstName, "employee.email.changed", new Dictionary<string, string?>
        {
            ["by"] = by, ["organisation"] = organisation, ["time"] = LocalTime(DateTimeOffset.UtcNow), ["new_email"] = MaskEmail(e.Email),
        }, nameof(Domain.Employees.Employee), e.Id, e.TenantId);

    /// <summary>"amina@savanna.example" → "a****@savanna.example"; no address → "no address".</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "no address";
        var at = email.IndexOf('@');
        return at <= 0 ? "****" : $"{email[0]}****{email[at..]}"; // a fixed width, so the length doesn't show
    }

    /// <summary>Acknowledges a careers-page application. Says nothing about the candidate's chances or the salary.</summary>
    public void ApplicationReceived(Domain.Hr.JobApplication a, string jobTitle, string company) =>
        Send(NotificationChannel.Email, a.Email, a.FirstName, "recruitment.application.received", new Dictionary<string, string?> { ["job"] = jobTitle, ["company"] = company },
            nameof(Domain.Hr.JobApplication), a.Id, a.TenantId);

    public async Task LeaveDecidedAsync(Domain.Leave.LeaveRequest r, bool approved, CancellationToken ct)
    {
        var e = await db.Employees.Where(x => x.Id == r.EmployeeId).Select(x => new { x.FirstName, x.Email, x.Phone }).FirstOrDefaultAsync(ct);
        if (e is null) return;
        SendBoth(e.Email, e.Phone, e.FirstName, "leave.decided", new Dictionary<string, string?>
        {
            ["decision"] = approved ? "approved" : "declined", ["start"] = r.StartDate.ToString("dd MMM"), ["end"] = r.EndDate.ToString("dd MMM yyyy"), ["days"] = r.Days.ToString("0.#"),
            ["comment_sentence"] = string.IsNullOrWhiteSpace(r.ApproverComment) ? "" : $" Comment: {r.ApproverComment}",
        }, nameof(Domain.Leave.LeaveRequest), r.Id);
    }
}

public interface INotificationSender
{
    /// <summary>Returns a provider reference on success; throws on failure.</summary>
    Task<string?> SendAsync(NotificationMessage message, CancellationToken ct);
}

/// <summary>Development/default provider: records delivery in the application log only.</summary>
public sealed class LogNotificationSender(ILogger<LogNotificationSender> log) : INotificationSender
{
    public Task<string?> SendAsync(NotificationMessage m, CancellationToken ct)
    {
        log.LogInformation("Notification [{Channel}] to {Recipient}: {Subject}{Attachment}", m.Channel, FieldEncryptor.Mask(m.Recipient), m.Subject, m.AttachmentName is null ? "" : $" (+ {m.AttachmentName})");
        return Task.FromResult<string?>("log");
    }
}

/// <summary>
/// Delivers through the shared Ecosys Notifications service (email and WhatsApp), configured by
/// <c>Notifications:Ecosys:BaseUrl</c> and <c>Notifications:Ecosys:ApiKey</c>.
/// </summary>
public sealed class EcosysNotificationSender(HttpClient http, IConfiguration config) : INotificationSender
{
    public Task<string?> SendAsync(NotificationMessage m, CancellationToken ct) => SendAsync(m, null, ct);

    /// <summary>With the branded HTML version of an email, when there is one.</summary>
    public async Task<string?> SendAsync(NotificationMessage m, string? html, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/messages")
        {
            Content = JsonContent.Create(new
            {
                channel = m.Channel.ToString().ToLowerInvariant(), to = m.Recipient, toName = m.RecipientName, template = m.Template,
                subject = m.Subject, body = m.Body, html, tenantId = m.TenantId, idempotencyKey = m.Id, source = "ecosys-payroll", replyTo = m.ReplyTo,
                attachments = m.AttachmentContent is null ? null : new[]
                {
                    new { fileName = m.AttachmentName, contentType = m.AttachmentContentType, content = m.AttachmentIsBase64 ? m.AttachmentContent : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(m.AttachmentContent)) },
                },
            }),
        };
        if (config["Notifications:Ecosys:ApiKey"] is { Length: > 0 } key) req.Headers.Authorization = new("Bearer", key);
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var payload = await res.Content.ReadFromJsonAsync<Dictionary<string, object?>>(ct);
        return payload?.GetValueOrDefault("id")?.ToString();
    }
}

/// <summary>Background dispatcher for the notification outbox with exponential back-off (max 6 attempts).</summary>
public sealed class NotificationDispatcher(IServiceScopeFactory scopes, ILogger<NotificationDispatcher> log, IConfiguration config, JobMonitor monitor) : BackgroundService
{
    /// <summary>How long a claimed message is reserved for the replica sending it.</summary>
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(config.GetValue("Notifications:PollSeconds", 10));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await monitor.RunAsync(JobMonitor.Notifications, async () => $"{await DispatchOnceAsync(stoppingToken)} sent or retried"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Notification dispatch failed"); }
            try { await Task.Delay(interval, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<INotificationSender>();
        using var isolationOff = db.SuppressTenantIsolation(); // system worker processes all tenants' outboxes
        var now = DateTimeOffset.UtcNow;
        var candidates = await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Pending && (m.NextAttemptAt == null || m.NextAttemptAt <= now))
            .OrderBy(m => m.CreatedAt).Take(50).ToListAsync(ct);
        // Claim each message before sending it: an UPDATE that only matches while the message is still due, moving its next
        // attempt out by a lease. With several API replicas, only one claims a given message; if that replica dies mid-send,
        // the lease runs out and another sends it (the provider deduplicates on the message id).
        var due = new List<NotificationMessage>();
        var lease = now.Add(ClaimLease);
        foreach (var m in candidates)
            if (await db.NotificationMessages.Where(x => x.Id == m.Id && x.Status == NotificationStatus.Pending && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.NextAttemptAt, lease), ct) == 1)
                due.Add(m);
        foreach (var m in due)
        {
            m.Attempts++;
            try
            {
                m.ProviderReference = await sender.SendAsync(m, ct);
                m.Status = NotificationStatus.Sent;
                m.SentAt = DateTimeOffset.UtcNow;
                m.LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m.LastError = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
                if (m.Attempts >= 6) m.Status = NotificationStatus.Failed;
                else m.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(Math.Pow(2, m.Attempts) * 15);
            }
        }
        await db.SaveChangesAsync(ct);
        return due.Count;
    }
}
