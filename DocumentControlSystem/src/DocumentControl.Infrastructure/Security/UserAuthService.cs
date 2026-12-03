namespace DocumentControl.Infrastructure.Security;

using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Domain.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Реализация сервиса аутентификации и управления пользователями (RBAC) на базе SQLite (ADO.NET).
///
/// ПАСПОРТ БЕЗОПАСНОСТИ:
/// - Хэширование паролей: PBKDF2-HMAC-SHA256 (100 000 итераций, 16 байт криптостойкой соли, 32 байта ключа).
/// - Формат хранения: "100000.&lt;saltBase64&gt;.&lt;hashBase64&gt;".
/// - Сравнение хэшей: CryptographicOperations.FixedTimeEquals (защита от Timing Attacks).
/// - Защита от полной блокировки управления (Lockout Prevention): запрещено блокировать или понижать
///   в правах последнего активного Администратора системы.
/// </summary>
public sealed class UserAuthService : IUserAuthService
{
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;
    private const int MaxFailedLoginAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);

    private static readonly Regex UsernameRegex = new(@"^[a-zA-Z0-9_.\-]{3,50}$", RegexOptions.Compiled);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, DateTime LockedUntilUtc)> FailedLoginTracker = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _connectionString;
    private readonly ILogger<UserAuthService> _logger;

    public UserAuthService(
        IConfiguration configuration,
        ILogger<UserAuthService> logger)
    {
        _logger = logger;
        string dbPath = ResolveDatabasePath(configuration);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    /// <summary>
    /// Вычисляет криптостойкий хэш пароля в формате "100000.&lt;saltBase64&gt;.&lt;hashBase64&gt;".
    /// </summary>
    public static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Пароль не может быть пустым.", nameof(password));

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            HashSizeBytes);

        return $"{Pbkdf2Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Проверяет соответствие пароля сохранённому хэшу PBKDF2-HMAC-SHA256 за константное время.
    /// </summary>
    public static bool VerifyPassword(string password, string storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        string[] parts = storedHash.Split('.');
        if (parts.Length != 3)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int iterations) ||
            iterations < 10_000 || iterations > 5_000_000)
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(parts[1]);
            byte[] expectedHash = Convert.FromBase64String(parts[2]);
            if (salt.Length < 8 || expectedHash.Length < 16)
                return false;

            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedHash.Length);

            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task EnsureSeededAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string createTableSql = """
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                Role INTEGER NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL
            );
            """;

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.CommandText = createTableSql;
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM Users;";
        long count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        if (count > 0)
            return;

        // Автоматический сидинг первичного аккаунта Администратора ЦУ при первом запуске
        var defaultUsers = new (string Username, string DisplayName, string Password, SystemRole Role)[]
        {
            ("admin", "Администратор ЦУ", "Admin123!", SystemRole.Administrator)
        };

        string nowIso = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        foreach (var u in defaultUsers)
        {
            await using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = """
                INSERT OR IGNORE INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt)
                VALUES (@Username, @DisplayName, @PasswordHash, @Role, 1, @CreatedAt);
                """;
            insertCmd.Parameters.AddWithValue("@Username", u.Username);
            insertCmd.Parameters.AddWithValue("@DisplayName", u.DisplayName);
            insertCmd.Parameters.AddWithValue("@PasswordHash", HashPassword(u.Password));
            insertCmd.Parameters.AddWithValue("@Role", (int)u.Role);
            insertCmd.Parameters.AddWithValue("@CreatedAt", nowIso);
            await insertCmd.ExecuteNonQueryAsync(ct);
        }

        _logger.LogInformation("Seeded default RBAC administrator account (admin) into Users table.");
    }

    /// <inheritdoc/>
    public async Task<Result<AppUser>> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return Result<AppUser>.Failure("Укажите логин и пароль.");

        string cleanUserKey = username.Trim();
        if (FailedLoginTracker.TryGetValue(cleanUserKey, out var lockInfo))
        {
            if (DateTime.UtcNow < lockInfo.LockedUntilUtc)
            {
                int remainingSec = Math.Max(1, (int)Math.Ceiling((lockInfo.LockedUntilUtc - DateTime.UtcNow).TotalSeconds));
                _logger.LogWarning("Authentication blocked by brute-force protection for username '{Username}' ({RemainingSec}s left).", cleanUserKey, remainingSec);
                return Result<AppUser>.Failure($"Слишком много неудачных попыток входа. Повторите попытку через {remainingSec} сек.");
            }
        }

        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt
            FROM Users
            WHERE Username = @Username COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@Username", cleanUserKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            RegisterFailedLoginAttempt(cleanUserKey);
            _logger.LogWarning("Authentication failed: unknown username '{Username}'.", username);
            return Result<AppUser>.Failure("Неверный логин или пароль.");
        }

        int id = reader.GetInt32(0);
        string dbUsername = reader.GetString(1);
        string displayName = reader.GetString(2);
        string passwordHash = reader.GetString(3);
        var role = (SystemRole)reader.GetInt32(4);
        bool isActive = reader.GetInt32(5) != 0;
        DateTime createdAt = ParseUtcDate(reader.GetString(6));
        DateTime? lastLoginAt = reader.IsDBNull(7) ? null : ParseUtcDate(reader.GetString(7));

        await reader.CloseAsync();

        if (!VerifyPassword(password, passwordHash))
        {
            RegisterFailedLoginAttempt(cleanUserKey);
            _logger.LogWarning("Authentication failed: invalid password for user '{Username}'.", dbUsername);
            return Result<AppUser>.Failure("Неверный логин или пароль.");
        }

        FailedLoginTracker.TryRemove(cleanUserKey, out _);

        if (!isActive)
        {
            _logger.LogWarning("Authentication rejected: user '{Username}' is deactivated.", dbUsername);
            return Result<AppUser>.Failure("Учётная запись заблокирована администратором.");
        }

        DateTime loginNow = DateTime.UtcNow;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.CommandText = "UPDATE Users SET LastLoginAt = @Now WHERE Id = @Id;";
            updateCmd.Parameters.AddWithValue("@Now", loginNow.ToString("O", CultureInfo.InvariantCulture));
            updateCmd.Parameters.AddWithValue("@Id", id);
            await updateCmd.ExecuteNonQueryAsync(ct);
        }

        var appUser = new AppUser(id, dbUsername, displayName, role, isActive, createdAt, loginNow);
        _logger.LogInformation("User '{Username}' ({Role}) authenticated successfully.", dbUsername, appUser.RoleClaimName);
        return Result<AppUser>.Success(appUser);
    }

    /// <inheritdoc/>
    public async Task<AppUser?> GetUserByIdAsync(int userId, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt
            FROM Users
            WHERE Id = @Id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@Id", userId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return MapUser(reader);
    }

    /// <inheritdoc/>
    public async Task<AppUser?> GetUserByUsernameAsync(string username, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt
            FROM Users
            WHERE Username = @Username COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@Username", username.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return MapUser(reader);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AppUser>> GetAllUsersAsync(CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt
            FROM Users
            ORDER BY Role DESC, Username ASC;
            """;

        var list = new List<AppUser>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(MapUser(reader));
        }

        return list;
    }

    /// <inheritdoc/>
    public async Task<Result<AppUser>> CreateUserAsync(
        string username,
        string displayName,
        string password,
        SystemRole role,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            return Result<AppUser>.Failure("Логин пользователя не может быть пустым.");

        string cleanUsername = username.Trim();
        if (!UsernameRegex.IsMatch(cleanUsername))
        {
            return Result<AppUser>.Failure(
                "Логин должен содержать от 3 до 50 символов (латинские буквы, цифры, точка, дефис или подчёркивание).");
        }

        if (string.IsNullOrWhiteSpace(displayName))
            return Result<AppUser>.Failure("Отображаемое имя пользователя не может быть пустым.");

        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
            return Result<AppUser>.Failure("Пароль должен содержать не менее 6 символов.");

        if (!Enum.IsDefined(typeof(SystemRole), role))
            return Result<AppUser>.Failure("Указана недопустимая системная роль.");

        await EnsureSeededAsync(ct);

        var existing = await GetUserByUsernameAsync(cleanUsername, ct);
        if (existing is not null)
            return Result<AppUser>.Failure($"Пользователь с логином «{cleanUsername}» уже существует.");

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        DateTime nowUtc = DateTime.UtcNow;
        string cleanDisplay = displayName.Trim();
        if (cleanDisplay.Length > 100)
            cleanDisplay = cleanDisplay[..100];

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt)
            VALUES (@Username, @DisplayName, @PasswordHash, @Role, 1, @CreatedAt);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@Username", cleanUsername);
        cmd.Parameters.AddWithValue("@DisplayName", cleanDisplay);
        cmd.Parameters.AddWithValue("@PasswordHash", HashPassword(password));
        cmd.Parameters.AddWithValue("@Role", (int)role);
        cmd.Parameters.AddWithValue("@CreatedAt", nowUtc.ToString("O", CultureInfo.InvariantCulture));

        int newId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        var created = new AppUser(newId, cleanUsername, cleanDisplay, role, true, nowUtc, null);

        _logger.LogInformation("Created new user '{Username}' (Id={Id}, Role={Role}).", cleanUsername, newId, role);
        return Result<AppUser>.Success(created);
    }

    /// <inheritdoc/>
    public async Task<int?> GetPrimaryAdminIdAsync(CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id
            FROM Users
            WHERE Role = @AdminRole
            ORDER BY Id ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@AdminRole", (int)SystemRole.Administrator);

        object? scalar = await cmd.ExecuteScalarAsync(ct);
        if (scalar is null || scalar is DBNull)
            return null;

        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc/>
    public async Task<Result> VerifyPrimaryAdminPasswordAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password))
            return Result.Failure("Укажите пароль Владельца системы.");

        string trackerKey = $"__owner_verify__:{_connectionString}";
        if (FailedLoginTracker.TryGetValue(trackerKey, out var lockInfo) && DateTime.UtcNow < lockInfo.LockedUntilUtc)
        {
            int remainingSec = Math.Max(1, (int)Math.Ceiling((lockInfo.LockedUntilUtc - DateTime.UtcNow).TotalSeconds));
            _logger.LogWarning("Primary administrator password verification blocked by brute-force protection ({RemainingSec}s left).", remainingSec);
            return Result.Failure($"Слишком много неверных попыток ввода пароля Владельца. Повторите через {remainingSec} сек.");
        }

        await EnsureSeededAsync(ct);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, PasswordHash, IsActive
            FROM Users
            WHERE Role = @AdminRole
            ORDER BY Id ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@AdminRole", (int)SystemRole.Administrator);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Result.Failure("Владелец (главный администратор) системы не найден.");

        string passwordHash = reader.GetString(1);
        bool isActive = reader.GetInt32(2) != 0;

        if (!isActive)
            return Result.Failure("Учётная запись Владельца системы заблокирована.");

        if (!VerifyPassword(password, passwordHash))
        {
            RegisterFailedLoginAttempt(trackerKey);
            _logger.LogWarning("Primary administrator password verification failed.");
            return Result.Failure("Неверный пароль Владельца системы.");
        }

        FailedLoginTracker.TryRemove(trackerKey, out _);
        return Result.Success();
    }

    /// <inheritdoc/>
    public Task<Result> ChangeUserRoleAsync(int userId, SystemRole newRole, CancellationToken ct = default)
        => ChangeUserRoleAsync(userId, newRole, actingUserId: null, ct);

    /// <inheritdoc/>
    public async Task<Result> ChangeUserRoleAsync(int userId, SystemRole newRole, int? actingUserId, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(typeof(SystemRole), newRole))
            return Result.Failure("Указана недопустимая роль.");

        var user = await GetUserByIdAsync(userId, ct);
        if (user is null)
            return Result.Failure("Пользователь не найден.");

        if (user.Role == newRole)
            return Result.Success();

        // Защита Владельца (главного администратора) от понижения роли (кем угодно, включая его самого)
        int? primaryAdminId = await GetPrimaryAdminIdAsync(ct);
        if (primaryAdminId.HasValue && userId == primaryAdminId.Value && newRole != SystemRole.Administrator)
        {
            _logger.LogWarning("Blocked attempt by actingUserId={ActingUserId} to demote Primary Administrator (Id={UserId}).", actingUserId, userId);
            return Result.Failure("Невозможно понизить роль Владельца (главного администратора) системы.");
        }

        // Защита от понижения роли последнего активного Администратора
        if (user.Role == SystemRole.Administrator && user.IsActive && newRole != SystemRole.Administrator)
        {
            int activeAdmins = await CountActiveAdministratorsAsync(ct);
            if (activeAdmins <= 1)
            {
                return Result.Failure(
                    "Невозможно понизить роль последнего активного Администратора системы. Сначала назначьте другого Администратора.");
            }
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET Role = @Role WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Role", (int)newRole);
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation("Changed role of user '{Username}' (Id={Id}) from {OldRole} to {NewRole} by actingUserId={ActingUserId}.",
            user.Username, userId, user.Role, newRole, actingUserId);

        return Result.Success();
    }

    /// <inheritdoc/>
    public Task<Result> ResetPasswordAsync(int userId, string newPassword, CancellationToken ct = default)
        => ResetPasswordAsync(userId, newPassword, actingUserId: null, ct);

    /// <inheritdoc/>
    public async Task<Result> ResetPasswordAsync(int userId, string newPassword, int? actingUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            return Result.Failure("Новый пароль должен содержать не менее 6 символов.");

        var user = await GetUserByIdAsync(userId, ct);
        if (user is null)
            return Result.Failure("Пользователь не найден.");

        // Сброс пароля Владельца доступен только самому Владельцу
        int? primaryAdminId = await GetPrimaryAdminIdAsync(ct);
        if (primaryAdminId.HasValue && userId == primaryAdminId.Value && actingUserId != primaryAdminId.Value)
        {
            _logger.LogWarning("Blocked attempt by actingUserId={ActingUserId} to reset Primary Administrator password (Id={UserId}).", actingUserId, userId);
            return Result.Failure("Сброс пароля Владельца (главного администратора) доступен только самому Владельцу.");
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET PasswordHash = @Hash WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Hash", HashPassword(newPassword));
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation("Password reset completed for user '{Username}' (Id={Id}) by actingUserId={ActingUserId}.",
            user.Username, userId, actingUserId);
        return Result.Success();
    }

    /// <inheritdoc/>
    public Task<Result> SetUserActiveAsync(int userId, bool isActive, CancellationToken ct = default)
        => SetUserActiveAsync(userId, isActive, actingUserId: null, ct);

    /// <inheritdoc/>
    public async Task<Result> SetUserActiveAsync(int userId, bool isActive, int? actingUserId, CancellationToken ct = default)
    {
        var user = await GetUserByIdAsync(userId, ct);
        if (user is null)
            return Result.Failure("Пользователь не найден.");

        if (user.IsActive == isActive)
            return Result.Success();

        // Защита Владельца (главного администратора) от деактивации (кем угодно, включая его самого)
        int? primaryAdminId = await GetPrimaryAdminIdAsync(ct);
        if (!isActive && primaryAdminId.HasValue && userId == primaryAdminId.Value)
        {
            _logger.LogWarning("Blocked attempt by actingUserId={ActingUserId} to deactivate Primary Administrator (Id={UserId}).", actingUserId, userId);
            return Result.Failure("Невозможно заблокировать Владельца (главного администратора) системы.");
        }

        // Защита от деактивации последнего активного Администратора
        if (!isActive && user.Role == SystemRole.Administrator && user.IsActive)
        {
            int activeAdmins = await CountActiveAdministratorsAsync(ct);
            if (activeAdmins <= 1)
            {
                return Result.Failure(
                    "Невозможно заблокировать последнего активного Администратора системы.");
            }
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET IsActive = @IsActive WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@IsActive", isActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation("User '{Username}' (Id={Id}) active state changed to {IsActive} by actingUserId={ActingUserId}.",
            user.Username, userId, isActive, actingUserId);

        return Result.Success();
    }

    /// <inheritdoc/>
    public async Task<Result> DeleteUserAsync(int userId, int? actingUserId = null, CancellationToken ct = default)
    {
        var user = await GetUserByIdAsync(userId, ct);
        if (user is null)
            return Result.Failure("Пользователь не найден.");

        // Защита Владельца (главного администратора) от удаления (кем угодно, включая его самого)
        int? primaryAdminId = await GetPrimaryAdminIdAsync(ct);
        if (primaryAdminId.HasValue && userId == primaryAdminId.Value)
        {
            _logger.LogWarning("Blocked attempt by actingUserId={ActingUserId} to delete Primary Administrator (Id={UserId}).", actingUserId, userId);
            return Result.Failure("Невозможно удалить Владельца (главного администратора) системы.");
        }

        // Защита от удаления последнего активного Администратора
        if (user.Role == SystemRole.Administrator && user.IsActive)
        {
            int activeAdmins = await CountActiveAdministratorsAsync(ct);
            if (activeAdmins <= 1)
            {
                return Result.Failure(
                    "Невозможно удалить последнего активного Администратора системы.");
            }
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Users WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogInformation("Deleted user '{Username}' (Id={Id}) by actingUserId={ActingUserId}.",
            user.Username, userId, actingUserId);

        return Result.Success();
    }

    private async Task<int> CountActiveAdministratorsAsync(CancellationToken ct)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Users WHERE Role = @AdminRole AND IsActive = 1;";
        cmd.Parameters.AddWithValue("@AdminRole", (int)SystemRole.Administrator);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static AppUser MapUser(SqliteDataReader reader)
    {
        return new AppUser(
            Id: reader.GetInt32(0),
            Username: reader.GetString(1),
            DisplayName: reader.GetString(2),
            Role: (SystemRole)reader.GetInt32(3),
            IsActive: reader.GetInt32(4) != 0,
            CreatedAt: ParseUtcDate(reader.GetString(5)),
            LastLoginAt: reader.IsDBNull(6) ? null : ParseUtcDate(reader.GetString(6)));
    }

    private static DateTime ParseUtcDate(string raw)
    {
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            return dt.ToUniversalTime();
        return DateTime.UtcNow;
    }

    private static void RegisterFailedLoginAttempt(string usernameKey)
    {
        FailedLoginTracker.AddOrUpdate(
            usernameKey,
            _ => (1, DateTime.MinValue),
            (_, prev) =>
            {
                int nextCount = (DateTime.UtcNow < prev.LockedUntilUtc) ? prev.Count + 1 : (prev.LockedUntilUtc != DateTime.MinValue ? 1 : prev.Count + 1);
                DateTime lockedUntil = nextCount >= MaxFailedLoginAttempts
                    ? DateTime.UtcNow.Add(LockoutDuration)
                    : DateTime.MinValue;
                return (nextCount, lockedUntil);
            });
    }

    private static string ResolveDatabasePath(IConfiguration config)
        => AppPathResolver.ResolveDatabasePath(config["Database:Path"]);
}
