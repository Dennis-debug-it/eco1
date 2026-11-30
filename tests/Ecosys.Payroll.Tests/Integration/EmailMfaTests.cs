using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecosys.Payroll.Tests.Integration;

[Trait("Category", "Integration")]
public partial class EmailMfaTests(MfaFixture app) : IClassFixture<MfaFixture>
{
    private const string B = "/api/payroll";
    private const string Reviewer = "reviewer@demo.ecosys";

    /// <summary>Code emails to this address, newest first. Recipients are encrypted at rest, so they are compared after loading.</summary>
    private async Task<List<Domain.Payroll.NotificationMessage>> CodeEmailsAsync(string email) =>
        (await app.WithDbAsync(null, db => db.NotificationMessages.AsNoTracking().Where(m => m.Template == "auth.mfa.code").ToListAsync()))
            .Where(m => m.Recipient == email).OrderByDescending(m => m.CreatedAt).ToList();

    private async Task<int> CodesSentAsync(string email) => (await CodeEmailsAsync(email)).Count;

    /// <summary>The code in the latest email, read the way the user would: from the message.</summary>
    private async Task<string> LatestCodeAsync(string email) => SixDigits().Match((await CodeEmailsAsync(email))[0].Subject).Value;

    /// <summary>Lets the next request send a fresh code without waiting out the one-minute gap.</summary>
    private Task AllowResendAsync(string email) => app.WithDbAsync(null, async db =>
    {
        var u = await db.Users.FirstAsync(x => x.Email == email);
        u.MfaCodeSentAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        return await db.SaveChangesAsync();
    });

    private Task<HttpResponseMessage> SignInAsync(HttpClient c, string? code = null) =>
        c.PostAsJsonAsync($"{B}/auth/login", new { tenant = "demo", email = Reviewer, password = PayrollApiFixture.Password, code });

    [Fact]
    public async Task Two_step_verification_by_email_code()
    {
        // Enrol with a password-only session: the code goes to the account's email address.
        var reviewer = await app.LoginAsync(Reviewer);
        var setup = await reviewer.PostJson($"{B}/auth/mfa/setup", new { method = "Email" });
        Assert.Equal("Email", setup["method"].Str());
        Assert.EndsWith("@demo.ecosys", setup["sentTo"].Str());
        Assert.DoesNotContain("reviewer", setup["sentTo"].Str());
        Assert.Null(setup["secret"]);
        await reviewer.PostJson($"{B}/auth/mfa/setup", new { method = "Email" }); // asked again at once: no second email
        Assert.Equal(1, await CodesSentAsync(Reviewer));
        Assert.Contains("Never share this code", (await CodeEmailsAsync(Reviewer))[0].Body);
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.PostAsJsonAsync($"{B}/auth/mfa/enable", new { code = "000000" })).StatusCode);
        var enabled = await reviewer.PostJson($"{B}/auth/mfa/enable", new { code = await LatestCodeAsync(Reviewer) });
        Assert.Equal("Email", enabled["user"]!["mfaMethod"].Str());
        reviewer.DefaultRequestHeaders.Authorization = new("Bearer", enabled["token"].Str());
        Assert.Equal(HttpStatusCode.OK, (await reviewer.GetAsync($"{B}/runs")).StatusCode);
        Assert.Null(await app.WithDbAsync(null, db => db.Users.Where(u => u.Email == Reviewer).Select(u => u.MfaCodeHash).FirstAsync())); // used up

        // Sign-in: password, then a code by email.
        var client = app.CreateClient();
        await AllowResendAsync(Reviewer);
        var asked = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.Unauthorized, asked.StatusCode);
        var problem = await asked.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();
        Assert.Equal("MFA_CODE_REQUIRED", problem!["code"].Str());
        Assert.Equal("Email", problem["method"].Str());
        Assert.Equal(2, await CodesSentAsync(Reviewer));
        var code = await LatestCodeAsync(Reviewer);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(client, code == "123456" ? "654321" : "123456")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, code)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(client, code)).StatusCode); // works once

        // An expired code doesn't work.
        await AllowResendAsync(Reviewer);
        await SignInAsync(client);
        await app.WithDbAsync(null, async db => { (await db.Users.FirstAsync(u => u.Email == Reviewer)).MfaCodeExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1); return await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(client, await LatestCodeAsync(Reviewer))).StatusCode);
        var reviewerId = await app.WithDbAsync(null, db => db.Users.Where(u => u.Email == Reviewer).Select(u => u.Id).FirstAsync());
        Assert.Equal(3, await app.WithDbAsync(null, db => db.PayrollAuditLogs.CountAsync(a => a.Action == "auth.mfa.failed" && a.EntityId == reviewerId))); // wrong, reused and expired: each counts towards lockout

        // Turning it off needs a fresh code too.
        await AllowResendAsync(Reviewer);
        Assert.True((await reviewer.PostJson($"{B}/auth/mfa/code"))["sent"]!.GetValue<bool>());
        var fresh = await LatestCodeAsync(Reviewer);
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.PostAsJsonAsync($"{B}/auth/mfa/disable", new { code = fresh, password = "not-my-password" })).StatusCode); // the password too
        Assert.True((await reviewer.PostAsJsonAsync($"{B}/auth/mfa/disable", new { code = fresh, password = PayrollApiFixture.Password })).IsSuccessStatusCode);
        var after = await app.WithDbAsync(null, db => db.Users.AsNoTracking().FirstAsync(u => u.Email == Reviewer));
        Assert.False(after.MfaEnabled);
    }

    [Fact]
    public async Task Operator_accounts_keep_the_authenticator_app()
    {
        var email = $"op{Guid.NewGuid():N}"[..12] + "@operator.example";
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<PlatformAdminProvisioner>().CreateAsync(email, "Console Admin");
        await app.WithDbAsync(null, async db =>
        {
            var u = await db.Users.FirstAsync(x => x.Email == email);
            u.PasswordHash = PasswordHasher.Hash(PayrollApiFixture.Password); u.MustChangePassword = false;
            return await db.SaveChangesAsync();
        });
        var op = await app.LoginAsync(email, tenant: PlatformAdminProvisioner.PlatformSlug);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync($"{B}/auth/mfa/setup", new { method = "Email" })).StatusCode);
        Assert.Equal(0, await CodesSentAsync(email));
    }

    [GeneratedRegex(@"\b\d{6}\b")] private static partial Regex SixDigits();
}
