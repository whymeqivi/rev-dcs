namespace DocumentControl.Application.Security;

/// <summary>
/// Provides access to the Ed25519 private key seed, derived public key, and key file path.
/// </summary>
public interface IEd25519KeyProvider
{
    /// <summary>
    /// Gets the raw 32-byte Ed25519 private key seed.
    /// </summary>
    byte[] GetPrivateKeyBytes();

    /// <summary>
    /// Gets the derived 32-byte Ed25519 public key.
    /// </summary>
    byte[] GetPublicKeyBytes();

    /// <summary>
    /// Gets the absolute or resolved file path of the private key.
    /// </summary>
    string GetKeyFilePath();
}
