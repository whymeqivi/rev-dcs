using System.IO;
using System.Security.Cryptography;
using System.Text;
using DocumentControl.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;

namespace DocumentControl.Infrastructure.Security;

/// <summary>
/// Provides access to the Ed25519 private key seed and derived public key.
/// Automatically generates a secure key file if none exists and validates OS file permissions.
/// </summary>
public class Ed25519KeyProvider : IEd25519KeyProvider
{
    private const int KeySeedLength = 32;
    private const string DefaultRelativeKeyPath = "data/keys/dcs_master.key";

    private readonly byte[] _privateKeyBytes;
    private readonly byte[] _publicKeyBytes;
    private readonly string _keyFilePath;
    private readonly ILogger<Ed25519KeyProvider>? _logger;

    public Ed25519KeyProvider(
        IConfiguration configuration,
        KeyPermissionValidator? permissionValidator = null,
        ILogger<Ed25519KeyProvider>? logger = null)
    {
        _logger = logger;

        string? configuredPath = configuration["Security:Ed25519:PrivateKeyPath"]
            ?? configuration["Sync:PrivateKeyPath"]
            ?? configuration["Security:PrivateKeyPath"]
            ?? DefaultRelativeKeyPath;

        _keyFilePath = ResolvePath(configuredPath);
        (_privateKeyBytes, _publicKeyBytes) = LoadOrGenerateKey(_keyFilePath, permissionValidator);
    }

    public Ed25519KeyProvider(
        string keyFilePath,
        KeyPermissionValidator? permissionValidator = null,
        ILogger<Ed25519KeyProvider>? logger = null)
    {
        _logger = logger;
        _keyFilePath = ResolvePath(keyFilePath);
        (_privateKeyBytes, _publicKeyBytes) = LoadOrGenerateKey(_keyFilePath, permissionValidator);
    }

    /// <inheritdoc/>
    public byte[] GetPrivateKeyBytes() => (byte[])_privateKeyBytes.Clone();

    /// <inheritdoc/>
    public byte[] GetPublicKeyBytes() => (byte[])_publicKeyBytes.Clone();

    /// <inheritdoc/>
    public string GetKeyFilePath() => _keyFilePath;

    private (byte[] privateKey, byte[] publicKey) LoadOrGenerateKey(
        string path,
        KeyPermissionValidator? permissionValidator)
    {
        if (!File.Exists(path))
        {
            _logger?.LogInformation("Ed25519 key file not found. Generating a new secure key...");
            GenerateAndSaveKey(path);
        }

        // Validate permissions on every load
        if (permissionValidator != null)
        {
            permissionValidator.ValidatePermissions(path);
        }
        else
        {
            KeyPermissionValidator.Validate(path);
        }

        byte[] seed = ReadKeySeed(path);

        var privParams = new Ed25519PrivateKeyParameters(seed, 0);
        var pubParams = privParams.GeneratePublicKey();
        byte[] pubBytes = pubParams.GetEncoded();

        _logger?.LogInformation("Ed25519 master key successfully initialized and validated.");

        return (seed, pubBytes);
    }

    private void GenerateAndSaveKey(string path)
    {
        byte[] seed = new byte[KeySeedLength];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(seed);
        }

        // Write 64-character lowercase hex string without BOM using atomic OS permissions (no TOCTOU window)
        string hex = Convert.ToHexString(seed).ToLowerInvariant();
        byte[] hexBytes = Encoding.UTF8.GetBytes(hex);
        try
        {
            using var fs = KeyPermissionValidator.CreateSecureFileStream(path, FileMode.CreateNew);
            fs.Write(hexBytes, 0, hexBytes.Length);
            fs.Flush(flushToDisk: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(hexBytes);
        }

        _logger?.LogInformation("New Ed25519 master key generated with strict OS permissions.");
    }

    private static byte[] ReadKeySeed(string path)
    {
        byte[] fileBytes = File.ReadAllBytes(path);

        // 1. Raw 32-byte binary format
        if (fileBytes.Length == KeySeedLength)
        {
            return fileBytes;
        }

        // 2. Text formats: 64-char Hex or 44-char Base64 (strip potential UTF-8 BOM and whitespace)
        string text = Encoding.UTF8.GetString(fileBytes).Trim('\uFEFF', ' ', '\r', '\n', '\t');

        if (text.Length == 64)
        {
            try
            {
                byte[] decoded = Convert.FromHexString(text);
                if (decoded.Length == KeySeedLength)
                {
                    return decoded;
                }
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"Invalid hex format in Ed25519 key file: {path}", ex);
            }
        }
        else if (text.Length == 44)
        {
            try
            {
                byte[] decoded = Convert.FromBase64String(text);
                if (decoded.Length == KeySeedLength)
                {
                    return decoded;
                }
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"Invalid Base64 format in Ed25519 key file: {path}", ex);
            }
        }

        throw new InvalidOperationException(
            $"Invalid Ed25519 key file format or length ({fileBytes.Length} bytes) at '{path}'. " +
            "Expected 32-byte raw binary, 64-character hex string, or 44-character Base64 string.");
    }

    private static string ResolvePath(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const string linuxCentralPath = "/var/lib/doccontrol/keys/dcs_master.key";
            if (File.Exists(linuxCentralPath))
            {
                return linuxCentralPath;
            }

            // If a Windows path (e.g. C:\...) was copied in config, normalize it for Linux
            if (path.StartsWith("C:", StringComparison.OrdinalIgnoreCase) || path.Contains('\\'))
            {
                path = "data/keys/dcs_master.key";
            }
        }

        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        string sharedRoot = DocumentControl.Application.Common.AppPathResolver.GetSharedBaseRoot();
        string sharedCandidate = Path.GetFullPath(Path.Combine(sharedRoot, path));
        if (File.Exists(sharedCandidate))
        {
            return sharedCandidate;
        }

        // On Windows with central data directory, check standard central key path
        if (OperatingSystem.IsWindows())
        {
            const string systemCentralPath = @"C:\DocControl\Data\keys\dcs_master.key";
            if (File.Exists(systemCentralPath))
            {
                return systemCentralPath;
            }
        }

        return sharedCandidate;
    }
}
