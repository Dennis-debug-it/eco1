using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Ecosys.Payroll.Api.Endpoints;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Infrastructure;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

// Container healthcheck: `dotnet Ecosys.Payroll.Api.dll --healthcheck` probes the running instance (no curl in the image).
if (args.Contains("--healthcheck"))
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    try { return (await http.GetAsync($"http://localhost:{Environment.GetEnvironmentVariable("HEALTHCHECK_PORT") ?? "8080"}/health")).IsSuccessStatusCode ? 0 : 1; }
    catch { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
ProductionGuard.Check(builder.Configuration, builder.Environment);
Ecosys.Payroll.Domain.Common.BusinessClock.Configure(builder.Configuration["Payroll:TimeZone"]);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddPayrollInfrastructure(builder.Configuration);
builder.Services.AddSingleton<TokenService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<SessionValidator>();
builder.Services.AddSingleton<EntitlementCache>();
builder.Services.AddSingleton<ApiKeyCache>();
builder.Services.AddPublicApiDocument();

// Sign-in throttling per client address, on top of per-account lockout.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (c, ct) => await c.HttpContext.Response.WriteAsJsonAsync(new { title = "Too many requests", status = 429, code = "RATE_LIMITED",
        detail = c.HttpContext.Request.Path.StartsWithSegments("/api/payroll/public/careers")
            ? "Too many applications from this network. Try again later."
            : "Too many sign-in attempts from this network. Wait a minute and try again." }, ct);
    o.AddPolicy(AuthEndpoints.LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Auth:LoginAttemptsPerMinute", 10), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy(OfferEndpoints.OfferRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Recruitment:OfferRequestsPerMinute", 30), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy(PasswordResetEndpoints.RateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Auth:PasswordResetRequestsPerHour", 10), Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
    o.AddPolicy(SignupEndpoints.SignupRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Saas:SignupAttemptsPerHour", 10), Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
    // Anyone can apply on the public careers page, so applications per network address are capped.
    o.AddPolicy(CareersEndpoints.ApplyRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Careers:ApplicationsPerHour", 10), Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
});

// Behind a TLS-terminating proxy (Caddy, nginx, a cloud load balancer) trust its X-Forwarded-* headers so client
// addresses in the audit log and rate limiter are real, and HTTPS is recognised.
if (builder.Configuration.GetValue("Payroll:BehindProxy", false))
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        // X-Forwarded-* is believed only from the proxy. Name it with Payroll:KnownProxies (addresses) or
        // Payroll:KnownNetworks (CIDR); by default only private and loopback peers count, which covers a proxy on the same
        // container network but never someone on the internet who reaches the API port directly with a forged header.
        o.KnownIPNetworks.Clear(); o.KnownProxies.Clear();
        foreach (var ip in builder.Configuration.GetValue("Payroll:KnownProxies", "")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            o.KnownProxies.Add(System.Net.IPAddress.Parse(ip));
        var networks = builder.Configuration.GetValue("Payroll:KnownNetworks", "")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (networks.Length == 0 && o.KnownProxies.Count == 0)
            networks = ["127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128", "fc00::/7"];
        foreach (var n in networks) o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(n));
        o.ForwardLimit = 1;
    });
// Request size: uploads are at most 5 MB a file, so no request needs more than this (the 30 MB server default is too generous).
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = Uploads.MaxRequestBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = Uploads.MaxRequestBytes);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
    .AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Content-Disposition")));

// Authentication: shared Ecosys identity (OIDC authority) in production; a local HS256 issuer for development/tests.
var auth = builder.Configuration.GetSection("Auth");
// Programs sign in with an API key instead; the selector sends each request to the right handler by the credential's shape.
builder.Services.AddAuthentication(o => { o.DefaultScheme = ApiKeyAuthenticationHandler.SelectorScheme; o.DefaultChallengeScheme = ApiKeyAuthenticationHandler.SelectorScheme; })
    .AddPolicyScheme(ApiKeyAuthenticationHandler.SelectorScheme, "API key or token", o => o.ForwardDefaultSelector = ApiKeyAuthenticationHandler.SelectScheme)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
    .AddJwtBearer(o =>
{
    o.MapInboundClaims = false; // keep JWT claim names (sub, role, amr, tenant_id) exactly as issued
    if (auth["Mode"] == "Ecosys")
    {
        o.Authority = auth["Authority"];
        o.Audience = auth["Audience"];
    }
    else
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = auth["Issuer"] ?? "ecosys-payroll-dev",
            ValidAudience = auth["Audience"] ?? "ecosys-payroll",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(auth["SigningKey"] ?? throw new InvalidOperationException("Auth:SigningKey is required in Local auth mode."))),
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = "name",
            RoleClaimType = "role",
        };
    }
});
builder.Services.AddAuthorization();

var app = builder.Build();

// Every request must end with tenant isolation back on. SuppressTenantIsolation scopes make that structural; this catches a
// scope that was never disposed. Outside production the request fails so a test finds it; in production it is logged.
app.Use(async (http, next) =>
{
    await next(http);
    if (http.RequestServices.GetService<PayrollDbContext>() is { IgnoreTenantFilter: true })
    {
        app.Logger.LogCritical("Tenant isolation was still suppressed at the end of {Method} {Path}.", http.Request.Method, http.Request.Path);
        if (!app.Environment.IsProduction()) throw new InvalidOperationException($"Tenant isolation was left suppressed by {http.Request.Method} {http.Request.Path}.");
    }
});
if (app.Configuration.GetValue("Payroll:BehindProxy", false)) app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<RequestMetricsMiddleware>();
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing")) app.UseHsts();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
app.UseMiddleware<SupportSessionMiddleware>();
app.UseMiddleware<ApiClientGateMiddleware>();
app.UseMiddleware<SubscriptionGateMiddleware>();
app.UseMiddleware<MaintenanceMiddleware>();
app.UseMiddleware<IdempotencyMiddleware>();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok", product = "Ecosys Payroll", version = "1.0.0" })).AllowAnonymous();
// Readiness for load balancers and monitoring: the database must answer and the outbox must not be backing up.
app.MapGet("/health/ready", async (PayrollDbContext db, CancellationToken ct) =>
{
    try
    {
        using var isolationOff = db.SuppressTenantIsolation();
        var stuck = await db.NotificationMessages.CountAsync(m => m.Status == Ecosys.Payroll.Domain.Payroll.NotificationStatus.Failed && m.CreatedAt > DateTimeOffset.UtcNow.AddDays(-1), ct);
        return Results.Ok(new { status = "ready", database = "ok", failedNotifications24h = stuck });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Json(new { status = "unavailable", database = "unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

var api = app.MapGroup("/api/payroll");
api.MapAuth();
api.MapMigration();
api.MapOrganisation();
api.MapOrganisationEmail();
api.MapOrganisationEmailTemplates();
api.MapBanking();
api.MapCareers();
api.MapEmployees();
api.MapCompensation();
api.MapStatutory();
api.MapPayrollRuns();
api.MapSelfService();
api.MapLeave();
api.MapSeparations();
api.MapPerformance();
api.MapLearning();
api.MapHr();
api.MapInternalVacancies();
api.MapDataProtection();
api.MapReports();
api.MapBilling();
api.MapSignup();
api.MapOffers();
api.MapContracts();
api.MapIntegrations();
api.MapSupportAccess();
api.MapAnnouncements();
api.MapSupportTickets();
app.MapPlatform();
app.MapPublicApi();
app.MapMpesa();

// Static SPA (built React app copied into wwwroot in the container image).
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapFallbackToFile("index.html").AllowAnonymous();

// Database bootstrap.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PayrollDbContext>();
    // Safe on a rolling deploy: EF Core (Npgsql 9+) locks the migrations history table while migrating, so a second
    // instance waits and then finds nothing to apply. Set Payroll:MigrateOnStartup=false to migrate from a release step.
    if (app.Configuration.GetValue("Payroll:MigrateOnStartup", true)) await db.Database.MigrateAsync();
    var seeder = scope.ServiceProvider.GetRequiredService<DemoDataSeeder>();
    await seeder.SeedPlatformRulesAsync();
    if (scope.ServiceProvider.GetRequiredService<Ecosys.Payroll.Infrastructure.Services.Saas.SaasOptions>().Enabled && await PlanCatalogue.EnsureAsync(db) > 0)
        app.Logger.LogInformation("Created the starter price list. Review prices in the operator console before taking sign-ups.");
    await seeder.SeedPlatformBanksAsync();
    if (app.Configuration.GetValue("Payroll:SeedDemoData", false) && await seeder.SeedDemoTenantAsync())
        app.Logger.LogInformation("Seeded demo tenant '{Slug}'. Sign in with admin@demo.ecosys / {Password}", DemoDataSeeder.DemoTenantSlug, DemoDataSeeder.DemoPassword);
    if (app.Configuration.GetValue("Payroll:SeedDemoData", false))
        await scope.ServiceProvider.GetRequiredService<DemoDataSeeder>().EnsureDemoHrDataAsync();
    // The operator console sees every customer's account, so its published-password account exists only on a developer machine.
    if (app.Configuration.GetValue("Payroll:SeedDemoData", false) && app.Environment.IsDevelopment() && await seeder.SeedDemoOperatorAsync())
        app.Logger.LogInformation("Seeded operator accounts. Sign in with organisation '{Slug}', {Emails} / {Password}", PlatformAdminProvisioner.PlatformSlug,
            string.Join(", ", DemoDataSeeder.DemoOperators.Select(o => $"{o.Email} ({o.Role})")), DemoDataSeeder.DemoPassword);
}

// One-off command: create a customer organisation and its first administrator, then exit.
//   docker compose run --rm payroll provision-tenant --name "Acme Kenya" --slug acme --entity "Acme Kenya Ltd" \
//     --kra-pin P051234567A --admin-email hr.lead@acme.co.ke --admin-name "Jane Wanjiku"
if (args.FirstOrDefault() == "provision-tenant")
{
    string? Arg(string name) { var i = Array.IndexOf(args, "--" + name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    string Req(string name) => Arg(name) ?? throw new ArgumentException($"--{name} is required");
    try
    {
        using var scope = app.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<TenantProvisioner>().ProvisionAsync(new TenantProvisionRequest(
            Req("name"), Req("slug"), Arg("entity") ?? Req("name"), Req("kra-pin"), Req("admin-email"), Req("admin-name"),
            Arg("registration-number"), Arg("nssf-number"), Arg("sha-number"), Arg("nita-number"), Arg("address"), Arg("email"), Arg("phone"),
            int.TryParse(Arg("pay-day"), out var payDay) ? payDay : 28));
        Console.WriteLine($"""

            Organisation created.
              Sign-in code (organisation): {result.Slug}
              Administrator:               {result.AdminEmail}
              One-time password:           {result.TemporaryPassword}

            Give the password to the administrator directly (not by email). At first sign-in they choose their own
            password and set up an authenticator app. It will not be shown again.
            """);
        return 0;
    }
    catch (Exception ex) when (ex is ArgumentException or Ecosys.Payroll.Domain.Common.DomainException)
    {
        Console.Error.WriteLine($"provision-tenant: {ex.Message}");
        return 2;
    }
}

// One-off command: create an operator (platform administrator) account for the operator console, then exit.
//   docker compose run --rm payroll create-platform-admin --email ops@example.com --name "Operations"
if (args.FirstOrDefault() == "create-platform-admin")
{
    string? Arg(string name) { var i = Array.IndexOf(args, "--" + name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    try
    {
        using var scope = app.Services.CreateScope();
        var (slug, email, password) = await scope.ServiceProvider.GetRequiredService<PlatformAdminProvisioner>().CreateAsync(
            Arg("email") ?? throw new ArgumentException("--email is required"), Arg("name") ?? throw new ArgumentException("--name is required"));
        Console.WriteLine($"""

            Platform administrator created.
              Sign-in code (organisation): {slug}
              Email:                       {email}
              One-time password:           {password}

            At first sign-in they choose their own password and set up an authenticator app. The operator console is under
            "Operator console" in the menu.
            """);
        return 0;
    }
    catch (Exception ex) when (ex is ArgumentException or Ecosys.Payroll.Domain.Common.DomainException)
    {
        Console.Error.WriteLine($"create-platform-admin: {ex.Message}");
        return 2;
    }
}

// One-off command: re-encrypt every encrypted column under the current key version, then exit (DATA-01).
//   1. add the new key as Payroll__Encryption__Keys__2 (keep the old one) and set Payroll__Encryption__CurrentVersion=2
//   2. docker compose run --rm payroll rotate-encryption
//   3. when it reports nothing left on an older key, remove the old key from configuration
if (args.FirstOrDefault() == "rotate-encryption")
{
    using var scope = app.Services.CreateScope();
    var rotation = scope.ServiceProvider.GetRequiredService<Ecosys.Payroll.Infrastructure.Security.EncryptionRotation>();
    var encryptor = scope.ServiceProvider.GetRequiredService<Ecosys.Payroll.Infrastructure.Security.FieldEncryptor>();
    Console.WriteLine($"Re-encrypting under key version {encryptor.CurrentVersion} (keys configured: {string.Join(", ", encryptor.Versions.Order())})...");
    foreach (var (table, rows) in await rotation.RotateAsync()) Console.WriteLine($"  {table,-32} {rows,8} rows");
    var stale = (await rotation.StaleAsync()).Where(c => c.Stale > 0).ToList();
    foreach (var c in stale) Console.WriteLine($"  still on an older key or unencrypted: {c.Table}.{c.Column} ({c.Stale})");
    Console.WriteLine(stale.Count == 0 ? "Done. Every encrypted value uses the current key; older keys can be removed." : "Some values were not rewritten; run the command again.");
    return stale.Count == 0 ? 0 : 1;
}

await app.RunAsync();
return 0;

public partial class Program;
