using System.Net;
using System.Net.Http.Json;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>SaaS mode with the sign-up bot check on; a fake verifier stands in for Cloudflare.</summary>
public sealed class CaptchaSaasFixture : PayrollApiFixture
{
    public const string HumanToken = "token-from-a-person";

    protected override IReadOnlyDictionary<string, string> ExtraSettings => new Dictionary<string, string>
    {
        ["Saas:Enabled"] = "true", ["Saas:BillingJobEnabled"] = "false", ["Saas:SignupAttemptsPerHour"] = "100000", ["Payroll:PortalUrl"] = "https://payroll.test",
        ["Usage:Enabled"] = "false",
        ["Captcha:Provider"] = "Turnstile", ["Captcha:SiteKey"] = "0x4AAAAAAA-site-key", ["Captcha:SecretKey"] = "0x4AAAAAAA-secret",
    };

    public FakeCaptcha Captcha { get; } = new();

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<ICaptchaVerifier>(Captcha));
    }

    public sealed class FakeCaptcha : ICaptchaVerifier
    {
        public int Calls;
        public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult(token == HumanToken); }
    }
}

[Trait("Category", "Integration")]
public class SignupCaptchaTests(CaptchaSaasFixture app) : IClassFixture<CaptchaSaasFixture>
{
    private const string B = "/api/payroll";

    private static object Form(string name, string? token) => new
    {
        organisationName = name, kraPin = $"P05{Random.Shared.Next(1000000, 9999999)}Q", adminName = "Wanjiru Kamau", adminEmail = $"owner@{name.ToLowerInvariant().Replace(' ', '-')}.example",
        password = "Blue-heron-4417-river", planCode = "growth", acceptTerms = true, captchaToken = token,
    };

    [Fact]
    public async Task Sign_up_needs_the_bot_check_and_tells_the_browser_how_to_show_it()
    {
        var anon = app.CreateClient();
        var options = await anon.GetJson($"{B}/signup/options");
        Assert.Equal("Turnstile", options["captcha"]!["provider"].Str());
        Assert.Equal("0x4AAAAAAA-site-key", options["captcha"]!["siteKey"].Str());
        Assert.DoesNotContain("secret", options.ToJsonString(), StringComparison.OrdinalIgnoreCase); // the secret never leaves the server

        // Without the check, or with a bad token: refused before anything is created.
        foreach (var token in new[] { null, "made-up" })
        {
            var refused = await anon.PostAsJsonAsync($"{B}/signup", Form("Bot Farm Ltd", token), PayrollApiFixture.Json);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("CAPTCHA_FAILED", await refused.Content.ReadAsStringAsync());
        }
        Assert.False(await app.WithDbAsync(null, db => db.Tenants.AnyAsync(t => t.Name == "Bot Farm Ltd")));

        Assert.Equal(HttpStatusCode.Created, (await anon.PostAsJsonAsync($"{B}/signup", Form("Real Person Ltd", CaptchaSaasFixture.HumanToken), PayrollApiFixture.Json)).StatusCode);
        Assert.True(await app.WithDbAsync(null, db => db.Tenants.AnyAsync(t => t.Name == "Real Person Ltd")));

        // The page may load Cloudflare's widget, and nothing else from outside.
        var csp = (await anon.GetAsync("/health")).Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self' https://challenges.cloudflare.com;", csp);
        Assert.Contains("frame-src 'self' blob: https://challenges.cloudflare.com;", csp);
    }
}
