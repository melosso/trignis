using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Trignis.Services;
using Xunit;

namespace Trignis.Tests.Services;

/// <summary>
/// Tests for EncryptionService: round-trip encryption, IsEncrypted detection and invalid input errors. Each test creates a temp directory with an "environments" folder: FindProjectRoot resolves to that directory.
/// </summary>
public sealed class EncryptionServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EncryptionService _svc;

    public EncryptionServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"trignis-enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempDir, "environments")); // anchor for FindProjectRoot
        _svc = new EncryptionService(_tempDir);
    }

    public void Dispose()
    {
        Directory.Delete(_tempDir, recursive: true);
    }

    // IsEncrypted
    [Fact]
    public void IsEncrypted_ReturnsFalse_ForPlaintext()
    {
        Assert.False(_svc.IsEncrypted("hello world"));
    }

    [Fact]
    public void IsEncrypted_ReturnsFalse_ForEmpty()
    {
        Assert.False(_svc.IsEncrypted(string.Empty));
    }

    [Fact]
    public void IsEncrypted_ReturnsTrue_ForEncryptedContent()
    {
        var encrypted = _svc.Encrypt("secret");
        Assert.True(_svc.IsEncrypted(encrypted));
    }

    [Fact]
    public void IsEncrypted_ReturnsTrue_OnlyWhenPwencPrefixPresent()
    {
        Assert.True(_svc.IsEncrypted("PWENC:somedata::moredata"));
        Assert.False(_svc.IsEncrypted("pwenc:lowercase"));   // prefix is case-sensitive
        Assert.False(_svc.IsEncrypted("NOTENC:data"));
    }

    // Encrypt
    [Fact]
    public void Encrypt_ReturnsPwencPrefixedString()
    {
        var result = _svc.Encrypt("my-secret-value");
        Assert.StartsWith("PWENC:", result);
    }

    [Fact]
    public void Encrypt_ProducesDifferentCiphertext_ForSamePlaintext()
    {
        // AES uses a random IV, so two encryptions must differ
        var a = _svc.Encrypt("same input");
        var b = _svc.Encrypt("same input");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Encrypt_DoesNotReturnPlaintext()
    {
        var result = _svc.Encrypt("super-secret");
        Assert.DoesNotContain("super-secret", result);
    }

    // Round-trip
    [Fact]
    public void Encrypt_ThenDecrypt_ReturnsOriginalValue()
    {
        const string original = "Server=prod;Password=hunter2;";
        var encrypted = _svc.Encrypt(original);
        var decrypted = _svc.Decrypt(encrypted);
        Assert.Equal(original, decrypted);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("unicode: \u00e9\u00e0\u00fc")]
    [InlineData("connection string with spaces and symbols: @#$%")]
    [InlineData("very long value: " + "x")]  // short, full long strings handled in next test
    public void Encrypt_Decrypt_RoundTrip_Various(string plaintext)
    {
        var decrypted = _svc.Decrypt(_svc.Encrypt(plaintext));
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void Encrypt_Decrypt_RoundTrip_LongValue()
    {
        var longValue = new string('A', 10_000);
        Assert.Equal(longValue, _svc.Decrypt(_svc.Encrypt(longValue)));
    }

    // Decrypt error handling
    [Fact]
    public void Decrypt_ThrowsInvalidOperation_ForPlaintext()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            _svc.Decrypt("this is plaintext, not encrypted"));
        Assert.Contains("not encrypted", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decrypt_ThrowsFormatException_ForMalformedEncryptedString()
    {
        // Has PWENC: prefix but body is not valid Base64/format
        Assert.Throws<FormatException>(() =>
            _svc.Decrypt("PWENC:garbage::more-garbage"));
    }

    [Fact]
    public void Decrypt_ThrowsFormatException_ForPartialPwencHeader()
    {
        // "PWENC:" prefix exists but content section is missing, so service throws FormatException
        Assert.Throws<FormatException>(() =>
            _svc.Decrypt("PWENC:"));
    }

    // Key pair persistence
    [Fact]
    public void SecondInstance_SameDirectory_ReusesExistingKeyPair()
    {
        // A second service pointing at the same root must use the same keys
        var svc2 = new EncryptionService(_tempDir);

        const string plaintext = "cross-instance secret";
        var encrypted = _svc.Encrypt(plaintext);
        var decrypted = svc2.Decrypt(encrypted);

        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void DifferentDirectories_HaveDifferentKeyPairs_CannotCrossDecrypt()
    {
        var tempDir2 = Path.Combine(Path.GetTempPath(), $"trignis-enc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir2, "environments"));
        try
        {
            var svc2 = new EncryptionService(tempDir2);
            var encrypted = _svc.Encrypt("my value");

            // Decrypting with a different key pair should fail
            Assert.ThrowsAny<Exception>(() => svc2.Decrypt(encrypted));
        }
        finally
        {
            Directory.Delete(tempDir2, recursive: true);
        }
    }

    [Fact]
    public void EncryptConfigFile_EncryptsSecrets_AndLeavesNoTempFile()
    {
        var file = Path.Combine(_tempDir, "environments", "prod.yaml");
        File.WriteAllText(file, "databases:\n  main: \"Server=db;Password=secret\"\n");

        Assert.True(_svc.EncryptConfigFile(file));

        Assert.DoesNotContain("secret", File.ReadAllText(file));
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void ConfiguredKey_RekeysPrivateKeyWrittenUnderFallbackKey()
    {
        var dir = Path.Combine(_tempDir, "rekey");
        var secret = new EncryptionService(_tempDir, dir, EncryptionService.FallbackKey).Encrypt("secret");

        var rekeyed = new EncryptionService(_tempDir, dir, "a-real-key-of-at-least-32-characters");
        Assert.Equal("secret", rekeyed.Decrypt(secret));

        // The file is now under the configured key: the fallback key no longer opens it
        Assert.Throws<InvalidOperationException>(() => new EncryptionService(_tempDir, dir, EncryptionService.FallbackKey));
    }

    [Theory]
    [InlineData("short key")]
    [InlineData("a-key-that-is-longer-than-32-characters-in-total")]
    [InlineData(EncryptionService.FallbackKey)]
    public void OldKeyFile_IsReadAndRewritten(string oldKey)
    {
        var dir = Path.Combine(_tempDir, "old");
        var secret = new EncryptionService(_tempDir, dir, "any").Encrypt("secret");
        var file = Path.Combine(dir, "recovery.baklz4");
        File.WriteAllText(file, OldFormat(EncryptionService.DecryptPrivateKey(File.ReadAllText(file), "any"), oldKey));

        var key = oldKey == EncryptionService.FallbackKey ? "first key of my own" : oldKey;
        Assert.Equal("secret", new EncryptionService(_tempDir, dir, key).Decrypt(secret));
        Assert.StartsWith("TRIGNIS2:", File.ReadAllText(file));
        Assert.Equal("secret", new EncryptionService(_tempDir, dir, key).Decrypt(secret));
        Assert.Equal([file], Directory.GetFiles(dir));
    }

    [Fact]
    public void Key_AcceptsNonAscii_AndUsesEveryCharacter()
    {
        var dir = Path.Combine(_tempDir, "long");
        const string key = "wachtwoord-één-met-meer-dan-32-tekens-";
        var secret = new EncryptionService(_tempDir, dir, key + "a").Encrypt("secret");

        Assert.Equal("secret", new EncryptionService(_tempDir, dir, key + "a").Decrypt(secret));
        Assert.Throws<InvalidOperationException>(() => new EncryptionService(_tempDir, dir, key + "b"));
    }

    [Fact]
    public void SessionKeys_RoundTrip_AndPlainOnesAreRemoved()
    {
        var plain = new System.Xml.Linq.XElement("masterKey", "session signing key");
        var info = new Trignis.Helpers.KeyRingEncryptor(_svc).Encrypt(plain);
        using var services = new ServiceCollection().AddSingleton(_svc).BuildServiceProvider();

        Assert.DoesNotContain("session signing key", info.EncryptedElement.ToString());
        Assert.Equal(plain.ToString(), new Trignis.Helpers.KeyRingDecryptor(services).Decrypt(info.EncryptedElement).ToString());

        File.WriteAllText(Path.Combine(_tempDir, "key-old.xml"), plain.ToString());
        File.WriteAllText(Path.Combine(_tempDir, "key-new.xml"), info.EncryptedElement.ToString());
        Trignis.Helpers.KeyRingEncryptor.RemovePlainKeys(_tempDir);
        Assert.Equal([Path.Combine(_tempDir, "key-new.xml")], Directory.GetFiles(_tempDir, "key-*.xml"));
    }

    private static string OldFormat(string pem, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key.PadRight(32)[..32]);
        return Convert.ToBase64String([.. aes.IV, .. aes.EncryptCbc(Encoding.UTF8.GetBytes(pem), aes.IV)]);
    }
}
