using System.Security.Cryptography;
using System.Text;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Services;

namespace Ecosys.Payroll.Infrastructure.Security;

/// <summary>What happened when a code was asked for: sent now, or held back because one went out moments ago.</summary>
public sealed record CodeSend(bool Sent, string SentTo, int ResendInSeconds);

/// <summary>
/// Six-digit one-time codes for two-step verification by email (and, once a provider is set up, SMS or voice call).
/// A code lasts <see cref="Lifetime"/>, works once, and only its hash is kept on the account. A new code can be sent
/// once <see cref="Cooldown"/> has passed; sending one replaces the last. Wrong codes count towards the account lockout
/// wherever they are checked.
/// </summary>
public sealed class OneTimeCodes(NotificationService notify)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Sends a code by the user's method, unless one went out within <see cref="Cooldown"/> (then the last one still
    /// stands). <paramref name="purpose"/> finishes "Use it to …", e.g. "sign in". Call SaveChanges afterwards.
    /// </summary>
    public CodeSend Send(User user, string purpose, DateTimeOffset now)
    {
        var sentTo = Destination(user);
        if (user.MfaCodeSentAt is { } last && now - last < Cooldown && user.MfaCodeExpiresAt > now)
            return new CodeSend(false, sentTo, (int)Math.Ceiling((Cooldown - (now - last)).TotalSeconds));

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        user.MfaCodeHash = Hash(user.Id, code);
        user.MfaCodeSentAt = now;
        user.MfaCodeExpiresAt = now + Lifetime;
        var until = BusinessClock.ToLocal(user.MfaCodeExpiresAt.Value);
        switch (user.MfaMethod)
        {
            case MfaMethod.Email:
                // The code sits in the outbox row as sent; it is useless once used or after ten minutes.
                notify.Enqueue(NotificationChannel.Email, user.Email, user.DisplayName, "auth.mfa.code", $"Your Ecosys Payroll verification code: {code}",
                    $"Your verification code is {code}. Use it to {purpose}. It works once and expires at {until:HH:mm} {BusinessClock.Abbreviation} (in {Lifetime.TotalMinutes:0} minutes).\n\n" +
                    "Never share this code: Ecosys staff will never ask for it. If you didn't just try to sign in, someone may know your password: change it now and tell your administrator.",
                    nameof(User), user.Id, user.TenantId);
                break;
            default:
                throw new InvalidOperationException($"{user.MfaMethod} codes come from the user's authenticator app, not from the server.");
        }
        return new CodeSend(true, sentTo, (int)Cooldown.TotalSeconds);
    }

    /// <summary>Checks a code and uses it up. False if wrong, expired or already used.</summary>
    public static bool Consume(User user, string? code, DateTimeOffset now)
    {
        code = code?.Trim().Replace(" ", "");
        if (user.MfaCodeHash is null || user.MfaCodeExpiresAt is not { } expires || expires <= now) return false;
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return false;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(user.Id, code)), Encoding.ASCII.GetBytes(user.MfaCodeHash))) return false;
        user.MfaCodeHash = null; user.MfaCodeExpiresAt = null;
        return true;
    }

    public static void Clear(User user) { user.MfaCodeHash = null; user.MfaCodeExpiresAt = null; user.MfaCodeSentAt = null; }

    /// <summary>Where the code went, partly hidden, e.g. "j•••@example.co.ke".</summary>
    public static string Destination(User user) => user.MfaMethod switch
    {
        MfaMethod.Email => MaskEmail(user.Email),
        _ => "your authenticator app",
    };

    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0) return "•••";
        return $"{email[0]}{new string('•', Math.Min(Math.Max(at - 1, 3), 6))}{email[at..]}";
    }

    private static string Hash(Guid userId, string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}:{code}")));
}
