using System.Text;
using DocumentControl.Application.Security;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DocumentControl.Infrastructure.Security;

/// <summary>
/// RFC 8032 Ed25519 signing service implementing <see cref="IEd25519Signer"/>.
/// Produces 64-byte Ed25519 digital signatures formatted as lowercase hex strings.
/// </summary>
public class Ed25519SignerService : IEd25519Signer
{
    private readonly IEd25519KeyProvider _keyProvider;

    public Ed25519SignerService(IEd25519KeyProvider keyProvider)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
    }

    /// <inheritdoc/>
    public string SignCanonicalPayload(string timestamp, string nonce, string bodyText)
    {
        if (string.IsNullOrEmpty(timestamp))
        {
            throw new ArgumentException("Timestamp must not be null or empty.", nameof(timestamp));
        }

        if (string.IsNullOrEmpty(nonce))
        {
            throw new ArgumentException("Nonce must not be null or empty.", nameof(nonce));
        }

        string canonicalPayload = $"{timestamp}:{nonce}:{bodyText ?? string.Empty}";
        byte[] payloadBytes = Encoding.UTF8.GetBytes(canonicalPayload);
        return Sign(payloadBytes);
    }

    /// <inheritdoc/>
    public string SignCanonicalPayloadV2(
        string httpMethod,
        string requestPath,
        string targetAuthority,
        string timestamp,
        string nonce,
        string? bodyText)
    {
        string canonicalPayload = BuildCanonicalPayloadV2(
            httpMethod,
            requestPath,
            targetAuthority,
            timestamp,
            nonce,
            bodyText);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(canonicalPayload);
        return Sign(payloadBytes);
    }

    /// <summary>
    /// Builds the canonical Ed25519 Sync v2 signing string.
    /// </summary>
    public static string BuildCanonicalPayloadV2(
        string httpMethod,
        string requestPath,
        string targetAuthority,
        string timestamp,
        string nonce,
        string? bodyText)
    {
        if (string.IsNullOrWhiteSpace(httpMethod))
            throw new ArgumentException("HTTP method must not be null or empty.", nameof(httpMethod));
        if (string.IsNullOrWhiteSpace(requestPath))
            throw new ArgumentException("Request path must not be null or empty.", nameof(requestPath));
        if (string.IsNullOrWhiteSpace(targetAuthority))
            throw new ArgumentException("Target authority must not be null or empty.", nameof(targetAuthority));
        if (string.IsNullOrEmpty(timestamp))
            throw new ArgumentException("Timestamp must not be null or empty.", nameof(timestamp));
        if (string.IsNullOrEmpty(nonce))
            throw new ArgumentException("Nonce must not be null or empty.", nameof(nonce));

        return $"v2:{httpMethod.Trim().ToUpperInvariant()}:{requestPath}:{targetAuthority.Trim().ToLowerInvariant()}:{timestamp}:{nonce}:{bodyText ?? string.Empty}";
    }

    /// <inheritdoc/>
    public string Sign(byte[] data)
    {
        if (data == null)
        {
            throw new ArgumentNullException(nameof(data));
        }

        byte[] privateKeySeed = _keyProvider.GetPrivateKeyBytes();
        var privateKeyParams = new Ed25519PrivateKeyParameters(privateKeySeed, 0);

        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, privateKeyParams);
        signer.BlockUpdate(data, 0, data.Length);

        byte[] signatureBytes = signer.GenerateSignature();
        return Convert.ToHexString(signatureBytes).ToLowerInvariant();
    }
}
