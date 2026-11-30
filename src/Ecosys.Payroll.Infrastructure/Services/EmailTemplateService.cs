using System.Collections.Concurrent;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Services;

/// <summary>A message worded and filled in: what goes into the outbox.</summary>
public sealed record RenderedEmail(string Key, string OutboxTemplate, string Subject, string Body);

/// <summary>
/// Words system messages: the organisation's own wording (for messages it may edit), else Ecosys's saved wording, else
/// the shipped one (<see cref="EmailTemplateCatalog"/>), with the merge fields filled in. Saved wordings are cached for
/// 15 seconds, like platform settings; a change saved on this server applies at once.
/// </summary>
public sealed class EmailTemplateService(IServiceScopeFactory scopes, PlatformSettingsService settings, IConfiguration config, ILogger<EmailTemplateService> log)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private (Dictionary<string, (string Subject, string Body)> Rows, DateTimeOffset At)? _platform;
    private readonly ConcurrentDictionary<Guid, (Dictionary<string, (string Subject, string Body)> Rows, DateTimeOffset At)> _tenants = new();

    public RenderedEmail Render(string key, Guid? tenantId, string? recipientName, IReadOnlyDictionary<string, string?> values)
    {
        var t = EmailTemplateCatalog.Get(key);
        var (subject, body) = Wording(t, tenantId);
        var all = CommonValues(recipientName);
        foreach (var (k, v) in values) all[k] = v ?? "";
        var renderedSubject = DocumentMerge.Apply(subject, all).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return new RenderedEmail(t.Key, t.Outbox, renderedSubject, DocumentMerge.Apply(body, all).Trim());
    }

    /// <summary>The wording in force for an organisation (or Ecosys's, with no organisation), and where it comes from.</summary>
    public (string Subject, string Body, string Source) WordingFor(EmailTemplateDefinition t, Guid? tenantId)
    {
        if (t.OrganisationCanEdit && tenantId is { } tid && TenantRows(tid).TryGetValue(t.Key, out var own)) return (own.Subject, own.Body, "organisation");
        if (PlatformRows().TryGetValue(t.Key, out var saved)) return (saved.Subject, saved.Body, "ecosys");
        return (t.Subject, t.Body, "default");
    }

    private (string Subject, string Body) Wording(EmailTemplateDefinition t, Guid? tenantId)
    {
        var (s, b, _) = WordingFor(t, tenantId);
        return (s, b);
    }

    public Dictionary<string, string?> CommonValues(string? recipientName)
    {
        var o = settings.Current();
        var name = string.IsNullOrWhiteSpace(recipientName) ? null : recipientName.Trim();
        return new Dictionary<string, string?>
        {
            ["first_name"] = name?.Split(' ')[0] ?? "there", ["name"] = name ?? "", ["portal_url"] = PortalUrl,
            ["seller"] = o.SellerName, ["support_email"] = o.SupportEmail ?? "",
        };
    }

    public string PortalUrl => (config["Payroll:PortalUrl"] ?? "https://payroll.ecosys.example").TrimEnd('/');

    /// <summary>Call after saving a wording so this server uses it at once (others within 15 seconds).</summary>
    public void Invalidate(Guid? tenantId = null)
    {
        lock (_gate) _platform = null;
        if (tenantId is { } t) _tenants.TryRemove(t, out _);
    }

    private Dictionary<string, (string Subject, string Body)> PlatformRows()
    {
        lock (_gate) if (_platform is { } c && DateTimeOffset.UtcNow - c.At < Ttl) return c.Rows;
        var rows = Load(db => db.PlatformEmailTemplates.AsNoTracking().Select(x => new { x.Key, x.Subject, x.Body }).ToList().ToDictionary(x => x.Key, x => (x.Subject, x.Body)));
        lock (_gate) _platform = (rows, DateTimeOffset.UtcNow);
        return rows;
    }

    private Dictionary<string, (string Subject, string Body)> TenantRows(Guid tenantId)
    {
        if (_tenants.TryGetValue(tenantId, out var c) && DateTimeOffset.UtcNow - c.At < Ttl) return c.Rows;
        var rows = Load(db => db.TenantEmailTemplates.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Key, x.Subject, x.Body }).ToList().ToDictionary(x => x.Key, x => (x.Subject, x.Body)));
        _tenants[tenantId] = (rows, DateTimeOffset.UtcNow);
        return rows;
    }

    private Dictionary<string, (string Subject, string Body)> Load(Func<PayrollDbContext, Dictionary<string, (string Subject, string Body)>> read)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
            using var isolationOff = db.SuppressTenantIsolation(); // reads one organisation's rows by id, or the platform's
            return read(db);
        }
        catch (Exception ex)
        {
            // A message must still go out if saved wordings can't be read (e.g. before migrations): use the shipped wording.
            log.LogWarning(ex, "Could not read saved email wordings; using the shipped wording.");
            return [];
        }
    }
}
