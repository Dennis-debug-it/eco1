using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;

namespace Ecosys.Payroll.Api.Infrastructure;

public static class ClaimNames
{
    public const string TenantId = "tenant_id";
    public const string EmployeeId = "employee_id";
    public const string LegalEntityIds = "legal_entity_ids";
    public const string Role = "role";
    public const string AuthMethod = "amr";
    public const string SecurityStamp = "sstamp";
    public const string MustChangePassword = "pwd_change";
    /// <summary>The <see cref="Domain.Identity.SupportAccessGrant"/> a support session runs under.</summary>
    public const string SupportGrant = "support_grant";
}

/// <summary>
/// Confirms a locally issued token still matches the user's security stamp, so password changes, deactivation,
/// role changes and "sign out everywhere" take effect within seconds instead of when the token expires.
/// </summary>
public sealed class SessionValidator(IMemoryCache cache)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static string Key(Guid userId) => $"sstamp:{userId}";

    public async Task<bool> IsCurrentAsync(PayrollDbContext db, Guid userId, string? stamp, CancellationToken ct)
    {
        if (!Guid.TryParse(stamp, out var claimed)) return false;
        if (!cache.TryGetValue(Key(userId), out Guid? current))
        {
            using (db.SuppressTenantIsolation())
                current = await db.Users.Where(u => u.Id == userId && u.IsActive).Select(u => (Guid?)u.SecurityStamp).FirstOrDefaultAsync(ct);
            cache.Set(Key(userId), current, Ttl);
        }
        return current == claimed;
    }

    public void Invalidate(Guid userId) => cache.Remove(Key(userId));
}

/// <summary>Builds the per-request <see cref="TenantContext"/> from the validated principal.</summary>
public sealed class TenantContextMiddleware(RequestDelegate next, IConfiguration config)
{
    /// <summary>The tenant-API paths an operator token may use.</summary>
    private static readonly string[] OperatorPaths = ["/api/payroll/auth", "/api/payroll/hr/me", "/api/payroll/billing/status", "/api/payroll/organisation/banks"];

    public async Task InvokeAsync(HttpContext http, TenantContext ctx, SessionValidator sessions, PayrollDbContext db)
    {
        var user = http.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            var roles = user.FindAll(ClaimNames.Role).Select(c => c.Value).Concat(user.FindAll(ClaimTypes.Role).Select(c => c.Value)).ToHashSet(StringComparer.Ordinal);
            ctx.UserId = Guid.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? user.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : null;
            ctx.UserName = user.FindFirstValue("name") ?? user.FindFirstValue(ClaimTypes.Name) ?? user.FindFirstValue(JwtRegisteredClaimNames.Email);
            ctx.TenantId = Guid.TryParse(user.FindFirstValue(ClaimNames.TenantId), out var tid) ? tid : null;
            ctx.EmployeeId = Guid.TryParse(user.FindFirstValue(ClaimNames.EmployeeId), out var eid) ? eid : null;
            ctx.Roles = roles;
            ctx.Permissions = Permissions.ForRoles(roles);
            ctx.IsPlatformAdministrator = roles.Contains(Roles.PlatformAdministrator);
            // A program signed in with an API key holds exactly the key's permissions; it has no roles.
            if (Guid.TryParse(user.FindFirstValue(ApiKeyAuthenticationHandler.ClientIdClaim), out var client))
            {
                ctx.ApiClientId = client;
                ctx.Permissions = user.FindAll(ApiKeyAuthenticationHandler.PermissionClaim).Select(c => c.Value).ToHashSet();
            }
            ctx.LegalEntityIds = user.FindAll(ClaimNames.LegalEntityIds).Select(c => c.Value).SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Select(v => Guid.TryParse(v, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
        }
        ctx.IpAddress = http.Connection.RemoteIpAddress?.ToString();

        // Locally issued tokens are checked against the user's security stamp (revocation). Tokens from the shared
        // Ecosys identity provider are governed by that provider's session lifetime instead.
        if (user.Identity?.IsAuthenticated == true && config["Auth:Mode"] != "Ecosys" && ctx.ApiClientId is null && ctx.UserId is { } sessionUser
            && !await sessions.IsCurrentAsync(db, sessionUser, user.FindFirstValue(ClaimNames.SecurityStamp), http.RequestAborted))
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await http.Response.WriteAsJsonAsync(new { title = "Session ended", status = 401, code = "SESSION_REVOKED",
                detail = "Your session has ended because your password or access changed, or you signed out everywhere. Sign in again." });
            return;
        }

        // Operators are not payroll users (AUTHZ-04): their tokens reach the operator console, their own sign-in settings and
        // the app shell's status calls, never a customer's tenant data, whatever organisation the token names. The one way in
        // is a support session approved by the organisation: its token carries the grant and no roles (SupportSessionMiddleware).
        if (user.Identity?.IsAuthenticated == true && ctx.IsOperator() && http.Request.Path.StartsWithSegments("/api/payroll")
            && !OperatorPaths.Any(p => http.Request.Path.StartsWithSegments(p)))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { title = "Operator account", status = 403, code = "OPERATOR_CONSOLE_ONLY",
                detail = "Operator accounts work in the operator console and never open customer payroll or HR records." });
            return;
        }

        // Administrator-issued passwords must be replaced before the user reaches payroll data.
        if (user.Identity?.IsAuthenticated == true && user.FindFirstValue(ClaimNames.MustChangePassword) == "1"
            && !http.Request.Path.StartsWithSegments("/api/payroll/auth"))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { title = "Password change required", status = 403, code = "PASSWORD_CHANGE_REQUIRED",
                detail = "Choose a new password before continuing." });
            return;
        }

        // Privileged roles must complete MFA. A password-only token for such a user may only
        // reach the auth endpoints (to enrol or verify), never payroll data.
        if (user.Identity?.IsAuthenticated == true && config.GetValue("Auth:RequireMfaForPrivilegedRoles", true)
            && ctx.Roles.Overlaps(Roles.Privileged) && user.FindFirstValue(ClaimNames.AuthMethod) != "mfa"
            && !http.Request.Path.StartsWithSegments("/api/payroll/auth"))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { title = "Multi-factor authentication required", status = 403, code = "MFA_REQUIRED",
                detail = "Your role requires two-step verification. Turn it on (authenticator app or email), then sign in again with a code." });
            return;
        }
        await next(http);
    }
}

/// <summary>Issues development tokens (Local auth mode). In production the shared Ecosys identity provider issues tokens with the same claims.</summary>
public sealed class TokenService(IConfiguration config)
{
    public (string Token, DateTimeOffset ExpiresAt) Issue(User user, Domain.Organisation.Tenant tenant, bool mfa)
    {
        var auth = config.GetSection("Auth");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(auth["SigningKey"]!));
        var expires = DateTimeOffset.UtcNow.AddHours(auth.GetValue("TokenHours", 8));
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new("name", user.DisplayName),
            new(ClaimNames.TenantId, tenant.Id.ToString()),
            new("tenant_slug", tenant.Slug),
            new(ClaimNames.AuthMethod, mfa ? "mfa" : "pwd"),
            new(ClaimNames.SecurityStamp, user.SecurityStamp.ToString()),
        };
        if (user.MustChangePassword) claims.Add(new Claim(ClaimNames.MustChangePassword, "1"));
        if (user.EmployeeId is { } eid) claims.Add(new Claim(ClaimNames.EmployeeId, eid.ToString()));
        if (user.LegalEntityIds.Count > 0) claims.Add(new Claim(ClaimNames.LegalEntityIds, string.Join(',', user.LegalEntityIds)));
        claims.AddRange(user.Roles.Select(r => new Claim(ClaimNames.Role, r)));

        var jwt = new JwtSecurityToken(auth["Issuer"] ?? "ecosys-payroll-dev", auth["Audience"] ?? "ecosys-payroll", claims, expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(jwt), expires);
    }

    /// <summary>
    /// A token for an operator to work inside a customer organisation under an approved grant. No roles: the support
    /// middleware gives it the grant's permissions on every request, and it stops working when the grant ends or expires.
    /// </summary>
    public (string Token, DateTimeOffset ExpiresAt) IssueSupport(User op, Domain.Organisation.Tenant customer, Domain.Identity.SupportAccessGrant grant, bool mfa)
    {
        var auth = config.GetSection("Auth");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(auth["SigningKey"]!));
        var expires = grant.ExpiresAt!.Value;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, op.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, op.Email),
            new("name", $"Ecosys support ({op.DisplayName})"),
            new(ClaimNames.TenantId, customer.Id.ToString()),
            new("tenant_slug", customer.Slug),
            new(ClaimNames.AuthMethod, mfa ? "mfa" : "pwd"),
            new(ClaimNames.SecurityStamp, op.SecurityStamp.ToString()),
            new(ClaimNames.SupportGrant, grant.Id.ToString()),
        };
        var jwt = new JwtSecurityToken(auth["Issuer"] ?? "ecosys-payroll-dev", auth["Audience"] ?? "ecosys-payroll", claims, expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(jwt), expires);
    }
}

/// <summary>
/// Ecosys support sessions. Checks the grant on every request (so ending or expiring it stops the session at once),
/// gives the session only the grant's permissions, keeps it out of accounts, billing, keys and self-service, refuses
/// changes in a read-only session, and records every request in the customer's audit log.
/// </summary>
public sealed class SupportSessionMiddleware(RequestDelegate next, IServiceScopeFactory scopes)
{
    public async Task InvokeAsync(HttpContext http, TenantContext ctx, PayrollDbContext db)
    {
        var claim = http.User.FindFirstValue(ClaimNames.SupportGrant);
        if (claim is null) { await next(http); return; }
        if (!Guid.TryParse(claim, out var grantId) || ctx.TenantId is not { } tenantId || ctx.UserId is not { } operatorId) { await Refuse(http, 401, "SUPPORT_ACCESS_ENDED", "This support session isn't valid."); return; }

        Domain.Identity.SupportAccessGrant? grant;
        using (db.SuppressTenantIsolation())
            grant = await db.SupportAccessGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == grantId && g.TenantId == tenantId && g.OperatorUserId == operatorId, http.RequestAborted);
        if (grant is null || !grant.IsLive(DateTimeOffset.UtcNow))
        {
            await Refuse(http, 401, "SUPPORT_ACCESS_ENDED", "This support session has ended: the organisation ended it, it expired, or it was never approved.");
            return;
        }

        ctx.SupportGrantId = grant.Id;
        ctx.Roles = new HashSet<string>();
        ctx.Permissions = Domain.Identity.SupportAccess.PermissionsFor(grant.Scope, grant.IncludesPay);
        ctx.UserName = $"Ecosys support ({grant.OperatorName})";
        ctx.EmployeeId = null;
        ctx.LegalEntityIds = new HashSet<Guid>();

        var path = http.Request.Path;
        var allowed = Domain.Identity.SupportAccess.AlwaysAllowed.Any(p => path.StartsWithSegments(p));
        var write = !(HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method));
        if (!allowed && Domain.Identity.SupportAccess.OutOfBounds.Any(p => path.StartsWithSegments(p)))
        {
            await Refuse(http, 403, "SUPPORT_ACCESS_LIMIT", "Support sessions can't reach accounts and passwords, billing, API keys, personal-data requests or self-service.");
            await RecordAsync(grant, http, 403);
            return;
        }
        if (!allowed && write && grant.Scope == Domain.Identity.SupportAccessScope.ReadOnly)
        {
            await Refuse(http, 403, "SUPPORT_ACCESS_READ_ONLY", "This support session is read-only. Ask the organisation for access that allows changes.");
            await RecordAsync(grant, http, 403);
            return;
        }
        try { await next(http); }
        finally
        {
            // Polling for "who am I" and the subscription banner would drown the log; everything else is recorded.
            if (!(HttpMethods.IsGet(http.Request.Method) && (path.StartsWithSegments("/api/payroll/auth/me") || path.StartsWithSegments("/api/payroll/billing/status"))))
                await RecordAsync(grant, http, http.Response.StatusCode);
        }
    }

    /// <summary>Written through a separate unit of work, so a failed request can't take its audit row with it.</summary>
    private async Task RecordAsync(Domain.Identity.SupportAccessGrant grant, HttpContext http, int status)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
        using var isolationOff = db.SuppressTenantIsolation(); // its own scope has no tenant context; the row names the customer
        db.PayrollAuditLogs.Add(new Domain.Payroll.PayrollAuditLog
        {
            TenantId = grant.TenantId, ActorId = grant.OperatorUserId, ActorName = $"Ecosys support ({grant.OperatorName})", Action = "support.request",
            EntityType = nameof(Domain.Identity.SupportAccessGrant), EntityId = grant.Id, IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            Details = System.Text.Json.JsonSerializer.Serialize(new { method = http.Request.Method, path = Ecosys.Payroll.Infrastructure.Services.RequestMetrics.Normalise(http.Request.Path), status }),
        });
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static Task Refuse(HttpContext http, int status, string code, string detail)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { title = "Support session", status, code, detail });
    }
}

/// <summary>Maps domain exceptions to RFC 7807 problem responses without leaking internals.</summary>
public sealed class DomainExceptionHandler(ILogger<DomainExceptionHandler> log, Ecosys.Payroll.Infrastructure.Services.RequestMetrics metrics) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception ex, CancellationToken ct)
    {
        var (status, title, code) = ex switch
        {
            NotFoundException => (StatusCodes.Status404NotFound, "Not found", "NOT_FOUND"),
            ForbiddenException => (StatusCodes.Status403Forbidden, "Forbidden", "FORBIDDEN"),
            InvalidStateException => (StatusCodes.Status409Conflict, "Invalid state", "INVALID_STATE"),
            Domain.Billing.PlanLimitException p => (StatusCodes.Status402PaymentRequired, "Plan limit reached", p.Code),
            DomainException d => (StatusCodes.Status400BadRequest, "Validation failed", d.Code),
            Ecosys.Payroll.Engine.Rules.StatutoryConfigurationException => (StatusCodes.Status422UnprocessableEntity, "Statutory configuration error", "STATUTORY_CONFIG"),
            BadHttpRequestException => (StatusCodes.Status400BadRequest, "Bad request", "BAD_REQUEST"),
            Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Changed by someone else", "CONCURRENT_UPDATE"),
            _ => (0, "", ""),
        };
        if (status == 0) { log.LogError(ex, "Unhandled exception"); metrics.RecordError(http.Request.Method, http.Request.Path, ex); return false; }
        // Nothing was saved; the database message would only confuse.
        var detail = ex is Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
            ? "Someone else changed this record while you were working on it, so nothing was saved. Reload and try again."
            : ex.Message;
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(new { type = $"https://ecosys.example/problems/{code.ToLowerInvariant()}", title, status, detail, code }, ct);
        return true;
    }
}

public sealed record Page<T>(IReadOnlyList<T> Items, int Total, int Offset, int Limit);

/// <summary>
/// Reading uploads. Every file is size-checked before it is copied into memory (FileStore would refuse it later anyway),
/// and a request carries at most <see cref="MaxFiles"/> files; Program caps the whole request body at <see cref="MaxRequestBytes"/>.
/// </summary>
public static class Uploads
{
    public const int MaxFiles = 10;
    public const long MaxRequestBytes = 12 * 1024 * 1024;

    public static void EnsureSize(IFormFile f)
    {
        if (f.Length > Ecosys.Payroll.Infrastructure.Services.Hr.FileStore.MaxBytes)
            throw new DomainException($"'{f.FileName}' is larger than {Ecosys.Payroll.Infrastructure.Services.Hr.FileStore.MaxBytes / 1024 / 1024} MB.", "VALIDATION");
    }

    public static async Task<byte[]> ReadAsync(IFormFile f, CancellationToken ct)
    {
        EnsureSize(f);
        using var ms = new MemoryStream((int)f.Length);
        await f.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    public static void EnsureCount(IFormFileCollection files)
    {
        if (files.Count > MaxFiles) throw new DomainException($"Attach at most {MaxFiles} files at a time.", "VALIDATION");
    }
}

public static class Paging
{
    public static (int Offset, int Limit) Normalise(int? offset, int? limit) => (Math.Max(0, offset ?? 0), Math.Clamp(limit ?? 50, 1, 500));
}

/// <summary>Times every API request for the operator console's response-time and error-rate figures.</summary>
public sealed class RequestMetricsMiddleware(RequestDelegate next, Ecosys.Payroll.Infrastructure.Services.RequestMetrics metrics)
{
    public async Task InvokeAsync(HttpContext http)
    {
        if (!http.Request.Path.StartsWithSegments("/api")) { await next(http); return; }
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { await next(http); }
        finally { metrics.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, http.Response.StatusCode); }
    }
}
