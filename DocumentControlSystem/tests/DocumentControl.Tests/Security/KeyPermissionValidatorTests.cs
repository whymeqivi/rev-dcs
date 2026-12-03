using System.IO;
using System.Security;
using DocumentControl.Infrastructure.Security;
#if WINDOWS || NET8_0_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#endif

namespace DocumentControl.Tests.Security;

public class KeyPermissionValidatorTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_test_perm_{Guid.NewGuid():N}.key");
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
    public void Validate_Throws_WhenPathIsNullEmptyOrWhiteSpace()
    {
        Assert.Throws<ArgumentException>(() => KeyPermissionValidator.Validate(null!));
        Assert.Throws<ArgumentException>(() => KeyPermissionValidator.Validate(""));
        Assert.Throws<ArgumentException>(() => KeyPermissionValidator.Validate("   "));
    }

    [Fact]
    public void Validate_Throws_WhenFileDoesNotExist()
    {
        string nonExistent = Path.Combine(Path.GetTempPath(), $"non_existent_{Guid.NewGuid():N}.key");
        Assert.Throws<FileNotFoundException>(() => KeyPermissionValidator.Validate(nonExistent));
    }

    [Fact]
    public void Windows_UnsecuredFile_ThrowsSecurityException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Default temp file inherits permissions from %TEMP% directory -> inheritance NOT blocked
        string tempFile = CreateTempFile();

        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.Contains("inheritance", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Windows_SetSecureFilePermissions_PassesValidation()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();

        // Apply secure permissions (inheritance blocked, only SYSTEM and current user)
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Validation must pass without throwing
        KeyPermissionValidator.Validate(tempFile);
    }

    [Fact]
    public void Windows_FileWithUnauthorizedPrincipal_ThrowsSecurityException()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempFile = CreateTempFile();
        KeyPermissionValidator.SetSecureFilePermissions(tempFile);

        // Verify it currently passes
        KeyPermissionValidator.Validate(tempFile);

        // Add unauthorized principal: "Everyone" (S-1-1-0)
        var fileInfo = new FileInfo(tempFile);
        var fileSecurity = fileInfo.GetAccessControl(AccessControlSections.Access);
        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            everyoneSid,
            FileSystemRights.Read,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(fileSecurity);

        // Validation must now fail with SecurityException
        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.Validate(tempFile));
        Assert.Contains("unauthorized principal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LinuxFileMode_Chmod600_Passes()
    {
        // 0600 = UserRead | UserWrite
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        KeyPermissionValidator.ValidateLinuxFileMode(mode);
    }

    [Fact]
    public void LinuxFileMode_Chmod400_Passes()
    {
        // 0400 = UserRead
        var mode = UnixFileMode.UserRead;
        KeyPermissionValidator.ValidateLinuxFileMode(mode);
    }

    [Fact]
    public void LinuxFileMode_NoUserRead_ThrowsSecurityException()
    {
        var mode = UnixFileMode.None;
        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.ValidateLinuxFileMode(mode));
        Assert.Contains("not readable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.GroupWrite)]
    [InlineData(UnixFileMode.GroupExecute)]
    [InlineData(UnixFileMode.OtherRead)]
    [InlineData(UnixFileMode.OtherWrite)]
    [InlineData(UnixFileMode.OtherExecute)]
    [InlineData(UnixFileMode.UserExecute)]
    [InlineData(UnixFileMode.SetUser)]
    [InlineData(UnixFileMode.SetGroup)]
    [InlineData(UnixFileMode.StickyBit)]
    public void LinuxFileMode_InsecureBits_ThrowSecurityException(UnixFileMode insecureBit)
    {
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | insecureBit;
        var ex = Assert.Throws<SecurityException>(() => KeyPermissionValidator.ValidateLinuxFileMode(mode));
        Assert.Contains("insecure permissions", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KeyProvider_FailsSecurely_WhenPermissionsAreInsecure()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Create an un-secured file (with default inherited permissions)
        string insecureKeyPath = CreateTempFile();

        // Attempting to load this key must throw SecurityException
        Assert.Throws<SecurityException>(() => new Ed25519KeyProvider(insecureKeyPath));
    }
}
