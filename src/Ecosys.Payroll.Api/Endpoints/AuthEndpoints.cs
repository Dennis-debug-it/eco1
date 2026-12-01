using System.Security.Claims;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record LoginRequest(string Tenant, string Email, string Password, string? Code = null);
public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt, MeResponse User);
public sealed record MeResponse(Guid Id, string Email, string DisplayName, Guid TenantId, string TenantName, Guid? EmployeeId, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, IReadOnlyList<Guid> LegalEntityIds, bool MfaEnabled = false, bool MfaRequired = false, bool MfaSatisfied = false, bool MustChangePassword = false, string? TenantSlug = null, SupportSessionInfo? Support = null, string? MfaMethod = null);
public sealed record SupportSessionInfo(Guid GrantId, string OperatorName, string Scope, bool IncludesPay, DateTimeOffset ExpiresAt, bool BreakGlass);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
/// <param name="Temporary">Issue a one-time password to hand over in person instead of emailing a link. Employee-only accounts.</param>
public sealed record ResetPasswordRequest(bool Temporary = false);
public sealed record DisableMfaRequest(string Code, string Password);
public sealed record UpdateUserRequest(string DisplayName, List<string> Roles, Guid? EmployeeId, List<Guid>? LegalEntityIds, bool IsActive, string? Phone = null);
/// <param name="Password">Only for employee-only accounts (people without a work mailbox): a password the administrator hands
/// over, changed at first sign-in. Leave it out to email an invitation link instead; staff accounts are always invited.</param>
public sealed record CreateUserRequest(string Email, string DisplayName, string? Password, List<string> Roles, Guid? EmployeeId, List<Guid>? LegalEntityIds, string? Phone = null);
public sealed record MfaCode(string Code);
/// <summary>Method "Authenticator" (default) or "Email".</summary>
public sealed record MfaSetupRequest(MfaMethod? Method);
/// <summary>Authenticator: the secret to add to the app. Email: where the code went.</summary>
public sealed record MfaSetupResponse(string? Secret, string? ProvisioningUri, string Method = "Authenticator", string? SentTo = null, int? ResendInSeconds = null);

public static class AuthEndpoints
{
    public static void MapAuth(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/auth");
        g.MapPasswordReset();

        // Local development identity. In Auth:Mode=Ecosys this endpoint is disabled and tokens come from the platform IdP.
        g.MapPost("/login", async (LoginRequest req, PayrollDbContext db, TokenService tokens, IConfiguration config, NotificationService notify, OneTimeCodes codes, CancellationToken ct) =>
        {
            if (config["Auth:Mode"] == "Ecosys") return Results.Problem("Local login is disabled; sign in through Ecosys identity.", statusCode: 400);
            using var isolationOff = db.SuppressTenantIsolation();
            var now = DateTimeOffset.UtcNow;
            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Slug == (req.Tenant ?? "").ToLowerInvariant() && t.IsActive, ct);
            var user = tenant is null ? null : await db.Users.FirstOrDefaultAsync(u => u.TenantId == tenant.Id && u.Email == (req.Email ?? "").ToLowerInvariant() && u.IsActive, ct);
            void Log(string action, string? details = null) =>
                db.PayrollAuditLogs.Add(new Domain.Payroll.PayrollAuditLog { TenantId = tenant!.Id, ActorId = user?.Id, ActorName = user?.DisplayName ?? req.Email, Action = action, EntityType = "User", EntityId = user?.Id, Details = details });

            if (user?.LockedUntil is { } until && until > now)
            {
                Log("auth.login.locked");
                await db.SaveChangesAsync(ct);
                return Locked(until, now);
            }

            // A wrong password and a wrong authenticator code both count towards the lockout.
            async Task<IResult> FailAsync(string action, IResult response)
            {
                if (tenant is null) return response;
                Log(action);
                if (user is not null && ++user.FailedLoginCount >= config.GetValue("Auth:MaxFailedLogins", 5))
                {
                    user.FailedLoginCount = 0;
                    user.LockedUntil = now.AddMinutes(config.GetValue("Auth:LockoutMinutes", 15));
                    Log("auth.locked", $"{{\"until\":\"{user.LockedUntil:O}\"}}");
                    notify.Send(Domain.Payroll.NotificationChannel.Email, user.Email, user.DisplayName, "auth.locked", new Dictionary<string, string?>
                    {
                        ["time"] = NotificationService.LocalTime(now), ["reason"] = "after several failed sign-in attempts",
                        ["minutes"] = config.GetValue("Auth:LockoutMinutes", 15).ToString(), ["advice"] = "tell your administrator",
                    }, nameof(User), user.Id, tenant.Id);
                    await db.SaveChangesAsync(ct);
                    return Locked(user.LockedUntil.Value, now);
                }
                await db.SaveChangesAsync(ct);
                return response;
            }

            if (tenant is null || user?.PasswordHash is null) PasswordHasher.SpendEquivalentTime(req.Password ?? ""); // same time as a real check
            if (tenant is null || user?.PasswordHash is null || !PasswordHasher.Verify(req.Password ?? "", user.PasswordHash))
                return await FailAsync("auth.login.failed", Results.Problem("Invalid tenant, email or password.", statusCode: 401, title: "Unauthorised"));
            // Self-service sign-ups confirm their email before the first sign-in (checked after the password, so it reveals nothing).
            if (user.EmailVerificationTokenHash is not null)
                return Results.Json(new { title = "Confirm your email address", status = 403, code = "EMAIL_NOT_VERIFIED", detail = "Open the confirmation link we emailed you, then sign in. Didn't get it? Request a new link below." }, statusCode: 403);
            if (user.MfaEnabled && user.MfaMethod == MfaMethod.Email)
            {
                // Password first, then a code by email. Signing in again without a code sends a new one (at most once a minute).
                if (string.IsNullOrWhiteSpace(req.Code))
                {
                    var send = codes.Send(user, "sign in to Ecosys Payroll", now);
                    if (send.Sent) Log("auth.mfa.code_sent", "{\"method\":\"email\"}");
                    await db.SaveChangesAsync(ct);
                    return Results.Json(new
                    {
                        title = "Verification code sent", status = 401, code = "MFA_CODE_REQUIRED", method = "Email", sentTo = send.SentTo, resendInSeconds = send.ResendInSeconds,
                        detail = send.Sent ? $"We emailed a 6-digit code to {send.SentTo}. It expires in 10 minutes." : $"We emailed a code to {send.SentTo} moments ago. It expires 10 minutes after it was sent.",
                    }, statusCode: 401);
                }
                if (!OneTimeCodes.Consume(user, req.Code, now))
                    return await FailAsync("auth.mfa.failed", Results.Json(new { title = "Invalid verification code", status = 401, code = "MFA_CODE_INVALID", method = "Email",
                        detail = "The code is incorrect, has expired or was already used. Check the latest email, or send a new code." }, statusCode: 401));
            }
            else if (user.MfaEnabled)
            {
                if (string.IsNullOrWhiteSpace(req.Code))
                    return Results.Json(new { title = "Authentication code required", status = 401, code = "MFA_CODE_REQUIRED", method = "Authenticator", detail = "Enter the 6-digit code from your authenticator app." }, statusCode: 401);
                var step = Totp.Match(user.MfaSecret!, req.Code, now);
                if (step is null || step <= user.LastTotpStep) // a code that was already used to sign in is rejected (RFC 6238 section 5.2)
                    return await FailAsync("auth.mfa.failed", Results.Json(new { title = "Invalid authentication code", status = 401, code = "MFA_CODE_INVALID", detail = "The authentication code is incorrect, has expired or was already used. Wait for the next code." }, statusCode: 401));
                user.LastTotpStep = step;
            }

            user.LastLoginAt = now;
            user.FailedLoginCount = 0;
            user.LockedUntil = null;
            var (token, expires) = tokens.Issue(user, tenant, mfa: user.MfaEnabled);
            Log("auth.login", user.MfaEnabled ? "{\"mfa\":true}" : null);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new LoginResponse(token, expires, Me(user, tenant, config, user.MfaEnabled)));
        }).AllowAnonymous().RequireRateLimiting(LoginRateLimit);

        // ---- Passwords and sessions ----
        g.MapPost("/password", async (ChangePasswordRequest body, HttpContext http, ITenantContext ctx, PayrollDbContext db, TokenService tokens, SessionValidator sessions, AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            if (user.PasswordHash is null || !PasswordHasher.Verify(body.CurrentPassword ?? "", user.PasswordHash))
                return Results.Problem("Your current password is incorrect.", statusCode: 400, title: "Incorrect password");
            if (body.NewPassword == body.CurrentPassword) return Results.Problem("Choose a password you haven't just used.", statusCode: 400, title: "Password not accepted");
            if (PasswordPolicy.Validate(body.NewPassword, user.Email, user.DisplayName) is { } why) return Results.Problem(why, statusCode: 400, title: "Password not accepted");
            user.PasswordHash = PasswordHasher.Hash(body.NewPassword);
            user.PasswordChangedAt = DateTimeOffset.UtcNow;
            user.MustChangePassword = false;
            PasswordResetEndpoints.ClearResetToken(user);
            user.RotateSecurityStamp(); // signs out every other session
            audit.Record("auth.password.changed", nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(user.Id);
            var tenant = await db.Tenants.FirstAsync(t => t.Id == user.TenantId, ct);
            var mfa = http.User.FindFirst(ClaimNames.AuthMethod)?.Value == "mfa";
            var (token, expires) = tokens.Issue(user, tenant, mfa);
            return Results.Ok(new LoginResponse(token, expires, Me(user, tenant, config, mfa)));
        }).RequireAuthorization();

        g.MapPost("/sessions/revoke", async (ITenantContext ctx, PayrollDbContext db, SessionValidator sessions, AuditService audit, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            user.RotateSecurityStamp();
            audit.Record("auth.sessions.revoked", nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(user.Id);
            return Results.NoContent();
        }).RequireAuthorization();

        // What the sign-in page may show before anyone is signed in. Demo hints only on servers that load demo data.
        g.MapGet("/options", (IConfiguration config, IHostEnvironment env, Ecosys.Payroll.Infrastructure.Services.Saas.SaasOptions saas) => Results.Ok(new
        {
            // The sign-in page lists the demo accounts and their password only on a developer machine. Elsewhere (a demo
            // or shared server) the accounts may exist, but the page doesn't advertise them.
            demo = config.GetValue("Payroll:SeedDemoData", false) && env.IsDevelopment(),
            // Matches the seeding rule in Program.cs: the demo operator account exists only in Development.
            demoOperator = config.GetValue("Payroll:SeedDemoData", false) && env.IsDevelopment(),
            localLogin = config["Auth:Mode"] != "Ecosys",
            signup = saas.Enabled && saas.SignupEnabled,
        })).AllowAnonymous();

        g.MapGet("/me", async (HttpContext http, ITenantContext ctx, PayrollDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            // A support session: the operator isn't a user of this organisation, so describe the session instead.
            if (ctx.SupportGrantId is { } grantId)
            {
                var g = await db.SupportAccessGrants.AsNoTracking().FirstAsync(x => x.Id == grantId, ct);
                var t = await db.Tenants.FirstAsync(x => x.Id == ctx.TenantId, ct);
                return Results.Ok(new MeResponse(g.OperatorUserId, http.User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Email) ?? "", ctx.UserName ?? "Ecosys support",
                    t.Id, t.Name, null, [], ctx.Permissions.Order().ToList(), [], MfaSatisfied: true, TenantSlug: t.Slug,
                    Support: new SupportSessionInfo(g.Id, g.OperatorName, g.Scope.ToString(), g.IncludesPay, g.ExpiresAt!.Value, g.BreakGlass)));
            }
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct);
            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == ctx.TenantId, ct);
            if (user is null || tenant is null) return Results.Unauthorized();
            return Results.Ok(Me(user, tenant, config, http.User.FindFirst(ClaimNames.AuthMethod)?.Value == "mfa"));
        }).RequireAuthorization();

        // Linking your own account to your employee record, so a staff account (an administrator, payroll or HR) can use
        // My workspace: leave, dependants, payslips. Only to the record carrying the account's own email address, never to
        // someone else's, and only for holders of salary.read: self-service shows that record's pay, so for anyone else
        // (HR administrators) a tenant administrator links it under Users & roles. Not in a support session (/auth is out
        // of bounds there) and not for operators.
        g.MapGet("/link-employee", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var (user, match, why) = await EmployeeLinkCandidateAsync(ctx, db, ct);
            return Results.Ok(new { linked = user.EmployeeId is not null, canLink = match is not null, why,
                employee = match is null ? null : new { match.Id, match.EmployeeNumber, fullName = $"{match.FirstName} {match.LastName}", match.JobTitle } });
        }).RequireAuthorization();
        g.MapPost("/link-employee", async (HttpContext http, ITenantContext ctx, PayrollDbContext db, TokenService tokens, AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            var (user, match, why) = await EmployeeLinkCandidateAsync(ctx, db, ct);
            if (match is null) return Results.Problem(why, statusCode: 400, title: "Can't link your employee record");
            var mfa = http.User.FindFirst(ClaimNames.AuthMethod)?.Value == "mfa";
            if (MfaRequired(user, config) && !mfa) return Results.Problem("Sign in with two-step verification first.", statusCode: 403, title: "Two-step verification required");
            user.EmployeeId = match.Id;
            audit.Record("user.employee.linked", nameof(User), user.Id, new { employeeId = match.Id, match.EmployeeNumber, self = true });
            await db.SaveChangesAsync(ct);
            var tenant = await db.Tenants.FirstAsync(t => t.Id == user.TenantId, ct);
            // The employee link travels in the token, so hand back one that carries it.
            if (config["Auth:Mode"] == "Ecosys") return Results.Ok(new { signInAgain = true });
            var (token, expires) = tokens.Issue(user, tenant, mfa);
            return Results.Ok(new LoginResponse(token, expires, Me(user, tenant, config, mfa)));
        }).RequireAuthorization();

        // ---- MFA (TOTP) enrolment: setup → enable with a valid code (returns an MFA-satisfied token) ----
        // Email: sends a code to the account's address (call again to resend, at most once a minute).
        g.MapPost("/mfa/setup", async (MfaSetupRequest? body, ITenantContext ctx, PayrollDbContext db, AuditService audit, OneTimeCodes codes, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            if (user.MfaEnabled) return Results.Problem("MFA is already enabled. Disable it first to re-enrol.", statusCode: 409);
            var method = body?.Method ?? MfaMethod.Authenticator;
            if (method == MfaMethod.Email)
            {
                // Operator accounts reach every customer: they keep the stronger authenticator app.
                if (user.Roles.Any(Roles.IsPlatform)) return Results.Problem("Operator accounts use an authenticator app for two-step verification.", statusCode: 400, title: "Use an authenticator app");
                if (user.MfaMethod != MfaMethod.Email) OneTimeCodes.Clear(user);
                user.MfaMethod = MfaMethod.Email; user.MfaSecret = null;
                var send = codes.Send(user, "turn on two-step verification", DateTimeOffset.UtcNow);
                if (send.Sent) audit.Record("auth.mfa.setup", nameof(User), user.Id, new { method = "email" });
                await db.SaveChangesAsync(ct);
                return Results.Ok(new MfaSetupResponse(null, null, nameof(MfaMethod.Email), send.SentTo, send.ResendInSeconds));
            }
            user.MfaMethod = MfaMethod.Authenticator;
            OneTimeCodes.Clear(user);
            user.MfaSecret = Totp.NewSecret();
            audit.Record("auth.mfa.setup", nameof(User), user.Id, new { method = "authenticator" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new MfaSetupResponse(user.MfaSecret, Totp.ProvisioningUri(user.MfaSecret, user.Email)));
        }).RequireAuthorization();

        // Email method: a code to confirm turning two-step verification off.
        g.MapPost("/mfa/code", async (ITenantContext ctx, PayrollDbContext db, OneTimeCodes codes, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            if (!user.MfaEnabled || user.MfaMethod != MfaMethod.Email) return Results.Problem("Your codes come from your authenticator app.", statusCode: 409);
            var send = codes.Send(user, "turn off two-step verification", DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { send.SentTo, send.ResendInSeconds, send.Sent });
        }).RequireAuthorization();

        g.MapPost("/mfa/enable", async (MfaCode body, ITenantContext ctx, PayrollDbContext db, TokenService tokens, AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            if (user.MfaEnabled) return Results.Problem("MFA is already enabled.", statusCode: 409);
            var email = user.MfaMethod == MfaMethod.Email;
            if (email ? user.MfaCodeHash is null : user.MfaSecret is null) return Results.Problem("Call /auth/mfa/setup first.", statusCode: 409);
            if (email ? !OneTimeCodes.Consume(user, body.Code, DateTimeOffset.UtcNow) : !Totp.Verify(user.MfaSecret!, body.Code, DateTimeOffset.UtcNow))
                return Results.Problem(email ? "The code is incorrect or has expired. Check the latest email, or send a new code." : "The authentication code is incorrect.", statusCode: 400, title: "Invalid code");
            user.MfaEnabled = true;
            audit.Record("auth.mfa.enabled", nameof(User), user.Id, new { method = email ? "email" : "authenticator" });
            await db.SaveChangesAsync(ct);
            var tenant = await db.Tenants.FirstAsync(t => t.Id == user.TenantId, ct);
            var (token, expires) = tokens.Issue(user, tenant, mfa: true);
            return Results.Ok(new LoginResponse(token, expires, Me(user, tenant, config, true)));
        }).RequireAuthorization();

        // Turning off the second factor needs the password as well as a code, signs out every session, and is refused where
        // the role requires MFA (lost devices go through an administrator's reset instead).
        g.MapPost("/mfa/disable", async (DisableMfaRequest body, ITenantContext ctx, PayrollDbContext db, TokenService tokens, SessionValidator sessions, NotificationService notify,
            AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
            if (!user.MfaEnabled) return Results.Problem("Two-step verification is not turned on.", statusCode: 409);
            if (MfaRequired(user, config))
                return Results.Problem("Your role requires two-step verification, so it can't be turned off. If you've lost your device, ask an administrator to reset it.", statusCode: 403, title: "Two-step verification required");
            if (user.PasswordHash is null || !PasswordHasher.Verify(body.Password ?? "", user.PasswordHash))
                return Results.Problem("Your password is incorrect.", statusCode: 400, title: "Incorrect password");
            var ok = user.MfaMethod == MfaMethod.Email ? OneTimeCodes.Consume(user, body.Code, DateTimeOffset.UtcNow) : Totp.Verify(user.MfaSecret!, body.Code, DateTimeOffset.UtcNow);
            if (!ok) return Results.Problem("The code is incorrect or has expired.", statusCode: 400);
            user.MfaEnabled = false; user.MfaSecret = null; user.LastTotpStep = null; user.MfaMethod = MfaMethod.Authenticator; OneTimeCodes.Clear(user);
            user.RotateSecurityStamp(); // tokens that still say "mfa" must not outlive the second factor
            audit.Record("auth.mfa.disabled", nameof(User), user.Id);
            notify.Send(NotificationChannel.Email, user.Email, user.DisplayName, "auth.mfa.disabled", new Dictionary<string, string?> { ["email"] = user.Email, ["time"] = NotificationService.LocalTime(DateTimeOffset.UtcNow) },
                nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(user.Id);
            var tenant = await db.Tenants.FirstAsync(t => t.Id == user.TenantId, ct);
            var (token, expires) = tokens.Issue(user, tenant, mfa: false);
            return Results.Ok(new LoginResponse(token, expires, Me(user, tenant, config, false)));
        }).RequireAuthorization();

        g.MapPost("/users/{id:guid}/mfa/reset", async (Guid id, ITenantContext ctx, PayrollDbContext db, SessionValidator sessions, NotificationService notify, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            if (id == ctx.UserId) return Results.Problem("Use your own MFA settings to change your enrolment.", statusCode: 400);
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException(nameof(User), id);
            if (user.Roles.Any(Roles.IsPlatform)) return Results.Problem(OperatorRolesElsewhere, statusCode: 403);
            RequireCanManage(ctx, user.Roles);
            user.MfaEnabled = false; user.MfaSecret = null; user.LastTotpStep = null; user.MfaMethod = MfaMethod.Authenticator; OneTimeCodes.Clear(user);
            user.RotateSecurityStamp();
            audit.Record("auth.mfa.reset", nameof(User), id, new { by = ctx.UserName });
            notify.Send(NotificationChannel.Email, user.Email, user.DisplayName, "auth.mfa.reset", new Dictionary<string, string?> { ["by"] = ctx.UserName, ["email"] = user.Email }, nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(user.Id);
            return Results.NoContent();
        }).RequireAuthorization();

        g.MapGet("/users", async (ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var now = DateTimeOffset.UtcNow;
            var linked = await db.Users.Where(u => u.EmployeeId != null).Select(u => u.EmployeeId!.Value).ToListAsync(ct);
            var names = await db.Employees.Where(e => linked.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => $"{e.FirstName} {e.LastName} ({e.EmployeeNumber})", ct);
            return Results.Ok((await db.Users.OrderBy(u => u.Email).Select(u => new { u.Id, u.Email, u.DisplayName, u.Roles, u.EmployeeId, u.LegalEntityIds, u.IsActive, u.LastLoginAt, u.MfaEnabled, mfaMethod = u.MfaEnabled ? u.MfaMethod.ToString() : null, u.Phone, u.LockedUntil, u.MustChangePassword, u.PasswordChangedAt, u.PasswordResetExpiresAt }).ToListAsync(ct))
                .Select(u => new { u.Id, u.Email, u.DisplayName, u.Roles, u.EmployeeId, employee = u.EmployeeId is { } le && names.TryGetValue(le, out var n) ? n : null, u.LegalEntityIds, u.IsActive, u.LastLoginAt, u.MfaEnabled, u.mfaMethod, u.Phone, u.LockedUntil, u.MustChangePassword, u.PasswordChangedAt,
                    invitation = PasswordResetEndpoints.InvitationState(u.LastLoginAt, u.PasswordChangedAt, u.PasswordResetExpiresAt, now),
                    invitationExpiresAt = u.LastLoginAt == null && u.PasswordChangedAt == null ? u.PasswordResetExpiresAt : null }));
        }).RequireAuthorization();

        // A new account. Its owner chooses the password from an emailed invitation link, so no administrator knows it; an
        // employee-only account may instead get a password the administrator hands over (changed at first sign-in).
        g.MapPost("/users", async (CreateUserRequest req, ITenantContext ctx, PayrollDbContext db, AuditService audit, SubscriptionService subs,
            NotificationService notify, IConfiguration config, IWebHostEnvironment env, ILoggerFactory logs, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var bad = req.Roles.Except(Roles.All).ToList();
            if (bad.Count > 0) return Results.Problem($"Unknown roles: {string.Join(", ", bad)}", statusCode: 400);
            // Operator roles and operator accounts are managed only in the operator console.
            if (req.Roles.Any(Roles.IsPlatform)) return Results.Problem(OperatorRolesElsewhere, statusCode: 403);
            RequireCanManage(ctx, req.Roles);
            var invite = string.IsNullOrEmpty(req.Password);
            if (!invite && !EmployeeOnly(req.Roles))
                return Results.Problem("Accounts with more than employee access get an emailed invitation, so that only their owner knows the password. Leave the password out.", statusCode: 400, title: "Send an invitation instead");
            if (!invite && PasswordPolicy.Validate(req.Password!, req.Email, req.DisplayName) is { } why) return Results.Problem(why, statusCode: 400, title: "Password not accepted");
            if (invite && config["Auth:Mode"] == "Ecosys") return Results.Problem("Accounts sign in through the shared Ecosys identity service on this server.", statusCode: 400);
            if (req.EmployeeId is { } emp && !await db.Employees.AnyAsync(e => e.Id == emp, ct)) return Results.Problem("Unknown employee.", statusCode: 400);
            if (req.EmployeeId is { } taken && await db.Users.AnyAsync(x => x.EmployeeId == taken, ct)) return Results.Problem("That employee is already linked to another account.", statusCode: 409);
            if (await PayAccessProblemAsync(ctx, db, req.Email, req.EmployeeId, knownPassword: !invite, ct) is { } payProblem)
                return Results.Problem(payProblem, statusCode: 403, title: "Link needs pay access");
            if (await db.Users.AnyAsync(x => x.Email == req.Email.ToLowerInvariant(), ct)) return Results.Problem("A user with that email already exists.", statusCode: 409);
            if (req.Roles.Any(r => r != Roles.Employee)) await subs.EnsureCanAddUsersAsync(1, ct);
            var u = new User { Email = req.Email.ToLowerInvariant(), DisplayName = req.DisplayName, Roles = req.Roles, EmployeeId = req.EmployeeId, LegalEntityIds = req.LegalEntityIds ?? [], Phone = Phone(req.Phone) };
            if (invite) await InviteAsync(u, ctx, db, notify, config, env, logs, ct);
            else { u.PasswordHash = PasswordHasher.Hash(req.Password!); u.MustChangePassword = true; }
            db.Users.Add(u);
            audit.Record("user.created", nameof(User), u.Id, new { u.Email, u.Roles, invited = invite });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/payroll/auth/users/{u.Id}", new { u.Id, u.Email, u.DisplayName, u.Roles, u.EmployeeId, invited = invite });
        }).RequireAuthorization();

        // For someone whose invitation expired or went astray: a fresh link, replacing the old one. Only until they first
        // sign in; after that it's a password reset.
        g.MapPost("/users/{id:guid}/invite", async (Guid id, ITenantContext ctx, PayrollDbContext db, AuditService audit, NotificationService notify,
            IConfiguration config, IWebHostEnvironment env, ILoggerFactory logs, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(User), id);
            if (u.Roles.Any(Roles.IsPlatform)) return Results.Problem(OperatorRolesElsewhere, statusCode: 403);
            RequireCanManage(ctx, u.Roles);
            if (config["Auth:Mode"] == "Ecosys") return Results.Problem("Accounts sign in through the shared Ecosys identity service on this server.", statusCode: 400);
            if (!u.IsActive) return Results.Problem("Reactivate the account before inviting them.", statusCode: 400);
            if (!PasswordResetEndpoints.AwaitingFirstSignIn(u))
                return Results.Problem($"{u.DisplayName} has already signed in. Send a password reset link instead.", statusCode: 400, title: "Already signed in");
            if (PasswordResetEndpoints.InvitedJustNow(u, DateTimeOffset.UtcNow))
                return Results.Problem("An invitation was sent under a minute ago. Ask them to check their spam folder before sending another.", statusCode: 429, title: "Just sent");
            await InviteAsync(u, ctx, db, notify, config, env, logs, ct);
            u.FailedLoginCount = 0; u.LockedUntil = null;
            audit.Record("user.invitation.resent", nameof(User), u.Id, new { u.Email });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { emailedTo = u.Email, expiresAt = u.PasswordResetExpiresAt });
        }).RequireAuthorization();

        g.MapPut("/users/{id:guid}", async (Guid id, UpdateUserRequest req, ITenantContext ctx, PayrollDbContext db, SessionValidator sessions, AuditService audit, SubscriptionService subs, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(User), id);
            var bad = req.Roles.Except(Roles.All).ToList();
            if (bad.Count > 0) return Results.Problem($"Unknown roles: {string.Join(", ", bad)}", statusCode: 400);
            // Operator roles and operator accounts are managed only in the operator console.
            if (u.Roles.Any(Roles.IsPlatform) || req.Roles.Any(Roles.IsPlatform)) return Results.Problem(OperatorRolesElsewhere, statusCode: 403);
            RequireCanManage(ctx, u.Roles.Union(req.Roles));
            if (id == ctx.UserId && (!req.IsActive || !u.Roles.Order().SequenceEqual(req.Roles.Order())))
                return Results.Problem("You can't deactivate yourself or change your own roles. Ask another administrator.", statusCode: 400);
            if (req.EmployeeId is { } emp && !await db.Employees.AnyAsync(e => e.Id == emp, ct)) return Results.Problem("Unknown employee.", statusCode: 400);
            if (req.EmployeeId is { } taken && taken != u.EmployeeId && await db.Users.AnyAsync(x => x.EmployeeId == taken && x.Id != id, ct)) return Results.Problem("That employee is already linked to another account.", statusCode: 409);
            // A password an administrator handed over, not yet replaced by its owner, counts as known to the administrators.
            if (req.EmployeeId != u.EmployeeId && await PayAccessProblemAsync(ctx, db, u.Email, req.EmployeeId, knownPassword: u.MustChangePassword && u.PasswordHash is not null, ct) is { } payProblem)
                return Results.Problem(payProblem, statusCode: 403, title: "Link needs pay access");
            if (string.IsNullOrWhiteSpace(req.DisplayName)) return Results.Problem("Enter a display name.", statusCode: 400);

            // Becoming a staff account (reactivated, or given a role beyond Employee) needs room under the plan.
            if (!SubscriptionService.IsCountedUser(u) && req.IsActive && req.Roles.Any(r => r != Roles.Employee)) await subs.EnsureCanAddUsersAsync(1, ct);
            var accessChanged = !u.Roles.Order().SequenceEqual(req.Roles.Order()) || u.IsActive != req.IsActive || u.EmployeeId != req.EmployeeId
                || !u.LegalEntityIds.Order().SequenceEqual((req.LegalEntityIds ?? []).Order());
            var before = new { u.Roles, u.IsActive, u.EmployeeId, u.LegalEntityIds };
            u.DisplayName = req.DisplayName.Trim(); u.Roles = req.Roles; u.EmployeeId = req.EmployeeId; u.LegalEntityIds = req.LegalEntityIds ?? []; u.IsActive = req.IsActive; u.Phone = Phone(req.Phone);
            if (accessChanged) u.RotateSecurityStamp(); // existing sessions carry the old roles; end them
            audit.Record(req.IsActive ? "user.updated" : "user.deactivated", nameof(User), u.Id, new { before, after = new { u.Roles, u.IsActive, u.EmployeeId, u.LegalEntityIds } });
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(u.Id);
            return Results.NoContent();
        }).RequireAuthorization();

        // Administrator reset. Emails the user a single-use link to choose their own password: no administrator ever learns it,
        // so a reset can't be used to sign in as someone else. For employee-only accounts (people without a work mailbox),
        // a one-time password can instead be handed over in person; it must be changed at the next sign-in.
        g.MapPost("/users/{id:guid}/password", async (Guid id, ResetPasswordRequest body, ITenantContext ctx, PayrollDbContext db, SessionValidator sessions,
            NotificationService notify, AuditService audit, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            if (id == ctx.UserId) return Results.Problem("Change your own password from your security settings.", statusCode: 400);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(User), id);
            if (u.Roles.Any(Roles.IsPlatform)) return Results.Problem(OperatorRolesElsewhere, statusCode: 403);
            RequireCanManage(ctx, u.Roles);
            var now = DateTimeOffset.UtcNow;
            var tenant = await db.Tenants.FirstAsync(t => t.Id == u.TenantId, ct);
            u.FailedLoginCount = 0; u.LockedUntil = null;
            u.RotateSecurityStamp(); // whoever holds a session now is signed out
            if (body.Temporary)
            {
                if (!EmployeeOnly(u.Roles))
                    return Results.Problem("Accounts with more than employee access get an emailed reset link, so that only their owner knows the password.", statusCode: 403, title: "Send a reset link instead");
                if (await PayAccessProblemAsync(ctx, db, u.Email, u.EmployeeId, knownPassword: true, ct) is { } payProblem)
                    return Results.Problem(payProblem, statusCode: 403, title: "Send a reset link instead");
                var password = TemporaryPassword();
                u.PasswordHash = PasswordHasher.Hash(password);
                u.MustChangePassword = true; u.PasswordChangedAt = now;
                PasswordResetEndpoints.ClearResetToken(u);
                audit.Record("auth.password.reset", nameof(User), u.Id, new { by = ctx.UserName, method = "temporary" });
                notify.Send(NotificationChannel.Email, u.Email, u.DisplayName, "auth.password.reset.admin", new Dictionary<string, string?> { ["by"] = ctx.UserName, ["organisation"] = tenant.Name }, nameof(User), u.Id);
                await db.SaveChangesAsync(ct);
                sessions.Invalidate(u.Id);
                return Results.Ok(new { temporaryPassword = password });
            }
            var link = PasswordResetEndpoints.IssueLink(u, config, now);
            audit.Record("auth.password.reset", nameof(User), u.Id, new { by = ctx.UserName, method = "link" });
            notify.Send(NotificationChannel.Email, u.Email, u.DisplayName, "auth.password.reset.by_admin",
                new Dictionary<string, string?> { ["by"] = ctx.UserName, ["email"] = u.Email, ["organisation"] = tenant.Name, ["organisation_code"] = tenant.Slug, ["link"] = link }, nameof(User), u.Id);
            await db.SaveChangesAsync(ct);
            sessions.Invalidate(u.Id);
            return Results.Ok(new { emailedTo = u.Email });
        }).RequireAuthorization();

        g.MapPost("/users/{id:guid}/unlock", async (Guid id, ITenantContext ctx, PayrollDbContext db, AuditService audit, CancellationToken ct) =>
        {
            ctx.Require(Permissions.OrganisationManage);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException(nameof(User), id);
            RequireCanManage(ctx, u.Roles);
            u.LockedUntil = null; u.FailedLoginCount = 0;
            audit.Record("auth.unlocked", nameof(User), u.Id, new { by = ctx.UserName });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization();

        g.MapGet("/roles", (ITenantContext ctx) =>
        {
            ctx.Require(Permissions.OrganisationManage); // the full matrix is for the people who assign roles
            return Results.Ok(Roles.Tenant.Select(r => new { role = r, permissions = Permissions.ForRoles([r]).Order() }));
        }).RequireAuthorization();
    }

    public const string LoginRateLimit = "login";

    private const string OperatorRolesElsewhere = "Operator accounts and roles are managed in the operator console.";

    private static string? Phone(string? raw) => string.IsNullOrWhiteSpace(raw) ? null
        : KenyaIdentifiers.NormalisePhone(raw) ?? throw new DomainException($"Mobile '{raw}' isn't a valid number. Use 07XX XXX XXX or +country code.", "VALIDATION");

    private static IResult Locked(DateTimeOffset until, DateTimeOffset now) =>
        Results.Json(new { title = "Account temporarily locked", status = 429, code = "ACCOUNT_LOCKED",
            detail = $"Too many failed sign-in attempts. Try again in {Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes))} minute(s), or ask an administrator to unlock your account." }, statusCode: 429);

    /// <summary>Four random words from a short list plus four digits: easy to read out, ~31 bits. Single use, and sign-in locks after five misses.</summary>
    internal static string TemporaryPassword()
    {
        string[] words = ["acacia", "baobab", "cheetah", "dhow", "eland", "flamingo", "gazelle", "hornbill", "impala", "jacaranda", "kudu", "lake", "mango", "nyati", "oryx", "pelican", "rhino", "savanna", "tusker", "umbrella", "valley", "weaver", "zebra", "kestrel"];
        var pick = () => words[System.Security.Cryptography.RandomNumberGenerator.GetInt32(words.Length)];
        return $"{pick()}-{pick()}-{pick()}-{pick()}-{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000, 10000)}";
    }

    /// <summary>Gives the account a password nobody knows and emails its owner a single-use link to choose their own.</summary>
    private static async Task InviteAsync(User u, ITenantContext ctx, PayrollDbContext db, NotificationService notify, IConfiguration config,
        IWebHostEnvironment env, ILoggerFactory logs, CancellationToken ct)
    {
        var tenant = await db.Tenants.FirstAsync(t => t.Id == ctx.RequireTenant(), ct);
        var link = PasswordResetEndpoints.Invite(u, config, DateTimeOffset.UtcNow);
        notify.Send(NotificationChannel.Email, u.Email, u.DisplayName, "auth.invitation", new Dictionary<string, string?>
        {
            ["by"] = ctx.UserName, ["email"] = u.Email, ["organisation"] = tenant.Name, ["organisation_code"] = tenant.Slug, ["link"] = link,
            ["days"] = PasswordResetEndpoints.InvitationLifetime.TotalDays.ToString("0"),
        }, nameof(User), u.Id);
        if (env.IsDevelopment()) logs.CreateLogger("Users").LogInformation("Invitation link for {Email} in {Slug}: {Link}", u.Email, tenant.Slug, link);
    }

    /// <summary>An account with no access beyond self-service.</summary>
    private static bool EmployeeOnly(IEnumerable<string> roles) => roles.All(r => r == Roles.Employee);

    /// <summary>
    /// An account linked to an employee record shows that record's payslips. Whoever can't see pay (HR administrators) must
    /// never end up holding such an account's password: the link goes only to an account with the record's own email address
    /// (so its invitation reaches the employee), and only to an account whose password isn't one an administrator handed over.
    /// Holders of salary.read see pay anyway. Returns why not, or null.
    /// </summary>
    private static async Task<string?> PayAccessProblemAsync(ITenantContext ctx, PayrollDbContext db, string accountEmail, Guid? employeeId, bool knownPassword, CancellationToken ct)
    {
        if (employeeId is not { } eid || ctx.Has(Permissions.SalaryRead)) return null;
        if (knownPassword)
            return "Self-service shows this person's payslips, so their password can't be one you set: they choose it from an emailed invitation or reset link. Or ask an administrator who can see pay.";
        var email = await db.Employees.Where(e => e.Id == eid).Select(e => e.Email).FirstOrDefaultAsync(ct);
        if (!string.Equals(email?.Trim(), accountEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            return "Self-service shows this person's payslips, so the account must use the email address on their employee record. Or ask an administrator who can see pay to link it.";
        return null;
    }

    /// <summary>
    /// Who may create, change, reset or unlock an account. Tenant administrators (users.manage) handle every account; other
    /// holders of organisation.manage handle employee-only accounts, before and after the change.
    /// </summary>
    private static void RequireCanManage(ITenantContext ctx, IEnumerable<string> roles)
    {
        if (ctx.Has(Permissions.UsersManage) || EmployeeOnly(roles)) return;
        throw new ForbiddenException("Only a tenant administrator can manage accounts with payroll, HR or administrator access.");
    }

    private static bool MfaRequired(User u, IConfiguration config) =>
        config.GetValue("Auth:RequireMfaForPrivilegedRoles", true) && u.Roles.Intersect(Roles.Privileged).Any();

    private static async Task<(User User, Domain.Employees.Employee? Match, string? Why)> EmployeeLinkCandidateAsync(ITenantContext ctx, PayrollDbContext db, CancellationToken ct)
    {
        if (ctx.SupportGrantId is not null || ctx.IsOperator()) throw new ForbiddenException("Only the organisation's own users link an employee record.");
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == ctx.UserId, ct) ?? throw new ForbiddenException("Unknown user.");
        if (user.EmployeeId is not null) return (user, null, "Your account is already linked to an employee record.");
        if (!ctx.Has(Permissions.SalaryRead))
            return (user, null, "Your self-service would show pay, which your role doesn't see. Ask a tenant administrator to link your account under Settings > Users & roles.");
        var email = user.Email.Trim().ToLowerInvariant();
        var matches = await db.Employees.Where(e => e.Email != null && e.Email.ToLower() == email && e.AnonymisedAt == null).ToListAsync(ct);
        if (user.LegalEntityIds.Count > 0) matches = matches.Where(e => user.LegalEntityIds.Contains(e.LegalEntityId)).ToList();
        if (matches.Count == 0)
            return (user, null, $"No employee record has your email address ({user.Email}). Put it on your employee record, or ask another administrator to link your account under Settings > Users & roles.");
        if (matches.Count > 1)
            return (user, null, "More than one employee record has your email address. Ask another administrator to link the right one under Settings > Users & roles.");
        var match = matches[0];
        if (await db.Users.AnyAsync(u => u.EmployeeId == match.Id && u.Id != user.Id, ct))
            return (user, null, $"Employee {match.EmployeeNumber} is already linked to another account.");
        return (user, match, null);
    }

    private static MeResponse Me(User u, Domain.Organisation.Tenant t, IConfiguration config, bool mfaSatisfied) =>
        new(u.Id, u.Email, u.DisplayName, t.Id, t.Name, u.EmployeeId, u.Roles, Permissions.ForRoles(u.Roles).Order().ToList(), u.LegalEntityIds,
            u.MfaEnabled, MfaRequired(u, config), mfaSatisfied, u.MustChangePassword, t.Slug,
            MfaMethod: u.MfaEnabled ? u.MfaMethod.ToString() : null);
}
