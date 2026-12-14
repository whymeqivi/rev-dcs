using System.Security.Cryptography;
using System.Text;
using DocumentControl.Infrastructure.Security;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DocumentControl.Tests.Security;

public class Ed25519CryptoTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_test_key_{Guid.NewGuid():N}.key");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public void KeyProvider_GeneratesNewKey_WhenFileDoesNotExist()
    {
        string keyPath = CreateTempKeyPath();
        Assert.False(File.Exists(keyPath));

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.True(File.Exists(keyPath));
        byte[] privBytes = provider.GetPrivateKeyBytes();
        byte[] pubBytes = provider.GetPublicKeyBytes();

        Assert.NotNull(privBytes);
        Assert.Equal(32, privBytes.Length);
        Assert.NotNull(pubBytes);
        Assert.Equal(32, pubBytes.Length);
        Assert.Equal(keyPath, provider.GetKeyFilePath());

        // File should contain 64-character hex string
        string content = File.ReadAllText(keyPath).Trim();
        Assert.Equal(64, content.Length);
        Assert.Equal(Convert.ToHexString(privBytes).ToLowerInvariant(), content);
    }

    [Fact]
    public void KeyProvider_LoadsExistingRawBinaryKey()
    {
        string keyPath = CreateTempKeyPath();
        byte[] expectedSeed = new byte[32];
        RandomNumberGenerator.Fill(expectedSeed);

        File.WriteAllBytes(keyPath, expectedSeed);
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.Equal(expectedSeed, provider.GetPrivateKeyBytes());
        Assert.Equal(32, provider.GetPublicKeyBytes().Length);
    }

    [Fact]
    public void KeyProvider_LoadsExistingHexKey()
    {
        string keyPath = CreateTempKeyPath();
        byte[] expectedSeed = new byte[32];
        RandomNumberGenerator.Fill(expectedSeed);

        string hex = Convert.ToHexString(expectedSeed).ToLowerInvariant();
        File.WriteAllText(keyPath, hex);
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.Equal(expectedSeed, provider.GetPrivateKeyBytes());
    }

    [Fact]
    public void KeyProvider_LoadsExistingBase64Key()
    {
        string keyPath = CreateTempKeyPath();
        byte[] expectedSeed = new byte[32];
        RandomNumberGenerator.Fill(expectedSeed);

        string b64 = Convert.ToBase64String(expectedSeed);
        File.WriteAllText(keyPath, b64);
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.Equal(expectedSeed, provider.GetPrivateKeyBytes());
    }

    [Fact]
    public void KeyProvider_Throws_WhenKeyFileHasInvalidLength()
    {
        string keyPath = CreateTempKeyPath();
        File.WriteAllBytes(keyPath, new byte[16]); // Invalid length
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        Assert.Throws<InvalidOperationException>(() => new Ed25519KeyProvider(keyPath));
    }

    [Fact]
    public void KeyProvider_Throws_WhenKeyFileHasCorruptHex()
    {
        string keyPath = CreateTempKeyPath();
        // 64 characters but non-hex 'ZZZZ...'
        File.WriteAllText(keyPath, new string('Z', 64));
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        Assert.Throws<InvalidOperationException>(() => new Ed25519KeyProvider(keyPath));
    }

    [Fact]
    public void Signer_Sign_ProducesValidEd25519Signature()
    {
        string keyPath = CreateTempKeyPath();
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        byte[] payload = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog");
        string signatureHex = signer.Sign(payload);

        Assert.NotNull(signatureHex);
        Assert.Equal(128, signatureHex.Length); // 64 bytes in hex
        Assert.True(signatureHex == signatureHex.ToLowerInvariant(), "Signature should be lowercase hex");

        // Verify using independent BouncyCastle Ed25519Signer
        byte[] signatureBytes = Convert.FromHexString(signatureHex);
        byte[] publicKeyBytes = provider.GetPublicKeyBytes();

        var verifier = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
        var pubParams = new Ed25519PublicKeyParameters(publicKeyBytes, 0);
        verifier.Init(forSigning: false, pubParams);
        verifier.BlockUpdate(payload, 0, payload.Length);
        bool isValid = verifier.VerifySignature(signatureBytes);

        Assert.True(isValid, "Generated signature must verify successfully with the public key");
    }

    [Fact]
    public void Signer_SignCanonicalPayload_ProducesVerifiableSignature()
    {
        string keyPath = CreateTempKeyPath();
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        string timestamp = "1731920000";
        string nonce = "abcdef1234567890abcdef";
        string bodyJson = "[{\"id\":1,\"packageName\":\"DocA\",\"status\":1}]";

        string signatureHex = signer.SignCanonicalPayload(timestamp, nonce, bodyJson);

        Assert.NotNull(signatureHex);
        Assert.Equal(128, signatureHex.Length);

        // Expected canonical format: "{timestamp}:{nonce}:{bodyJson}"
        string expectedCanonical = $"{timestamp}:{nonce}:{bodyJson}";
        byte[] canonicalBytes = Encoding.UTF8.GetBytes(expectedCanonical);

        // Verify with BouncyCastle
        byte[] signatureBytes = Convert.FromHexString(signatureHex);
        var verifier = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
        verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(provider.GetPublicKeyBytes(), 0));
        verifier.BlockUpdate(canonicalBytes, 0, canonicalBytes.Length);

        Assert.True(verifier.VerifySignature(signatureBytes));
    }

    [Fact]
    public void Signer_SignCanonicalPayload_ThrowsOnNullArguments()
    {
        string keyPath = CreateTempKeyPath();
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        Assert.Throws<ArgumentException>(() => signer.SignCanonicalPayload(null!, "nonce123", "body"));
        Assert.Throws<ArgumentException>(() => signer.SignCanonicalPayload("", "nonce123", "body"));
        Assert.Throws<ArgumentException>(() => signer.SignCanonicalPayload("1731920000", null!, "body"));
        Assert.Throws<ArgumentException>(() => signer.SignCanonicalPayload("1731920000", "", "body"));
    }
}
