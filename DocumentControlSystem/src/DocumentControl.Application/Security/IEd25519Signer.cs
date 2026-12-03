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
    /// Signs arbitrary byte array using Ed25519 and returns lowercase hex string (128 characters).
    /// </summary>
    /// <param name="data">Data bytes to sign.</param>
    /// <returns>Hex-encoded 64-byte signature string.</returns>
    string Sign(byte[] data);
}
