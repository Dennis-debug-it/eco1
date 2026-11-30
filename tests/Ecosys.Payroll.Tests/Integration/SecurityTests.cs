using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecosys.Payroll.Tests.Integration;

[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class SecurityTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    private async Task<(HttpResponseMessage Res, string? Token)> SignIn(string email, string password)
    {
        var res = await app.CreateClient().PostAsJsonAsync($"{B}/auth/login", new { tenant = "demo", email, password });
        var token = res.IsSuccessStatusCode ? (await res.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>())!["token"]!.GetValue<string>() : null;
        return (res, token);
    }

    private HttpClient With(string token)
    {
        var c = app.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    /// <summary>An employee-only account gets the administrator's password; a staff account is invited and its owner chooses <paramref name="password"/>.</summary>
    private async Task<Guid> CreateUser(HttpClient admin, string email, string password, string role = "PayrollAdministrator")
    {
        if (role == "Employee")
            return (await admin.PostJson($"{B}/auth/users", new { email, displayName = "Wairimu Test", password, roles = new[] { role }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() }, HttpStatusCode.Created))["id"].Id();
        var id = (await admin.PostJson($"{B}/auth/users", new { email, displayName = "Wairimu Test", roles = new[] { role }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>() }, HttpStatusCode.Created))["id"].Id();
        await app.AcceptInvitationAsync(id, password);
        return id;
    }

    [Fact]
    public async Task New_user_must_replace_the_admin_password_and_old_sessions_end()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var weak = await admin.PostAsJsonAsync($"{B}/auth/users", new { email = "weak@demo.ecosys", displayName = "Weak", password = "Nairobi2026!", roles = new[] { "Employee" } });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Contains("too common", await weak.Content.ReadAsStringAsync());

        // Only an employee-only account can be given a password by an administrator.
        await CreateUser(admin, "wairimu@demo.ecosys", "tusker-baobab-figtree", "Employee");
        var (_, first) = await SignIn("wairimu@demo.ecosys", "tusker-baobab-figtree");
        var me = await With(first!).GetJson($"{B}/auth/me");
        Assert.True(me["mustChangePassword"]!.GetValue<bool>());
        var blocked = await With(first!).GetAsync($"{B}/hr/me");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Contains("PASSWORD_CHANGE_REQUIRED", await blocked.Content.ReadAsStringAsync());

        // A second device signed in with the old password...
        var (_, other) = await SignIn("wairimu@demo.ecosys", "tusker-baobab-figtree");
        var changed = await With(first!).PostJson($"{B}/auth/password", new { currentPassword = "tusker-baobab-figtree", newPassword = "jacaranda flowers in october" });
        var fresh = changed["token"].Str();
        Assert.DoesNotContain("PASSWORD_CHANGE_REQUIRED", await (await With(fresh).GetAsync($"{B}/hr/me")).Content.ReadAsStringAsync());
        // ...is signed out by the change.
        var revoked = await With(other!).GetAsync($"{B}/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Contains("SESSION_REVOKED", await revoked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Staff_accounts_are_invited_by_email_and_an_expired_invitation_can_be_resent()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        // No administrator chooses a staff account's password.
        var withPassword = await admin.PostAsJsonAsync($"{B}/auth/users", new { email = "invitee@demo.ecosys", displayName = "Invitee", password = "tusker-baobab-figtree", roles = new[] { "Auditor" } });
        Assert.Equal(HttpStatusCode.BadRequest, withPassword.StatusCode);

        var made = await admin.PostJson($"{B}/auth/users", new { email = "invitee@demo.ecosys", displayName = "Invitee", roles = new[] { "Auditor" } }, HttpStatusCode.Created);
        Assert.True(made["invited"]!.GetValue<bool>());
        Assert.Null(made["password"]);
        var id = made["id"].Id();
        var mail = await app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.EntityId == id && m.Template == "auth.invitation").Select(m => m.Body).SingleAsync());
        Assert.Contains("organisation code 'demo'", mail);
        Assert.Contains("3 days", mail);
        Assert.Equal("Pending", Row(await admin.GetJson($"{B}/auth/users"), id)["invitation"].Str());

        // The invitation lapses unused: the list says so, the old link is dead, and a fresh one is sent.
        var oldToken = await app.EmailedTokenAsync(id);
        await app.WithDbAsync(null, async db => { var u = await db.Users.FirstAsync(x => x.Id == id); u.PasswordResetExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); return await db.SaveChangesAsync(); });
        Assert.Equal("Expired", Row(await admin.GetJson($"{B}/auth/users"), id)["invitation"].Str());
        var hr = await app.LoginAsync("hr@demo.ecosys");
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsync($"{B}/auth/users/{id}/invite", null)).StatusCode); // staff accounts are for tenant administrators
        Assert.Equal("invitee@demo.ecosys", (await admin.PostJson($"{B}/auth/users/{id}/invite"))["emailedTo"].Str());
        Assert.Equal((HttpStatusCode)429, (await admin.PostAsync($"{B}/auth/users/{id}/invite", null)).StatusCode); // not twice in a minute
        Assert.Equal(HttpStatusCode.BadRequest, (await app.CreateClient().PostAsJsonAsync($"{B}/auth/password/reset", new { token = oldToken, newPassword = "kestrel over the rift" })).StatusCode);
        await app.AcceptInvitationAsync(id, "kestrel over the rift");

        var (res, token) = await SignIn("invitee@demo.ecosys", "kestrel over the rift");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False((await With(token!).GetJson($"{B}/auth/me"))["mustChangePassword"]!.GetValue<bool>());
        Assert.Null(Row(await admin.GetJson($"{B}/auth/users"), id)["invitation"]);
        // Once they've signed in, it's a password reset, not an invitation.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"{B}/auth/users/{id}/invite", null)).StatusCode);
        var audit = await app.WithDbAsync(null, db => db.PayrollAuditLogs.Where(a => a.EntityId == id).Select(a => a.Action).ToListAsync());
        Assert.Contains("user.invitation.resent", audit);

        static JsonNode Row(JsonNode list, Guid id) => list.AsArray().First(u => u!["id"].Id() == id)!;
    }

    [Fact]
    public async Task Repeated_failures_lock_the_account_until_an_admin_unlocks_it()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var id = await CreateUser(admin, "otieno.lock@demo.ecosys", "weaver-bird-nest-42", "Auditor");
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("otieno.lock@demo.ecosys", "wrong-password-" + i)).Res.StatusCode);
        var fifth = await SignIn("otieno.lock@demo.ecosys", "wrong-password-5");
        Assert.Equal((HttpStatusCode)429, fifth.Res.StatusCode);
        Assert.Contains("ACCOUNT_LOCKED", await fifth.Res.Content.ReadAsStringAsync());
        // Even the right password is refused while locked.
        Assert.Equal((HttpStatusCode)429, (await SignIn("otieno.lock@demo.ecosys", "weaver-bird-nest-42")).Res.StatusCode);

        await admin.PostAsync($"{B}/auth/users/{id}/unlock", null);
        Assert.Equal(HttpStatusCode.OK, (await SignIn("otieno.lock@demo.ecosys", "weaver-bird-nest-42")).Res.StatusCode);

        var audit = await app.WithDbAsync(null, async db => db.PayrollAuditLogs.Where(a => a.EntityId == id).Select(a => a.Action).ToList());
        Assert.Contains("auth.locked", audit);
        Assert.Contains("auth.unlocked", audit);
    }

    [Fact]
    public async Task Deactivating_a_user_ends_their_session_and_admin_reset_forces_a_change()
    {
        var admin = await app.LoginAsync("admin@demo.ecosys");
        var id = await CreateUser(admin, "leaver.user@demo.ecosys", "flamingo-lake-nakuru-7", "Auditor");
        var (_, token) = await SignIn("leaver.user@demo.ecosys", "flamingo-lake-nakuru-7");
        await With(token!).PostJson($"{B}/auth/password", new { currentPassword = "flamingo-lake-nakuru-7", newPassword = "kestrel over the rift" });
        var (_, current) = await SignIn("leaver.user@demo.ecosys", "kestrel over the rift");
        Assert.Equal(HttpStatusCode.OK, (await With(current!).GetAsync($"{B}/reports/audit?format=csv")).StatusCode);

        // An administrator's reset emails the owner a link; nobody else learns a password, and the old session ends at once.
        var reset = await admin.PostJson($"{B}/auth/users/{id}/password", new { temporary = false });
        Assert.Null(reset["temporaryPassword"]);
        Assert.Equal("leaver.user@demo.ecosys", reset["emailedTo"].Str());
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(current!).GetAsync($"{B}/auth/me")).StatusCode);
        // A one-time password is only for employee-only accounts.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"{B}/auth/users/{id}/password", new { temporary = true })).StatusCode);
        var (_, again) = await SignIn("leaver.user@demo.ecosys", "kestrel over the rift");

        var put = await admin.PutAsJsonAsync($"{B}/auth/users/{id}", new { displayName = "Leaver", roles = new[] { "Auditor" }, employeeId = (Guid?)null, legalEntityIds = Array.Empty<Guid>(), isActive = false });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(again!).GetAsync($"{B}/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("leaver.user@demo.ecosys", "kestrel over the rift")).Res.StatusCode);
    }

    [Fact]
    public async Task One_time_password_for_an_employee_must_be_replaced()
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var id = await CreateUser(hr, "factory.hand@demo.ecosys", "sisal-estate-thika-4", "Employee");
        var temp = (await hr.PostJson($"{B}/auth/users/{id}/password", new { temporary = true }))["temporaryPassword"].Str();
        var (_, token) = await SignIn("factory.hand@demo.ecosys", temp);
        Assert.Equal(HttpStatusCode.Forbidden, (await With(token!).GetAsync($"{B}/hr/me")).StatusCode); // PASSWORD_CHANGE_REQUIRED
    }

    [Fact]
    public async Task Oversized_uploads_are_refused_before_they_are_read()
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var employee = await app.WithDbAsync(null, db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(db.Employees.Select(e => e.Id)));
        var big = new byte[6 * 1024 * 1024]; "%PDF-1.4"u8.CopyTo(big);
        var form = new MultipartFormDataContent { { new ByteArrayContent(big), "file", "huge.pdf" }, { new StringContent($$"""{"employeeId":"{{employee}}","category":"Other","title":"Huge","visibleToEmployee":false}"""), "meta" } };
        var res = await hr.PostAsync($"{B}/documents", form);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("larger than 5 MB", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Responses_carry_security_headers()
    {
        var res = await app.CreateClient().GetAsync("/health");
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());
        var api = await (await app.LoginAsync("admin@demo.ecosys")).GetAsync($"{B}/auth/me");
        Assert.Equal("no-store", api.Headers.CacheControl!.ToString());
    }

    [Fact]
    public void Production_guard_rejects_development_settings()
    {
        var dev = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payroll:SeedDemoData"] = "true",
            ["Payroll:Encryption:Key"] = "ZGV2LW9ubHkta2V5LWRvLW5vdC11c2UtaW4tcHJvZCE=",
            ["Auth:SigningKey"] = "development-signing-key-change-me-0123456789abcdef",
            ["Auth:RequireMfaForPrivilegedRoles"] = "false",
            ["ConnectionStrings:Payroll"] = "Host=db;Username=payroll;Password=postgres",
        }).Build();
        Assert.Equal(5, ProductionGuard.Problems(dev).Count());

        var prod = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payroll:Encryption:Key"] = FieldEncryptor.GenerateKey(),
            ["Auth:SigningKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
            ["ConnectionStrings:Payroll"] = "Host=db;Username=payroll;Password=Xk2-strong-9q",
        }).Build();
        Assert.Empty(ProductionGuard.Problems(prod));
    }

    [Fact]
    public async Task Kenyan_identifiers_are_normalised_and_checked()
    {
        var hr = await app.LoginAsync("admin@demo.ecosys");
        var list = await hr.GetJson($"{B}/employees?limit=1");
        var id = list["items"]![0]!["id"].Id();
        var detail = await hr.GetJson($"{B}/employees/{id}");
        var emp = detail["employee"]!.AsObject();

        emp["phone"] = "0722 123 456";
        var saved = await hr.PutJson($"{B}/employees/{id}", emp);
        Assert.Equal("+254722123456", saved["phone"].Str());

        emp["phone"] = "12345";
        var bad = await hr.PutAsJsonAsync($"{B}/employees/{id}", emp, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("isn't a valid number", await bad.Content.ReadAsStringAsync());

        var pin = await hr.PutAsJsonAsync($"{B}/employees/{id}/statutory", new { kraPin = "P051234567A", statutoryExemptions = Array.Empty<string>() }, PayrollApiFixture.Json);
        Assert.Equal(HttpStatusCode.BadRequest, pin.StatusCode);
        Assert.Contains("belongs to a company", await pin.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("Password123!", false)]
    [InlineData("Safaricom2026", false)]
    [InlineData("1234567890", false)]
    [InlineData("aaaaaaaaaaaa", false)]
    [InlineData("wanjiru.kamau99", false)] // contains the email name
    [InlineData("jacaranda flowers in october", true)]
    [InlineData("Mt-Kenya-5199m-climb", true)]
    public void Password_policy(string password, bool ok) =>
        Assert.Equal(ok, PasswordPolicy.Validate(password, "wanjiru.kamau@savanna.example", "Wanjiru Kamau") is null);
}
