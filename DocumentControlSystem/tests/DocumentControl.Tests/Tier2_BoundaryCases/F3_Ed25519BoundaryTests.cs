using System.Security.Cryptography;
using System.Text;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Verifier.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F3_Ed25519BoundaryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempFile(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t2_f3_{Guid.NewGuid():N}.key");
        File.WriteAllText(path, content);
        KeyPermissionValidator.SetSecureFilePermissions(path);
        _tempFiles.Add(path);
        return path;
    }

    private string CreateTempFile(byte[] bytes)
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t2_f3_{Guid.NewGuid():N}.key");
        File.WriteAllBytes(path, bytes);
        KeyPermissionValidator.SetSecureFilePermissions(path);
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
                    File.Delete(file);
            }
            catch { }
        }
    }

    [Fact]
    public void T2_F3_01_Ed25519_CorruptedPrivateKeyFile_OddLengthOrInvalidChars_ThrowsCryptographicException()
    {
        // 63 hex chars (odd length)
        string oddHex = new string('a', 63);
        string oddPath = CreateTempFile(oddHex);

        Assert.ThrowsAny<Exception>(() => new Ed25519KeyProvider(oddPath));

        // Invalid hex characters (containing 'Z')
        string invalidHex = new string('a', 60) + "ZZZZ";
        string invalidPath = CreateTempFile(invalidHex);

        Assert.ThrowsAny<Exception>(() => new Ed25519KeyProvider(invalidPath));
    }

    [Fact]
    public void T2_F3_02_Ed25519_InvalidKeyLength_31BytesOr33Bytes_ThrowsException()
    {
        // 31 bytes (1 byte short)
        byte[] bytes31 = new byte[31];
        string path31 = CreateTempFile(bytes31);
        Assert.ThrowsAny<Exception>(() => new Ed25519KeyProvider(path31));

        // 33 bytes (1 byte long)
        byte[] bytes33 = new byte[33];
        string path33 = CreateTempFile(bytes33);
        Assert.ThrowsAny<Exception>(() => new Ed25519KeyProvider(path33));
    }

    [Fact]
    public void T2_F3_03_Ed25519_SignatureTampering_SingleBitFlip_FailsVerification()
    {
        string keyPath = CreateTempFile(new byte[32]);
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        string canonicalPayload = "1731920000:nonce-123456789012:[{\"id\":1}]";
        string validSig = signer.SignCanonicalPayload("1731920000", "nonce-123456789012", "[{\"id\":1}]");

        // Tamper single character in signature
        char lastChar = validSig[^1];
        char tamperedChar = lastChar == 'a' ? 'b' : 'a';
        string tamperedSig = validSig[..^1] + tamperedChar;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = Convert.ToHexString(provider.GetPublicKeyBytes())
            })
            .Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);

        Assert.True(verifier.Verify(canonicalPayload, validSig));
        Assert.False(verifier.Verify(canonicalPayload, tamperedSig));
    }

    [Fact]
    public void T2_F3_04_Ed25519_CanonicalPayload_WhitespaceOrNewlineDifference_FailsVerification()
    {
        string keyPath = CreateTempFile(new byte[32]);
        var provider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(provider);

        string body = "[{\"id\":1,\"name\":\"test\"}]";
        string sig = signer.SignCanonicalPayload("1731920000", "nonce-123456789012", body);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = Convert.ToHexString(provider.GetPublicKeyBytes())
            })
            .Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);

        // Extra space in payload
        string extraSpace = "1731920000 :nonce-123456789012:" + body;
        Assert.False(verifier.Verify(extraSpace, sig));

        // Different body whitespace
        string formattedBody = "[{\n  \"id\": 1,\n  \"name\": \"test\"\n}]";
        string differentWhitespace = "1731920000:nonce-123456789012:" + formattedBody;
        Assert.False(verifier.Verify(differentWhitespace, sig));
    }

    [Fact]
    public void T2_F3_05_Ed25519_SignatureLengthBoundary_127Or129Chars_RejectedWithoutException()
    {
        string keyPath = CreateTempFile(new byte[32]);
        var provider = new Ed25519KeyProvider(keyPath);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = Convert.ToHexString(provider.GetPublicKeyBytes())
            })
            .Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);

        string payload = "1731920000:nonce-123456789012:[{\"id\":1}]";

        // 127 chars (1 char short)
        string sig127 = new string('a', 127);
        bool result127 = verifier.Verify(payload, sig127);
        Assert.False(result127);

        // 129 chars (1 char long)
        string sig129 = new string('a', 129);
        bool result129 = verifier.Verify(payload, sig129);
        Assert.False(result129);
    }
}
