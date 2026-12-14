using System.IO;
using System.Runtime.InteropServices;
using System.Security;
#if WINDOWS || NET8_0_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#endif

namespace DocumentControl.Infrastructure.Security;

/// <summary>
/// Validates and enforces OS-level file permissions on Ed25519 private key files.
/// - Linux: chmod 600 (only user read/write, no group/other/execute).
/// - Windows: NTFS ACL with inheritance blocked, granting access strictly to SYSTEM and current user.
/// </summary>
public class KeyPermissionValidator
{
    private const UnixFileMode ForbiddenLinuxBits =
        UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute |
        UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;

    /// <summary>
    /// Validates file permissions for the specified key file path.
    /// Throws <see cref="SecurityException"/> if permissions are insecure.
    /// </summary>
    public void ValidatePermissions(string keyFilePath)
    {
        Validate(keyFilePath);
    }

    /// <summary>
    /// Static validation entry point.
    /// </summary>
    public static void Validate(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
        {
            throw new ArgumentException("Key file path must not be null or empty.", nameof(keyFilePath));
        }

        if (!File.Exists(keyFilePath))
        {
            throw new FileNotFoundException($"Ed25519 key file not found: {keyFilePath}", keyFilePath);
        }

        if (OperatingSystem.IsWindows())
        {
            ValidateWindowsPermissions(keyFilePath);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            ValidateLinuxPermissions(keyFilePath);
        }
    }

    /// <summary>
    /// Validates Windows NTFS ACL permissions on the key file.
    /// Ensures inheritance is blocked and explicit rules allow ONLY SYSTEM and the current user identity.
    /// </summary>
    public static void ValidateWindowsPermissions(string keyFilePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fileInfo = new FileInfo(keyFilePath);
        FileSecurity fileSecurity;
        try
        {
            fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        }
        catch (Exception ex)
        {
            throw new SecurityException($"Failed to read NTFS ACL for key file '{keyFilePath}': {ex.Message}", ex);
        }

        // 1. Ensure inheritance is blocked (protected rules)
        if (!fileSecurity.AreAccessRulesProtected)
        {
            throw new SecurityException(
                $"Key file '{keyFilePath}' has insecure NTFS ACLs: inheritance is not blocked. " +
                "File permissions must be explicitly protected and not inherited from parent directories.");
        }

        // 2. Retrieve explicit rules
        var rules = fileSecurity.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier));

        if (rules.Count == 0)
        {
            throw new SecurityException(
                $"Key file '{keyFilePath}' has no explicit access control rules configured.");
        }

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var currentUserSid = WindowsIdentity.GetCurrent().User;

        bool hasAuthorizedPrincipal = false;

        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow)
            {
                if (rule.IdentityReference is SecurityIdentifier sid)
                {
                    bool isSystem = sid.Equals(systemSid);
                    bool isCurrentUser = currentUserSid != null && sid.Equals(currentUserSid);

                    if (!isSystem && !isCurrentUser)
                    {
                        throw new SecurityException(
                            $"Key file '{keyFilePath}' has insecure NTFS ACL allowing unauthorized principal '{sid.Value}'. " +
                            "Only SYSTEM and the current service account are permitted.");
                    }

                    if (isSystem || isCurrentUser)
                    {
                        hasAuthorizedPrincipal = true;
                    }
                }
                else
                {
                    // Fallback attempt to translate identity to SID
                    try
                    {
                        var translatedSid = (SecurityIdentifier)rule.IdentityReference.Translate(typeof(SecurityIdentifier));
                        bool isSystem = translatedSid.Equals(systemSid);
                        bool isCurrentUser = currentUserSid != null && translatedSid.Equals(currentUserSid);

                        if (!isSystem && !isCurrentUser)
                        {
                            throw new SecurityException(
                                $"Key file '{keyFilePath}' has insecure NTFS ACL allowing unauthorized principal '{translatedSid.Value}'. " +
                                "Only SYSTEM and the current service account are permitted.");
                        }

                        if (isSystem || isCurrentUser)
                        {
                            hasAuthorizedPrincipal = true;
                        }
                    }
                    catch (Exception ex) when (ex is not SecurityException)
                    {
                        throw new SecurityException(
                            $"Key file '{keyFilePath}' contains an unrecognizable access rule: {rule.IdentityReference.Value}", ex);
                    }
                }
            }
        }

        if (!hasAuthorizedPrincipal)
        {
            throw new SecurityException(
                $"Key file '{keyFilePath}' does not grant access to SYSTEM or the current service account.");
        }
    }

    /// <summary>
    /// Validates Linux/macOS file mode on the key file.
    /// </summary>
    public static void ValidateLinuxPermissions(string keyFilePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mode = File.GetUnixFileMode(keyFilePath);
        ValidateLinuxFileMode(mode, keyFilePath);
    }

    /// <summary>
    /// Validates that a UnixFileMode does not exceed chmod 600 (only user read/write allowed).
    /// Group, Other, and UserExecute bits must be unset.
    /// </summary>
    public static void ValidateLinuxFileMode(UnixFileMode mode, string? keyFilePath = null)
    {
        // Must have user read permission
        if ((mode & UnixFileMode.UserRead) == 0)
        {
            throw new SecurityException(
                $"Key file '{keyFilePath ?? "unknown"}' is not readable by owner ({mode}).");
        }

        // Group, other, or execute bits are strictly forbidden
        if ((mode & ForbiddenLinuxBits) != 0)
        {
            throw new SecurityException(
                $"Key file '{keyFilePath ?? "unknown"}' has insecure permissions ({mode}). " +
                "Permissions must not exceed chmod 600 (group, other, and user-execute bits must be unset).");
        }
    }

    /// <summary>
    /// Applies secure file permissions to the specified key file:
    /// - On Windows: blocks inheritance and grants FullControl exclusively to SYSTEM and current user.
    /// - On Linux/macOS: sets file mode to chmod 600 (UserRead | UserWrite).
    /// </summary>
    public static void SetSecureFilePermissions(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
        {
            throw new ArgumentException("Key file path must not be null or empty.", nameof(keyFilePath));
        }

        if (!File.Exists(keyFilePath))
        {
            throw new FileNotFoundException($"Cannot set permissions. File not found: {keyFilePath}", keyFilePath);
        }

        if (OperatingSystem.IsWindows())
        {
            var fileInfo = new FileInfo(keyFilePath);
            var fileSecurity = BuildStrictWindowsFileSecurity();
            fileInfo.SetAccessControl(fileSecurity);
        }
        else if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>
    /// Гарантирует существование каталога с закрытыми правами доступа (0700 на Linux, защищённый NTFS ACL на Windows),
    /// создавая его атомарно с нужными правами.
    /// </summary>
    public static void EnsureSecureDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Directory path must not be null or empty.", nameof(directoryPath));

        if (OperatingSystem.IsWindows())
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            var dirSecurity = BuildStrictWindowsDirectorySecurity();
            if (!dirInfo.Exists)
            {
                FileSystemAclExtensions.Create(dirInfo, dirSecurity);
            }
            else
            {
                dirInfo.SetAccessControl(dirSecurity);
            }
        }
        else
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath, dirMode);
            }
            File.SetUnixFileMode(directoryPath, dirMode);
        }
    }

    /// <summary>
    /// Атомарно создаёт и открывает файл для записи сразу с закрытыми правами доступа (без окна TOCTOU),
    /// до записи каких-либо секретных байтов.
    /// </summary>
    public static FileStream CreateSecureFileStream(string filePath, FileMode mode = FileMode.CreateNew)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path must not be null or empty.", nameof(filePath));

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            EnsureSecureDirectory(directory);
        }

        if (mode == FileMode.Create && File.Exists(filePath))
        {
            File.Delete(filePath);
            mode = FileMode.CreateNew;
        }
        else if (mode == FileMode.Create)
        {
            mode = FileMode.CreateNew;
        }

        if (OperatingSystem.IsWindows())
        {
            var fileInfo = new FileInfo(filePath);
            var fileSecurity = BuildStrictWindowsFileSecurity();
            return FileSystemAclExtensions.Create(
                fileInfo,
                mode,
                FileSystemRights.FullControl,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None,
                fileSecurity);
        }

        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        return new FileStream(filePath, options);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileSecurity BuildStrictWindowsFileSecurity()
    {
        var fileSecurity = new FileSecurity();
        fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser != null)
        {
            fileSecurity.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        return fileSecurity;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static DirectorySecurity BuildStrictWindowsDirectorySecurity()
    {
        var dirSecurity = new DirectorySecurity();
        dirSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser != null)
        {
            dirSecurity.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        dirSecurity.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        return dirSecurity;
    }
}
