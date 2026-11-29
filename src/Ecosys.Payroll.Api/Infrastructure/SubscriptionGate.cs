using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Microsoft.Extensions.Caching.Memory;

namespace Ecosys.Payroll.Api.Infrastructure;

/// <summary>Per-tenant entitlements, cached briefly so the gate costs one query per tenant every 30 seconds.</summary>
public sealed class EntitlementCache(IMemoryCache cache)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static string Key(Guid tenantId) => $"entitlements:{tenantId}";

    public async Task<Entitlements> GetAsync(Guid tenantId, SubscriptionService subscriptions, CancellationToken ct)
    {
        if (cache.TryGetValue(Key(tenantId), out Entitlements? e) && e is not null) return e;
        e = await subscriptions.GetEntitlementsAsync(tenantId, ct);
        cache.Set(Key(tenantId), e, Ttl);
        return e;
    }

    /// <summary>Call after any change to a subscription or plan, so this instance applies it at once.</summary>
    public void Invalidate(Guid tenantId) => cache.Remove(Key(tenantId));
}

/// <summary>
/// SaaS mode only. A suspended or cancelled organisation can sign in, read and export everything, and sort out
/// billing, but cannot change anything else (402 SUBSCRIPTION_INACTIVE). Modules outside the plan answer 402
/// FEATURE_NOT_IN_PLAN. Operator-managed tenants (no subscription) are never restricted.
/// </summary>
public sealed class SubscriptionGateMiddleware(RequestDelegate next)
{
    /// <summary>
    /// The API areas each plan feature switches on. A new module that isn't in every plan gets a feature in
    /// <see cref="PlanFeatures"/> and its paths here.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> FeaturePaths = new Dictionary<string, string[]>
    {
        [PlanFeatures.Recruitment] = ["/api/payroll/recruitment"],
        [PlanFeatures.Performance] = ["/api/payroll/performance"],
        [PlanFeatures.Learning] = ["/api/payroll/learning"],
        [PlanFeatures.Cases] = ["/api/payroll/cases"],
        [PlanFeatures.PeopleRecords] = ["/api/payroll/positions", "/api/payroll/benefits", "/api/payroll/assets"],
        // Managing keys and webhooks, and the public API itself.
        [PlanFeatures.Api] = ["/api/payroll/integrations", ApiClientGateMiddleware.ApiPrefix],
    };

    /// <summary>Inside a feature's area but part of every plan: beneficiaries matter for final dues on death in service.</summary>
    private static readonly string[] CorePaths = ["/api/payroll/benefits/dependants"];

    /// <summary>Still writable while read-only: signing in and security, and billing (so the customer can pay or reactivate).</summary>
    private static readonly string[] AlwaysWritable = ["/api/payroll/auth", "/api/payroll/billing"];

    public async Task InvokeAsync(HttpContext http, ITenantContext ctx, EntitlementCache cache, SubscriptionService subscriptions, SaasOptions options)
    {
        if (!options.Enabled || ctx.TenantId is not { } tenantId
            || !(http.Request.Path.StartsWithSegments("/api/payroll") || http.Request.Path.StartsWithSegments(ApiClientGateMiddleware.ApiPrefix)))
        {
            await next(http);
            return;
        }
        var ent = await cache.GetAsync(tenantId, subscriptions, http.RequestAborted);
        if (ent.Managed) { await next(http); return; }

        var path = http.Request.Path;
        if (!CorePaths.Any(p => path.StartsWithSegments(p))
            && FeaturePaths.FirstOrDefault(f => !ent.Has(f.Key) && f.Value.Any(p => path.StartsWithSegments(p))) is { Key: { } missing })
        {
            await Refuse(http, "Not in your plan", "FEATURE_NOT_IN_PLAN", $"{PlanFeatures.Labels[missing]} is not part of your {ent.PlanName} plan. An administrator can upgrade under Billing.");
            return;
        }
        var writes = !(HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method));
        if (ent.ReadOnly && writes && !AlwaysWritable.Any(p => path.StartsWithSegments(p)))
        {
            var why = ent.Status == SubscriptionStatus.Cancelled ? "The subscription was cancelled" : ent.SuspensionReason ?? "The subscription is suspended";
            await Refuse(http, "Account is read-only", "SUBSCRIPTION_INACTIVE", $"{why}, so changes are switched off. You can still view and export your records. An administrator can reactivate under Billing.");
            return;
        }
        await next(http);
    }

    private static Task Refuse(HttpContext http, string title, string code, string detail)
    {
        http.Response.StatusCode = StatusCodes.Status402PaymentRequired;
        return http.Response.WriteAsJsonAsync(new { title, status = 402, code, detail });
    }
}

/// <summary>
/// Maintenance mode, switched on in the operator console. Customers keep signing in, reading and exporting; every change
/// answers 503 MAINTENANCE with the operator's message until it is switched off. The operator console is unaffected.
/// </summary>
public sealed class MaintenanceMiddleware(RequestDelegate next)
{
    /// <summary>Still writable: signing in, passwords and authenticators, so nobody is locked out by maintenance.</summary>
    private static readonly string[] AlwaysWritable = ["/api/payroll/auth"];

    public async Task InvokeAsync(HttpContext http, PlatformSettingsService settings)
    {
        var path = http.Request.Path;
        var write = !(HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method));
        if (write && (path.StartsWithSegments("/api/payroll") || path.StartsWithSegments(ApiClientGateMiddleware.ApiPrefix))
            && !AlwaysWritable.Any(p => path.StartsWithSegments(p)) && settings.Maintenance() is { On: true } m)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "600";
            await http.Response.WriteAsJsonAsync(new { title = "Maintenance in progress", status = 503, code = "MAINTENANCE",
                detail = $"{(string.IsNullOrWhiteSpace(m.Message) ? "Ecosys is being updated." : m.Message.Trim())} You can still view and export your records; changes are paused until maintenance ends." });
            return;
        }
        await next(http);
    }
}
