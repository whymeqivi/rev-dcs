using System.Text;
using DocumentControl.Verifier.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace DocumentControl.Verifier.Tests.Security;

/// <summary>
/// Unit-тесты для Ed25519SignatureVerifier (RFC 8032).
///
/// ПАСПОРТ:
/// - Проверка валидной подписи (Hex и Base64).
/// - Отклонение поддельной подписи (Tampered Signature).
/// - Отклонение измененных данных полезной нагрузки (Tampered Payload).
/// - Отклонение некорректных длин ключей и подписей (Fail-Safe без исключений).
/// - Проверка поведения при отсутствии настроенного открытого ключа.
/// </summary>
public sealed class Ed25519SignatureVerifierTests
{
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly byte[] _pubKeyBytes;
    private readonly string _pubKeyHex;
    private readonly string _pubKeyBase64;

    public Ed25519SignatureVerifierTests()
    {
        var random = new SecureRandom();
        var keyGen = new Ed25519KeyPairGenerator();
        keyGen.Init(new Ed25519KeyGenerationParameters(random));
        var pair = keyGen.GenerateKeyPair();

        _privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        _publicKey = (Ed25519PublicKeyParameters)pair.Public;

        _pubKeyBytes = _publicKey.GetEncoded();
        _pubKeyHex = Convert.ToHexString(_pubKeyBytes);
        _pubKeyBase64 = Convert.ToBase64String(_pubKeyBytes);
    }

    private string SignPayload(string payload)
    {
        byte[] dataBytes = Encoding.UTF8.GetBytes(payload);
        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        signer.BlockUpdate(dataBytes, 0, dataBytes.Length);
        byte[] sigBytes = signer.GenerateSignature();
        return Convert.ToHexString(sigBytes);
    }

    [Fact]
    public void Verify_ValidSignature_HexKey_ReturnsTrue()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = _pubKeyHex
            })
            .Build();

        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        string payload = "1762958400:nonce-abc:{\"versions\":[{\"id\":45}]}";
        string signature = SignPayload(payload);

        // Act
        bool result = verifier.Verify(payload, signature);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void Verify_ValidSignature_Base64KeyAndSignature_ReturnsTrue()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:PublicKey"] = _pubKeyBase64
            })
            .Build();

        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        string payload = "1762958400:nonce-123:test-payload";

        byte[] dataBytes = Encoding.UTF8.GetBytes(payload);
        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        signer.BlockUpdate(dataBytes, 0, dataBytes.Length);
        string signatureBase64 = Convert.ToBase64String(signer.GenerateSignature());

        // Act
        bool result = verifier.Verify(payload, signatureBase64);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void Verify_TamperedPayload_ReturnsFalse()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = _pubKeyHex
            })
            .Build();

        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        string originalPayload = "1762958400:nonce-1:valid-data";
        string signature = SignPayload(originalPayload);

        string tamperedPayload = "1762958400:nonce-1:tampered-data";

        // Act
        bool result = verifier.Verify(tamperedPayload, signature);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Verify_ForgedSignature_ReturnsFalse()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = _pubKeyHex
            })
            .Build();

        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);
        string payload = "1762958400:nonce-1:valid-data";
        string validSig = SignPayload(payload);

        // Повреждаем один байт в подписи
        byte[] sigBytes = Convert.FromHexString(validSig);
        sigBytes[0] ^= 0xFF;
        string forgedSig = Convert.ToHexString(sigBytes);

        // Act
        bool result = verifier.Verify(payload, forgedSig);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Verify_InvalidSignatureLength_ReturnsFalse_WithoutThrowing()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:DcsPublicKey"] = _pubKeyHex
            })
            .Build();

        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);

        // Act & Assert
        Assert.False(verifier.Verify("payload", "tooshort"));
        Assert.False(verifier.Verify("payload", ""));
        Assert.False(verifier.Verify("payload", "   "));
        Assert.False(verifier.Verify("", "validsig"));
    }

    [Fact]
    public void Verify_MissingPublicKey_ReturnsFalse()
    {
        // Arrange
        var config = new ConfigurationBuilder().Build();
        var verifier = new Ed25519SignatureVerifier(config, NullLogger<Ed25519SignatureVerifier>.Instance);

        // Act
        bool result = verifier.Verify("payload", new string('a', 128));

        // Assert
        Assert.False(result);
    }
}
