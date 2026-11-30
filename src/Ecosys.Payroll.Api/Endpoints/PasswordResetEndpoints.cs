using System.Security.Cryptography;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record ForgotPasswordRequest(string? Organisation, string Email);
public sealed record CompletePasswordResetRequest(string Token, string NewPassword, string? Code = null);
public sealed record InspectPasswordResetRequest(string Token);

/// <summary>
/// "Forgot password": an emailed, single-use link that lets the user choose a new password. Local sign-in only; with the
/// shared Ecosys identity provider, passwords are reset there. An account with an authenticator app must also give a
/// current code to reset, so a mailbox alone can neither sign in nor change the password (and lock the owner out).
/// Wrong codes count towards the sign-in lockout; someone who has lost the authenticator asks an administrator.
/// </summary>
public static class PasswordResetEndpoints
{
    public const string RateLimit = "password-reset";
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);
    /// <summary>For an account someone else opened: the person may not read their email within the hour.</summary>
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(3);
    /// <summary>A second request inside this window sends nothing, so the endpoint cannot be used to flood a mailbox.</summary>
    private static readonly TimeSpan ResendInterval = TimeSpan.FromMinutes(1);
    /// <summary>Without an organisation code, at most this many accounts sharing the email address get a link.</summary>
    private const int MaxAccountsPerRequest = 10;

    public static void MapPasswordReset(this RouteGroupBuilder auth)
    {
        // Always 204, so it cannot be used to find out who has an account. Without an organisation code, every account
        // with that email gets its own link naming its organisation: people forget the code as often as the password.
        auth.MapPost("/password/forgot", async (ForgotPasswordRequest req, PayrollDbContext db, NotificationService notify, IConfiguration config,
            IWebHostEnvironment env, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (config["Auth:Mode"] == "Ecosys") return Results.NotFound();
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var slug = (req.Organisation ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@')) return Results.NoContent();
            using var isolationOff = db.SuppressTenantIsolation();
            var now = DateTimeOffset.UtcNow;
            var accounts = await db.Users
                .Where(u => u.Email == email && u.IsActive && u.PasswordHash != null)
                .Join(db.Tenants.Where(t => t.IsActive && (slug == "" || t.Slug == slug)), u => u.TenantId, t => t.Id, (u, t) => new { u, t })
                .OrderBy(x => x.t.Name).Take(MaxAccountsPerRequest).ToListAsync(ct);
            foreach (var (user, tenant) in accounts.Select(x => (x.u, x.t)))
            {
                // A normal link sent under a minute ago; a longer-lived invitation link is simply replaced.
                if (user.PasswordResetExpiresAt is { } exp && exp > now.Add(TokenLifetime - ResendInterval) && exp <= now.Add(TokenLifetime)) continue;
                var link = IssueLink(user, config, now, TokenLifetime);
                notify.Send(NotificationChannel.Email, user.Email, user.DisplayName, "auth.password.reset.link",
                    new Dictionary<string, string?> { ["email"] = user.Email, ["organisation"] = tenant.Name, ["organisation_code"] = tenant.Slug, ["link"] = link }, nameof(User), user.Id, tenant.Id);
                db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = tenant.Id, ActorId = user.Id, ActorName = user.Email, Action = "auth.password.reset.requested", EntityType = nameof(User), EntityId = user.Id });
                if (env.IsDevelopment()) logs.CreateLogger("PasswordReset").LogInformation("Password reset link for {Email} in {Slug}: {Link}", user.Email, tenant.Slug, link);
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting(RateLimit);

        // Lets the reset page say up front whether the link still works and whether to ask for an authenticator code.
        // POST, so the token stays out of URLs in server logs.
        auth.MapPost("/password/reset/inspect", async (InspectPasswordResetRequest req, PayrollDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            if (config["Auth:Mode"] == "Ecosys") return Results.NotFound();
            var (user, _) = await FindAsync(db, req.Token, DateTimeOffset.UtcNow, ct);
            return user is null ? InvalidLink() : Results.Ok(new { mfaRequired = AuthenticatorAtReset(user) });
        }).AllowAnonymous().RequireRateLimiting(RateLimit);

        auth.MapPost("/password/reset", async (CompletePasswordResetRequest req, PayrollDbContext db, NotificationService notify, SessionValidator sessions,
            IConfiguration config, CancellationToken ct) =>
        {
            if (config["Auth:Mode"] == "Ecosys") return Results.NotFound();
            var now = DateTimeOffset.UtcNow;
            var (user, tenant) = await FindAsync(db, req.Token, now, ct);
            if (user is null || tenant is null) return InvalidLink();

            // Authenticator first, so a mailbox alone learns nothing about the password rules either.
            long? step = null;
            if (AuthenticatorAtReset(user))
            {
                if (user.LockedUntil is { } until && until > now)
                    return Results.Json(new { title = "Account temporarily locked", status = 429, code = "ACCOUNT_LOCKED",
                        detail = $"Too many incorrect codes. Try again in {Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes))} minute(s), or ask an administrator to unlock your account." }, statusCode: 429);
                if (string.IsNullOrWhiteSpace(req.Code))
                    return Results.Json(new { title = "Authentication code required", status = 400, code = "MFA_CODE_REQUIRED", detail = "Enter the 6-digit code from your authenticator app." }, statusCode: 400);
                step = Totp.Match(user.MfaSecret!, req.Code, now);
                if (step is null || step <= user.LastTotpStep)
                {
                    // Same counter and lockout as sign-in. The link stays valid, so a mistyped code doesn't cost a new email.
                    db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = tenant.Id, ActorId = user.Id, ActorName = user.Email, Action = "auth.password.reset.mfa_failed", EntityType = nameof(User), EntityId = user.Id });
                    if (++user.FailedLoginCount >= config.GetValue("Auth:MaxFailedLogins", 5))
                    {
                        var minutes = config.GetValue("Auth:LockoutMinutes", 15);
                        user.FailedLoginCount = 0; user.LockedUntil = now.AddMinutes(minutes);
                        db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = tenant.Id, ActorId = user.Id, ActorName = user.Email, Action = "auth.locked", EntityType = nameof(User), EntityId = user.Id, Details = $"{{\"until\":\"{user.LockedUntil:O}\",\"via\":\"password-reset\"}}" });
                        notify.Send(NotificationChannel.Email, user.Email, user.DisplayName, "auth.locked", new Dictionary<string, string?>
                        {
                            ["time"] = NotificationService.LocalTime(now), ["reason"] = "after several incorrect authenticator codes on a password reset", ["minutes"] = minutes.ToString(),
                            ["advice"] = "someone may have access to your email: tell your administrator",
                        }, nameof(User), user.Id, tenant.Id);
                    }
                    await db.SaveChangesAsync(ct);
                    return Results.Json(new { title = "Invalid authentication code", status = 400, code = "MFA_CODE_INVALID", detail = "The authentication code is incorrect, has expired or was already used. Wait for the next code." }, statusCode: 400);
                }
            }

            if (PasswordPolicy.Validate(req.NewPassword, user.Email, user.DisplayName) is { } why) return Results.Problem(why, statusCode: 400, title: "Password not accepted");
            if (user.PasswordHash is not null && PasswordHasher.Verify(req.NewPassword, user.PasswordHash))
                return Results.Problem("Choose a password you haven't just used.", statusCode: 400, title: "Password not accepted");

            user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
            user.PasswordResetTokenHash = null; user.PasswordResetExpiresAt = null;
            user.PasswordChangedAt = now; user.MustChangePassword = false;
            user.FailedLoginCount = 0; user.LockedUntil = null;
            if (step is not null) user.LastTotpStep = step; // the code can't then be replayed to sign in
            // The link reached the mailbox, which is what confirming the address proves.
            if (user.EmailVerificationTokenHash is not null) { user.EmailVerificationTokenHash = null; user.EmailVerificationExpiresAt = null; user.EmailVerifiedAt = now; }
            user.RotateSecurityStamp(); // signs out every session
            db.PayrollAuditLogs.Add(new PayrollAuditLog { TenantId = tenant.Id, ActorId = user.Id, ActorName = user.Email, Action = "auth.password.reset.completed", EntityType = nameof(User), EntityId = user.Id, Details = user.MfaEnabled ? "{\"mfa\":true}" : null });
            notify.Send(NotificationChannel.Email, user.Email, user.DisplayName, "auth.password.changed",
                new Dictionary<string, string?> { ["email"] = user.Email, ["organisation"] = tenant.Name, ["time"] = NotificationService.LocalTime(now) }, nameof(User), user.Id, tenant.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(user.Id);
            return Results.Ok(new { slug = tenant.Slug, email = user.Email, mfaEnabled = user.MfaEnabled });
        }).AllowAnonymous().RequireRateLimiting(RateLimit);
    }

    /// <summary>
    /// A reset asks for the authenticator code, so a mailbox alone can't take over the account. With the email method
    /// the code would go to that same mailbox and prove nothing more than the link does, so none is asked for.
    /// </summary>
    private static bool AuthenticatorAtReset(User user) => user.MfaEnabled && user.MfaMethod == MfaMethod.Authenticator;

    /// <summary>The account a live reset link belongs to, or nulls if the link is unknown, used, expired or the account is closed.</summary>
    private static async Task<(User? User, Tenant? Tenant)> FindAsync(PayrollDbContext db, string? token, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return (null, null);
        var hash = SignupEndpoints.Hash(token);
        User? user; Tenant? tenant;
        using (db.SuppressTenantIsolation())
        {
            user = await db.Users.FirstOrDefaultAsync(u => u.PasswordResetTokenHash == hash, ct);
            tenant = user is null ? null : await db.Tenants.FirstOrDefaultAsync(t => t.Id == user.TenantId, ct);
        }
        return user is null || tenant is null || !user.IsActive || !tenant.IsActive || user.PasswordResetExpiresAt is not { } exp || exp < now ? (null, null) : (user, tenant);
    }

    private static IResult InvalidLink() =>
        Results.Json(new { title = "Link not valid", status = 400, code = "RESET_LINK_INVALID", detail = "This reset link has expired or was already used. Request a new one from the sign-in page." }, statusCode: 400);

    /// <summary>Starts a reset: stores the hash of a new single-use token on the account and returns the link to email.</summary>
    public static string IssueLink(User user, IConfiguration config, DateTimeOffset now) => IssueLink(user, config, now, TokenLifetime);

    /// <summary>Any other way of setting the password makes an outstanding reset link useless.</summary>
    public static void ClearResetToken(User u) { u.PasswordResetTokenHash = null; u.PasswordResetExpiresAt = null; }

    /// <summary>Gives the user a single-use link to choose a password, replacing any earlier one. Only its hash is stored.</summary>
    public static string IssueLink(User user, IConfiguration config, DateTimeOffset now, TimeSpan lifetime)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        user.PasswordResetTokenHash = SignupEndpoints.Hash(token);
        user.PasswordResetExpiresAt = now.Add(lifetime);
        return Link(config, token);
    }

    /// <summary>
    /// Opens (or re-opens) an account for its owner: a password nobody knows, replaced when they follow the returned
    /// single-use link. Used wherever someone else creates the account, so no administrator ever learns its password.
    /// </summary>
    public static string Invite(User user, IConfiguration config, DateTimeOffset now)
    {
        user.PasswordHash = PasswordHasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        user.MustChangePassword = false; user.PasswordChangedAt = null;
        return IssueLink(user, config, now, InvitationLifetime);
    }

    /// <summary>The owner hasn't yet signed in or chosen a password, so an invitation can be (re)sent.</summary>
    public static bool AwaitingFirstSignIn(User user) => user.LastLoginAt is null && user.PasswordChangedAt is null;

    /// <summary>An invitation went out under a minute ago: sending another would only flood the mailbox.</summary>
    public static bool InvitedJustNow(User user, DateTimeOffset now) =>
        user.PasswordResetExpiresAt is { } exp && exp > now.Add(InvitationLifetime - ResendInterval);

    /// <summary>"Pending" while the owner's invitation link still works, "Expired" once it lapsed unused, otherwise null.</summary>
    public static string? InvitationState(User user, DateTimeOffset now) => InvitationState(user.LastLoginAt, user.PasswordChangedAt, user.PasswordResetExpiresAt, now);

    public static string? InvitationState(DateTimeOffset? lastLoginAt, DateTimeOffset? passwordChangedAt, DateTimeOffset? linkExpiresAt, DateTimeOffset now) =>
        lastLoginAt is not null || passwordChangedAt is not null || linkExpiresAt is not { } exp ? null : exp > now ? "Pending" : "Expired";

    private static string Link(IConfiguration config, string token) =>
        $"{(config["Payroll:PortalUrl"] ?? "https://payroll.ecosys.example").TrimEnd('/')}/reset-password?token={token}";
}
