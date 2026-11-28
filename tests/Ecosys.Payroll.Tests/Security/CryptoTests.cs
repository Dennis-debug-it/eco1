using Ecosys.Payroll.Infrastructure.Security;

namespace Ecosys.Payroll.Tests.Security;

public class CryptoTests
{
    private static readonly FieldEncryptor Encryptor = new(FieldEncryptor.GenerateKey());

    [Theory]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2:abc:c2FsdA==:aGFzaA==")]      // iterations not a number (used to throw)
    [InlineData("pbkdf2:1000:%%%:aGFzaA==")]          // salt not base64
    [InlineData("pbkdf2:-5:c2FsdA==:aGFzaA==")]
    [InlineData("pbkdf2:1000:c2FsdA==:")]
    public void A_malformed_stored_hash_fails_closed(string stored) =>
        Assert.False(PasswordHasher.Verify("whatever", stored));

    [Fact]
    public void Hashes_still_verify() => Assert.True(PasswordHasher.Verify("lamu-island-dhow", PasswordHasher.Hash("lamu-island-dhow")));

    [Fact]
    public void Text_that_only_looks_like_ciphertext_is_encrypted()
    {
        const string forged = "enc:v1:this-is-not-ciphertext";
        var stored = Encryptor.Encrypt(forged)!;
        Assert.NotEqual(forged, stored);
        Assert.Equal(forged, Encryptor.Decrypt(stored));
    }

    [Fact]
    public void Real_ciphertext_is_kept_as_it_is()
    {
        var once = Encryptor.Encrypt("01234567890")!;
        Assert.Equal(once, Encryptor.Encrypt(once));
    }
}
