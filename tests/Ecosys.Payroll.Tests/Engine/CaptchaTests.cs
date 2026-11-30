using System.Net;
using System.Text;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecosys.Payroll.Tests.Engine;

public class CaptchaTests
{
    private sealed class Cloudflare(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return answer(request);
        }
    }

    private static (TurnstileVerifier, Cloudflare) Verifier(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var cf = new Cloudflare(answer);
        return (new TurnstileVerifier(new HttpClient(cf), new CaptchaOptions("Turnstile", "site", "the-secret"), NullLogger<TurnstileVerifier>.Instance), cf);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_token_cloudflare_accepts_passes_and_sends_the_secret_and_address()
    {
        var (v, cf) = Verifier(r => { Assert.Equal(TurnstileVerifier.VerifyUrl, r.RequestUri!.ToString()); return Json("""{"success":true}"""); });
        Assert.True(await v.VerifyAsync("tok", "41.90.1.2", default));
        Assert.Contains("secret=the-secret", cf.Bodies[0]);
        Assert.Contains("response=tok", cf.Bodies[0]);
        Assert.Contains("remoteip=41.90.1.2", cf.Bodies[0]);
    }

    [Fact]
    public async Task Refused_missing_or_unverifiable_tokens_fail_closed()
    {
        Assert.False(await Verifier(_ => Json("""{"success":false,"error-codes":["invalid-input-response"]}""")).Item1.VerifyAsync("tok", null, default));
        Assert.False(await Verifier(_ => Json("oops", HttpStatusCode.InternalServerError)).Item1.VerifyAsync("tok", null, default));
        Assert.False(await Verifier(_ => throw new HttpRequestException("down")).Item1.VerifyAsync("tok", null, default)); // Cloudflare unreachable: refuse
        var (v, cf) = Verifier(_ => Json("""{"success":true}"""));
        Assert.False(await v.VerifyAsync("", null, default));
        Assert.False(await v.VerifyAsync(new string('x', 5000), null, default));
        Assert.Empty(cf.Bodies); // never asked about an empty or oversized token
    }

    [Fact]
    public void The_check_is_on_only_with_the_provider_and_both_keys()
    {
        IConfiguration C(params (string, string)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build();
        Assert.True(CaptchaOptions.From(C(("Captcha:Provider", "Turnstile"), ("Captcha:SiteKey", "s"), ("Captcha:SecretKey", "k"))).Enabled);
        Assert.False(CaptchaOptions.From(C(("Captcha:Provider", "Turnstile"), ("Captcha:SiteKey", "s"))).Enabled);
        Assert.False(CaptchaOptions.From(C()).Enabled);
    }
}
