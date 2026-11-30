using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Ecosys.Payroll.Infrastructure.Security;

/// <summary>
/// The bot check on public forms (sign-up, resending its confirmation). Configured only on the server:
/// <c>Captcha:Provider</c> (<c>Turnstile</c>, or empty for none), <c>Captcha:SiteKey</c> (public, shown to the browser)
/// and <c>Captcha:SecretKey</c> (never leaves the server, never in the database or console).
/// </summary>
public sealed record CaptchaOptions(string? Provider, string? SiteKey, string? SecretKey)
{
    public const string Turnstile = "Turnstile";
    public bool Enabled => Provider == Turnstile && !string.IsNullOrWhiteSpace(SiteKey) && !string.IsNullOrWhiteSpace(SecretKey);

    public static CaptchaOptions From(IConfiguration config)
    {
        static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        return new CaptchaOptions(T(config["Captcha:Provider"]), T(config["Captcha:SiteKey"]), T(config["Captcha:SecretKey"]));
    }
}

public interface ICaptchaVerifier
{
    /// <summary>Whether the token from the browser proves a person completed the check. Never throws for a bad token.</summary>
    Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct);
}

/// <summary>
/// Cloudflare Turnstile (https://developers.cloudflare.com/turnstile/): the browser widget gives a one-time token, which
/// this checks with Cloudflare. If Cloudflare can't be reached the check fails closed: the form is refused, not let through.
/// </summary>
public sealed class TurnstileVerifier(HttpClient http, CaptchaOptions options, ILogger<TurnstileVerifier> log) : ICaptchaVerifier
{
    public const string VerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    public async Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048) return false;
        var form = new Dictionary<string, string> { ["secret"] = options.SecretKey ?? "", ["response"] = token };
        if (!string.IsNullOrWhiteSpace(remoteIp)) form["remoteip"] = remoteIp;
        try
        {
            using var res = await http.PostAsync(VerifyUrl, new FormUrlEncodedContent(form), ct);
            if (!res.IsSuccessStatusCode) { log.LogWarning("Turnstile answered {Status}", (int)res.StatusCode); return false; }
            var body = await res.Content.ReadFromJsonAsync<TurnstileResult>(ct);
            if (body is { Success: false }) log.LogInformation("Turnstile refused a token: {Codes}", string.Join(",", body.ErrorCodes ?? []));
            return body?.Success == true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning(ex, "Couldn't reach Turnstile; refusing the form.");
            return false;
        }
    }

    private sealed record TurnstileResult([property: JsonPropertyName("success")] bool Success, [property: JsonPropertyName("error-codes")] string[]? ErrorCodes);
}

/// <summary>No bot check configured: every form passes.</summary>
public sealed class NoCaptcha : ICaptchaVerifier
{
    public Task<bool> VerifyAsync(string? token, string? remoteIp, CancellationToken ct) => Task.FromResult(true);
}
