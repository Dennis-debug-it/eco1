using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ecosys.Payroll.Infrastructure.Security;

/// <summary>
/// AES-256-GCM field encryption for sensitive columns (bank account numbers, KRA PINs), with a versioned keyring.
/// Ciphertext is stored as <c>enc:v{n}:&lt;base64 nonce|tag|cipher&gt;</c>; the version picks the key, so a new key can be
/// introduced, everything re-encrypted with <c>rotate-encryption</c>, and the old key retired.
/// Keys come from configuration (base64 of 32 bytes): <c>Payroll:Encryption:Key</c> is version 1, and
/// <c>Payroll:Encryption:Keys:{n}</c> adds version n. <c>Payroll:Encryption:CurrentVersion</c> (default: the highest)
/// encrypts new values. With <c>Payroll:Encryption:RejectPlaintext</c>, a column value without the prefix is an error
/// instead of being read as legacy plaintext.
/// </summary>
public sealed class FieldEncryptor
{
    private const string Marker = "enc:v";
    private readonly Dictionary<int, byte[]> _keys;
    private readonly bool _rejectPlaintext;

    /// <summary>The key version new values are encrypted with.</summary>
    public int CurrentVersion { get; }
    public IReadOnlyCollection<int> Versions => _keys.Keys;

    public FieldEncryptor(string base64Key) : this(new Dictionary<int, string> { [1] = base64Key }, 1) { }

    public FieldEncryptor(IReadOnlyDictionary<int, string> base64Keys, int currentVersion, bool rejectPlaintext = false)
    {
        if (base64Keys.Count == 0 || base64Keys.Values.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException("Payroll:Encryption:Key is not configured.");
        _keys = base64Keys.ToDictionary(k => k.Key, k =>
        {
            if (k.Key is < 1 or > 999) throw new InvalidOperationException($"Encryption key version {k.Key} is out of range (1-999).");
            byte[] key;
            try { key = Convert.FromBase64String(k.Value); } catch (FormatException) { throw new InvalidOperationException($"Encryption key version {k.Key} is not valid base64."); }
            if (key.Length != 32) throw new InvalidOperationException($"Encryption key version {k.Key} must be 32 bytes (base64).");
            return key;
        });
        if (!_keys.ContainsKey(currentVersion)) throw new InvalidOperationException($"Payroll:Encryption:CurrentVersion {currentVersion} has no key.");
        CurrentVersion = currentVersion;
        _rejectPlaintext = rejectPlaintext;
    }

    /// <summary>The keyring described by configuration (see the class summary).</summary>
    public static FieldEncryptor FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration config)
    {
        var keys = new Dictionary<int, string>();
        if (config["Payroll:Encryption:Key"] is { Length: > 0 } v1) keys[1] = v1;
        foreach (var child in config.GetSection("Payroll:Encryption:Keys").GetChildren())
        {
            if (!int.TryParse(child.Key.TrimStart('v', 'V'), out var version)) throw new InvalidOperationException($"Payroll:Encryption:Keys:{child.Key} is not a version number.");
            if (!string.IsNullOrWhiteSpace(child.Value)) keys[version] = child.Value;
        }
        if (keys.Count == 0) throw new InvalidOperationException("Payroll:Encryption:Key must be configured (base64, 32 bytes). Generate one with: openssl rand -base64 32");
        var current = int.TryParse(config["Payroll:Encryption:CurrentVersion"], out var c) ? c : keys.Keys.Max();
        return new FieldEncryptor(keys, current, string.Equals(config["Payroll:Encryption:RejectPlaintext"], "true", StringComparison.OrdinalIgnoreCase));
    }

    public static string GenerateKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string? Encrypt(string? plaintext)
    {
        if (plaintext is null) return null;
        // Already ciphertext (re-saving a loaded value): keep it if it is ours under the current key; re-encrypt it if it is
        // ours under an older key. Text that merely looks like ciphertext, e.g. typed into a form, is encrypted as text.
        if (plaintext.StartsWith(Marker, StringComparison.Ordinal) && TryDecrypt(plaintext, out var inner, out var version))
        {
            if (version == CurrentVersion) return plaintext;
            plaintext = inner!;
        }
        var key = _keys[CurrentVersion];
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plain, cipher, tag);
        var buffer = new byte[nonce.Length + tag.Length + cipher.Length];
        nonce.CopyTo(buffer, 0);
        tag.CopyTo(buffer, nonce.Length);
        cipher.CopyTo(buffer, nonce.Length + tag.Length);
        return $"{Marker}{CurrentVersion}:{Convert.ToBase64String(buffer)}";
    }

    public string? Decrypt(string? stored)
    {
        if (stored is null) return null;
        if (!stored.StartsWith(Marker, StringComparison.Ordinal))
            return _rejectPlaintext ? throw new CryptographicException("An encrypted column holds an unencrypted value.") : stored; // legacy plaintext
        return DecryptVersioned(stored, out _);
    }

    /// <summary>The key version a stored value was encrypted with; null for plaintext.</summary>
    public static int? VersionOf(string? stored)
    {
        if (stored is null || !stored.StartsWith(Marker, StringComparison.Ordinal)) return null;
        var colon = stored.IndexOf(':', Marker.Length);
        return colon > Marker.Length && int.TryParse(stored.AsSpan(Marker.Length, colon - Marker.Length), out var v) ? v : null;
    }

    private string DecryptVersioned(string stored, out int version)
    {
        version = VersionOf(stored) ?? throw new CryptographicException("The encrypted value has no key version.");
        if (!_keys.TryGetValue(version, out var key)) throw new CryptographicException($"No key is configured for encryption version {version}. Add Payroll:Encryption:Keys:{version}.");
        var buffer = Convert.FromBase64String(stored[(stored.IndexOf(':', Marker.Length) + 1)..]);
        var nonceLen = AesGcm.NonceByteSizes.MaxSize;
        var tagLen = AesGcm.TagByteSizes.MaxSize;
        var nonce = buffer.AsSpan(0, nonceLen);
        var tag = buffer.AsSpan(nonceLen, tagLen);
        var cipher = buffer.AsSpan(nonceLen + tagLen);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, tagLen);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private bool TryDecrypt(string stored, out string? plain, out int version)
    {
        try { plain = DecryptVersioned(stored, out version); return true; }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { plain = null; version = 0; return false; }
    }

    public ValueConverter<string?, string?> Converter() => new EncryptedConverter(this);
    public ValueConverter<string, string> RequiredConverter() => new RequiredEncryptedConverter(this);

    /// <summary>Masks all but the last four characters, for logs, exports and screens without salary.read.</summary>
    public static string Mask(string? value) =>
        string.IsNullOrEmpty(value) ? "" : value.Length <= 4 ? new string('*', value.Length) : new string('*', value.Length - 4) + value[^4..];
}

/// <summary>Marks a column as encrypted, so key rotation can find every one in the model.</summary>
public interface IEncryptedConverter;

public sealed class EncryptedConverter(FieldEncryptor e) : ValueConverter<string?, string?>(v => e.Encrypt(v), v => e.Decrypt(v)), IEncryptedConverter;

public sealed class RequiredEncryptedConverter(FieldEncryptor e) : ValueConverter<string, string>(v => e.Encrypt(v)!, v => e.Decrypt(v)!), IEncryptedConverter;

/// <summary>PBKDF2 password hashing for the built-in development identity provider.</summary>
public static class PasswordHasher
{
    private const int Iterations = 210_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    /// <summary>False for a wrong password or a stored value that isn't a hash this class wrote (never throws).</summary>
    public static bool Verify(string password, string? stored)
    {
        if (stored is null) return false;
        var parts = stored.Split(':');
        if (parts.Length != 4 || parts[0] != "pbkdf2" || !int.TryParse(parts[1], out var iterations) || iterations is < 1 or > 10_000_000) return false;
        byte[] salt, expected;
        try { salt = Convert.FromBase64String(parts[2]); expected = Convert.FromBase64String(parts[3]); }
        catch (FormatException) { return false; }
        if (expected.Length == 0) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>
    /// Costs the same as checking a real password, for sign-ins to accounts that don't exist: otherwise the quick answer
    /// for an unknown email tells an attacker which addresses have accounts.
    /// </summary>
    public static void SpendEquivalentTime(string password) => Verify(password, DummyHash.Value);

    private static readonly Lazy<string> DummyHash = new(() => Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))));
}
