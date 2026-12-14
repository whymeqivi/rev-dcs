namespace DocumentControl.Application.Security;

/// <summary>
/// Signs synchronization payloads and arbitrary data using the Ed25519 private key.
/// </summary>
public interface IEd25519Signer
{
    /// <summary>
    /// Signs canonical payload "{timestamp}:{nonce}:{bodyText}" using Ed25519 and returns lowercase hex string (128 characters).
    /// </summary>
    /// <param name="timestamp">Unix timestamp seconds or string.</param>
    /// <param name="nonce">Unique random string (16-64 chars).</param>
    /// <param name="bodyText">Raw JSON body or payload content.</param>
    /// <returns>Hex-encoded 64-byte signature string (128 lowercase hex chars).</returns>
    string SignCanonicalPayload(string timestamp, string nonce, string bodyText);

    /// <summary>
    /// Signs canonical Sync v2 payload "v2:{METHOD}:{path}:{authority}:{timestamp}:{nonce}:{bodyText}" using Ed25519.
    /// </summary>
    /// <param name="httpMethod">HTTP method (e.g. POST, GET).</param>
    /// <param name="requestPath">Exact request path (e.g. /api/v1/sync-...).</param>
    /// <param name="targetAuthority">Normalized target authority (host[:port], lowercase, without default port).</param>
    /// <param name="timestamp">Unix timestamp seconds string.</param>
    /// <param name="nonce">Unique random string (16-64 chars).</param>
    /// <param name="bodyText">Raw JSON body or empty string.</param>
    /// <returns>Hex-encoded 64-byte signature string (128 lowercase hex chars).</returns>
    string SignCanonicalPayloadV2(
        string httpMethod,
        string requestPath,
        string targetAuthority,
        string timestamp,
        string nonce,
        string? bodyText);

    /// <summary>
    /// Signs arbitrary byte array using Ed25519 and returns lowercase hex string (128 characters).
    /// </summary>
    /// <param name="data">Data bytes to sign.</param>
    /// <returns>Hex-encoded 64-byte signature string.</returns>
    string Sign(byte[] data);
}
