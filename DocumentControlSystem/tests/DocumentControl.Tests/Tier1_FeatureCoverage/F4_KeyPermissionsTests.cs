using System.IO;
using System.Security;
using DocumentControl.Infrastructure.Security;
#if WINDOWS || NET8_0_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#endif

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F4_KeyPermissionsTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_f4_perm_{Guid.NewGuid():N}.key");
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
    public void T1_F4_01_WindowsAcl_LockedDownKey_PassesValidation()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Should pass validation without throwing
        KeyPermissionValidator.Validate(tempFile);
    }

    [Fact]
    public void T1_F4_02_WindowsAcl_InheritedPermissions_ThrowsSecurityException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();

        // Fresh file inherits from TEMP directory -> inheritance not blocked
        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.Contains("inheritance", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T1_F4_03_WindowsAcl_ExtraUserPermission_ThrowsSecurityException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Add unauthorized principal: Everyone
        var fileInfo = new FileInfo(tempFile);
        var fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            everyoneSid,
            FileSystemRights.Read,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(fileSecurity);

        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.Contains("unauthorized principal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T1_F4_04_LinuxPermissions_Chmod600_PassesValidation()
    {
        // Test chmod 0600 (UserRead | UserWrite) and 0400 (UserRead)
        KeyPermissionValidator.ValidateLinuxFileMode(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        KeyPermissionValidator.ValidateLinuxFileMode(UnixFileMode.UserRead);
    }

    [Fact]
    public void T1_F4_05_LinuxPermissions_GroupOrOtherReadable_ThrowsSecurityException()
    {
        // 0640: GroupRead
        Assert.Throws<SecurityException>(() =>
            KeyPermissionValidator.ValidateLinuxFileMode(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead));

        // 0604: OtherRead
        Assert.Throws<SecurityException>(() =>
            KeyPermissionValidator.ValidateLinuxFileMode(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead));

        // 0644: GroupRead | OtherRead
        Assert.Throws<SecurityException>(() =>
            KeyPermissionValidator.ValidateLinuxFileMode(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead));

        // 0777: Full permissions
        Assert.Throws<SecurityException>(() =>
            KeyPermissionValidator.ValidateLinuxFileMode(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
    }
}
