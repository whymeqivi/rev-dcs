using System.Security.Cryptography;
using System.Text;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Verifier.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Parameters;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F3_Ed25519KeyTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_f3_key_{Guid.NewGuid():N}.key");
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
    public void T1_F3_01_Ed25519KeyProvider_GenerateAndLoadKey_Roundtrip()
    {
        string keyPath = CreateTempKeyPath();
        Assert.False(File.Exists(keyPath));

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.True(File.Exists(keyPath));
        byte[] privBytes = provider.GetPrivateKeyBytes();
        byte[] pubBytes = provider.GetPublicKeyBytes();

        Assert.Equal(32, privBytes.Length);
        Assert.Equal(32, pubBytes.Length);

        // Derive public key independently via BouncyCastle
        var privateKeyParams = new Ed25519PrivateKeyParameters(privBytes, 0);
        byte[] expectedPub = privateKeyParams.GeneratePublicKey().GetEncoded();
        Assert.Equal(expectedPub, pubBytes);
    }

    [Fact]
    public void T1_F3_02_Ed25519KeyProvider_LoadFromHexKeyFile_Succeeds()
    {
        string keyPath = CreateTempKeyPath();
        byte[] expectedSeed = new byte[32];
        RandomNumberGenerator.Fill(expectedSeed);
        string hex = Convert.ToHexString(expectedSeed).ToLowerInvariant();

        File.WriteAllText(keyPath, hex);
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.Equal(expectedSeed, provider.GetPrivateKeyBytes());
        Assert.Equal(32, provider.GetPublicKeyBytes().Length);
    }

    [Fact]
    public void T1_F3_03_Ed25519KeyProvider_LoadFromBase64KeyFile_Succeeds()
    {
        string keyPath = CreateTempKeyPath();
        byte[] expectedSeed = new byte[32];
        RandomNumberGenerator.Fill(expectedSeed);
        string b64 = Convert.ToBase64String(expectedSeed);

        File.WriteAllText(keyPath, b64);
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var provider = new Ed25519KeyProvider(keyPath);

        Assert.Equal(expectedSeed, provider.GetPrivateKeyBytes());
        Assert.Equal(32, provider.GetPublicKeyBytes().Length);
    }

    [Fact]
    public void T1_F3_04_Ed25519Signer_SignCanonicalPayload_ProducesValidSignature()
    {
        string keyPath = CreateTempKeyPath();
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        string timestamp = "1731920000";
        string nonce = "nonce-test-12345678";
        string body = "[{\"id\":100001,\"packageName\":\"TestPkg\"}]";

        string sigHex = signer.SignCanonicalPayload(timestamp, nonce, body);

        Assert.Equal(128, sigHex.Length);

        // Verify with DocumentControl.Verifier's Ed25519SignatureVerifier
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sync:DcsPublicKey"] = Convert.ToHexString(provider.GetPublicKeyBytes()) })
            .Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        bool verified = verifier.Verify($"{timestamp}:{nonce}:{body}", sigHex);
        Assert.True(verified);
    }

    [Fact]
    public void T1_F3_05_Ed25519Signer_SignArbitraryBytes_MatchesVerifier()
    {
        string keyPath = CreateTempKeyPath();
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        byte[] data = Encoding.UTF8.GetBytes("arbitrary test message for ed25519 verification");
        string sigHex = signer.Sign(data);

        Assert.Equal(128, sigHex.Length);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sync:DcsPublicKey"] = Convert.ToHexString(provider.GetPublicKeyBytes()) })
            .Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        bool verified = verifier.Verify(Encoding.UTF8.GetString(data), sigHex);
        Assert.True(verified);
    }
}
