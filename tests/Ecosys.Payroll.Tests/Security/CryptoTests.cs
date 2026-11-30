using Microsoft.Extensions.Configuration;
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

    [Fact]
    public void A_keyring_reads_every_version_and_writes_the_current_one()
    {
        var k1 = FieldEncryptor.GenerateKey(); var k2 = FieldEncryptor.GenerateKey();
        var old = new FieldEncryptor(k1);
        var ring = new FieldEncryptor(new Dictionary<int, string> { [1] = k1, [2] = k2 }, 2);
        var v1 = old.Encrypt("A012345678Z")!;
        Assert.StartsWith("enc:v1:", v1);
        Assert.Equal("A012345678Z", ring.Decrypt(v1));
        var v2 = ring.Encrypt("A012345678Z")!;
        Assert.StartsWith("enc:v2:", v2);
        Assert.Equal(2, FieldEncryptor.VersionOf(v2));
        Assert.StartsWith("enc:v2:", ring.Encrypt(v1)); // old ciphertext handed back is moved to the current key
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => old.Decrypt(v2)); // a missing key is an error, never garbage
    }

    [Fact]
    public void Plaintext_can_be_refused_once_everything_is_encrypted()
    {
        var k = FieldEncryptor.GenerateKey();
        Assert.Equal("legacy", new FieldEncryptor(k).Decrypt("legacy"));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => new FieldEncryptor(new Dictionary<int, string> { [1] = k }, 1, rejectPlaintext: true).Decrypt("legacy"));
    }

    [Fact]
    public void Configuration_builds_the_keyring()
    {
        var k1 = FieldEncryptor.GenerateKey(); var k3 = FieldEncryptor.GenerateKey();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payroll:Encryption:Key"] = k1, ["Payroll:Encryption:Keys:3"] = k3,
        }).Build();
        var ring = FieldEncryptor.FromConfiguration(config);
        Assert.Equal(3, ring.CurrentVersion);
        Assert.Equal([1, 3], ring.Versions.Order());
    }
}
