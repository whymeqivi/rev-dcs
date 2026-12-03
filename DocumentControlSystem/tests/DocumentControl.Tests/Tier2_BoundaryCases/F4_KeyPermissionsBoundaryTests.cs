using System.IO;
using System.Security;
using DocumentControl.Infrastructure.Security;
#if WINDOWS || NET8_0_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#endif

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F4_KeyPermissionsBoundaryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t2_f4_{Guid.NewGuid():N}.key");
        File.WriteAllText(path, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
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
    public void T2_F4_01_KeyPermissions_NonExistentFile_ThrowsFileNotFoundException()
    {
        string nonExistentPath = Path.Combine(Path.GetTempPath(), $"missing_perm_{Guid.NewGuid():N}.key");
        Assert.Throws<FileNotFoundException>(() => KeyPermissionValidator.Validate(nonExistentPath));
    }

    [Fact]
    public void T2_F4_02_WindowsAcl_DenyAclPresent_ThrowsSecurityException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Remove authorized rules and leave only a Deny rule
        var fileInfo = new FileInfo(tempFile);
        var fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        var currentUserSid = WindowsIdentity.GetCurrent().User!;
        fileSecurity.PurgeAccessRules(currentUserSid);
        fileSecurity.PurgeAccessRules(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));

        var guestSid = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            guestSid,
            FileSystemRights.Read,
            AccessControlType.Deny));
        fileInfo.SetAccessControl(fileSecurity);

        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.NotNull(ex);
    }

    [Fact]
    public void T2_F4_03_WindowsAcl_CurrentUserIsLocalAdmin_OnlyCurrentUserAndSystemAllowed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Add rule for Administrators group SID (S-1-5-32-544)
        var fileInfo = new FileInfo(tempFile);
        var fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            adminSid,
            FileSystemRights.Read,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(fileSecurity);

        // Key permissions must enforce strict user identity SID, not group SIDs
        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.Contains("unauthorized principal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T2_F4_04_LinuxPermissions_UserExecuteBitOnly_ThrowsSecurityException()
    {
        // 0700: UserRead | UserWrite | UserExecute
        var ex = Assert.Throws<SecurityException>(() =>
            KeyPermissionValidator.ValidateLinuxFileMode(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));

        Assert.Contains("insecure permissions", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T2_F4_05_LinuxPermissions_ReadOnlyUserMode_PassesValidation()
    {
        // 0400: UserRead only (read-only key file)
        KeyPermissionValidator.ValidateLinuxFileMode(UnixFileMode.UserRead);
    }
}
