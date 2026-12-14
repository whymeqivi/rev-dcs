namespace DocumentControl.Infrastructure.Security;

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Реализация сервиса аутентификации и управления пользователями (RBAC) на базе SQLite (ADO.NET).
///
/// ПАСПОРТ БЕЗОПАСНОСТИ:
/// - Хэширование паролей: PBKDF2-HMAC-SHA256 (100 000 итераций, 16 байт криптостойкой соли, 32 байта ключа).
/// - Формат хранения: "100000.&lt;saltBase64&gt;.&lt;hashBase64&gt;".
/// - Сравнение хэшей: CryptographicOperations.FixedTimeEquals (защита от Timing Attacks).
/// - Единое время и единое сообщение ошибки (защита от Username Enumeration / timing-оракула L-6).
/// - Отзыв сессий через SecurityStamp и обязательная смена bootstrap-пароля (MustChangePassword).
/// - Защита от полной блокировки управления (Lockout Prevention): запрещено блокировать или понижать
///   в правах последнего активного Администратора системы.
/// </summary>
public sealed class UserAuthService : IUserAuthService
{
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;
    private const int MaxFailedLoginAttempts = 5;
    private const int MaxFailedLoginEntries = 10_000;
    private const int InitialAdminPasswordLength = 16;
    private const string InitialCredentialsFileName = "initial_admin_credentials.txt";
    private const string LegacyDefaultAdminPassword = "Admin123!";
    public const string GenericAuthFailureMessage = "Неверное имя пользователя или пароль.";

    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly byte[] DummyTimingSalt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
    private static readonly Regex UsernameRegex = new(@"^[a-zA-Z0-9_.\-]{3,50}$", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, FailedLoginEntry> FailedLoginTracker = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _connectionString;
    private readonly string _initialCredentialsPath;
    private readonly ILogger<UserAuthService> _logger;
    private readonly IMemoryCache? _userValidationCache;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public UserAuthService(
        IConfiguration configuration,
        ILogger<UserAuthService> logger,
        IMemoryCache? userValidationCache = null)
    {
        _logger = logger;
        _userValidationCache = userValidationCache;
        string dbPath = ResolveDatabasePath(configuration);
        _connectionString = SqliteConnectionHelper.BuildConnectionString(dbPath);
        string dataDir = Path.GetDirectoryName(dbPath) ?? AppPathResolver.GetSharedBaseRoot();
        _initialCredentialsPath = Path.Combine(dataDir, InitialCredentialsFileName);
    }

    public static string GetValidationCacheKey(int userId) => $"auth:user_validation:{userId}";

    private void InvalidateUserCache(int userId)
        => _userValidationCache?.Remove(GetValidationCacheKey(userId));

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
        if (_initialized)
            return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized)
                return;

            await EnsureSeededCoreAsync(ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private Task EnsureInitializedOnceAsync(CancellationToken ct)
        => _initialized ? Task.CompletedTask : EnsureSeededAsync(ct);

    private async Task EnsureSeededCoreAsync(CancellationToken ct)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        const string createTableSql = """
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                Role INTEGER NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL,
                MustChangePassword INTEGER NOT NULL DEFAULT 0,
                SecurityStamp TEXT NOT NULL DEFAULT ''
            );
            """;

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.CommandText = createTableSql;
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        string? seededPassword = null;

        await ExecuteSqlAsync(conn, "BEGIN IMMEDIATE;", ct);
        try
        {
            var existingCols = await GetTableColumnsAsync(conn, "Users", ct);
            bool addedMustChangeCol = false;
            if (!existingCols.Contains("MustChangePassword"))
            {
                addedMustChangeCol = await TryAddColumnAsync(
                    conn,
                    "ALTER TABLE Users ADD COLUMN MustChangePassword INTEGER NOT NULL DEFAULT 0;",
                    ct);
            }

            if (!existingCols.Contains("SecurityStamp"))
            {
                await TryAddColumnAsync(
                    conn,
                    "ALTER TABLE Users ADD COLUMN SecurityStamp TEXT NOT NULL DEFAULT '';",
                    ct);
            }

            // Идемпотентная миграция существующих пользователей: SecurityStamp и проверка legacy Admin123!
            var existingUsers = new List<(int Id, string Username, string PasswordHash, bool MustChangePassword, string SecurityStamp)>();
            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.CommandText = "SELECT Id, Username, PasswordHash, MustChangePassword, SecurityStamp FROM Users;";
                await using var reader = await selectCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    existingUsers.Add((
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        !reader.IsDBNull(3) && reader.GetInt32(3) != 0,
                        reader.IsDBNull(4) ? string.Empty : reader.GetString(4)));
                }
            }

            foreach (var u in existingUsers)
            {
                bool wasStampEmpty = string.IsNullOrWhiteSpace(u.SecurityStamp);
                if (wasStampEmpty)
                {
                    await using var stampCmd = conn.CreateCommand();
                    stampCmd.CommandText = "UPDATE Users SET SecurityStamp = @Stamp WHERE Id = @Id;";
                    stampCmd.Parameters.AddWithValue("@Stamp", Guid.NewGuid().ToString("N"));
                    stampCmd.Parameters.AddWithValue("@Id", u.Id);
                    await stampCmd.ExecuteNonQueryAsync(ct);
                }

                if (string.Equals(u.Username, "admin", StringComparison.OrdinalIgnoreCase) &&
                    !u.MustChangePassword &&
                    (addedMustChangeCol || wasStampEmpty) &&
                    VerifyPassword(LegacyDefaultAdminPassword, u.PasswordHash))
                {
                    await using var flagCmd = conn.CreateCommand();
                    flagCmd.CommandText = "UPDATE Users SET MustChangePassword = 1 WHERE Id = @Id;";
                    flagCmd.Parameters.AddWithValue("@Id", u.Id);
                    await flagCmd.ExecuteNonQueryAsync(ct);
                }
            }

            if (existingUsers.Count == 0)
            {
                seededPassword = GenerateSecureInitialPassword(InitialAdminPasswordLength);
                string nowIso = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                string initialStamp = Guid.NewGuid().ToString("N");

                await using var insertCmd = conn.CreateCommand();
                insertCmd.CommandText = """
                    INSERT OR IGNORE INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, MustChangePassword, SecurityStamp)
                    VALUES (@Username, @DisplayName, @PasswordHash, @Role, 1, @CreatedAt, 1, @SecurityStamp);
                    """;
                insertCmd.Parameters.AddWithValue("@Username", "admin");
                insertCmd.Parameters.AddWithValue("@DisplayName", "Администратор ЦУ");
                insertCmd.Parameters.AddWithValue("@PasswordHash", HashPassword(seededPassword));
                insertCmd.Parameters.AddWithValue("@Role", (int)SystemRole.Administrator);
                insertCmd.Parameters.AddWithValue("@CreatedAt", nowIso);
                insertCmd.Parameters.AddWithValue("@SecurityStamp", initialStamp);
                await insertCmd.ExecuteNonQueryAsync(ct);
            }

            await ExecuteSqlAsync(conn, "COMMIT;", ct);
        }
        catch
        {
            try
            {
                await ExecuteSqlAsync(conn, "ROLLBACK;", CancellationToken.None);
            }
            catch
            {
                // Ignore rollback failure
            }
            throw;
        }

        if (seededPassword is not null)
        {
            WriteInitialAdminCredentialsFile(seededPassword);
            _logger.LogInformation(
                "Seeded initial RBAC administrator account 'admin' (MustChangePassword=true). Credentials saved to '{CredentialsPath}'. Initial password: {InitialPassword}",
                _initialCredentialsPath,
                seededPassword);
        }
    }

    /// <inheritdoc/>
    public Task<Result<AppUser>> AuthenticateAsync(string username, string password, CancellationToken ct = default)
        => AuthenticateAsync(username, password, "local", ct);

    /// <inheritdoc/>
    public async Task<Result<AppUser>> AuthenticateAsync(string username, string password, string? clientIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return Result<AppUser>.Failure("Укажите логин и пароль.");

        string cleanUser = username.Trim();
        string normalizedIp = string.IsNullOrWhiteSpace(clientIp) ? "local" : clientIp.Trim();
        string trackerKey = $"{cleanUser.ToLowerInvariant()}|{normalizedIp}";

        DateTime utcNow = DateTime.UtcNow;
        if (FailedLoginTracker.TryGetValue(trackerKey, out var lockInfo) && utcNow < lockInfo.LockedUntilUtc)
        {
            int remainingSec = Math.Max(1, (int)Math.Ceiling((lockInfo.LockedUntilUtc - utcNow).TotalSeconds));
            _logger.LogWarning(
                "Authentication blocked by brute-force protection for '{Username}' from IP '{ClientIp}' ({RemainingSec}s left).",
                cleanUser, normalizedIp, remainingSec);
            return Result<AppUser>.Failure($"Слишком много неудачных попыток входа. Повторите попытку через {remainingSec} сек.");
        }

        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp
            FROM Users
            WHERE Username = @Username COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@Username", cleanUser);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            // Холостой PBKDF2 для выравнивания времени ответа при несуществующем пользователе (L-6)
            _ = Rfc2898DeriveBytes.Pbkdf2(
                password,
                DummyTimingSalt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                HashSizeBytes);

            RegisterFailedLoginAttempt(trackerKey);
            _logger.LogWarning("Authentication failed: unknown username '{Username}' from IP '{ClientIp}'.", cleanUser, normalizedIp);
            return Result<AppUser>.Failure(GenericAuthFailureMessage);
        }

        int id = reader.GetInt32(0);
        string dbUsername = reader.GetString(1);
        string displayName = reader.GetString(2);
        string passwordHash = reader.GetString(3);
        var role = (SystemRole)reader.GetInt32(4);
        bool isActive = reader.GetInt32(5) != 0;
        DateTime createdAt = ParseUtcDate(reader.GetString(6));
        bool mustChangePassword = !reader.IsDBNull(8) && reader.GetInt32(8) != 0;
        string securityStamp = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);

        await reader.CloseAsync();

        if (!VerifyPassword(password, passwordHash))
        {
            RegisterFailedLoginAttempt(trackerKey);
            _logger.LogWarning("Authentication failed: invalid password for user '{Username}' from IP '{ClientIp}'.", dbUsername, normalizedIp);
            return Result<AppUser>.Failure(GenericAuthFailureMessage);
        }

        if (!isActive)
        {
            RegisterFailedLoginAttempt(trackerKey);
            _logger.LogWarning("Authentication rejected: user '{Username}' is deactivated (IP: '{ClientIp}').", dbUsername, normalizedIp);
            return Result<AppUser>.Failure(GenericAuthFailureMessage);
        }

        FailedLoginTracker.TryRemove(trackerKey, out _);

        DateTime loginNow = DateTime.UtcNow;
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.CommandText = "UPDATE Users SET LastLoginAt = @Now WHERE Id = @Id;";
            updateCmd.Parameters.AddWithValue("@Now", loginNow.ToString("O", CultureInfo.InvariantCulture));
            updateCmd.Parameters.AddWithValue("@Id", id);
            await updateCmd.ExecuteNonQueryAsync(ct);
        }

        var appUser = new AppUser(id, dbUsername, displayName, role, isActive, createdAt, loginNow, mustChangePassword, securityStamp);
        _logger.LogInformation("User '{Username}' ({Role}) authenticated successfully from IP '{ClientIp}'.", dbUsername, appUser.RoleClaimName, normalizedIp);
        return Result<AppUser>.Success(appUser);
    }

    /// <inheritdoc/>
    public async Task<Result> ChangePasswordAsync(int userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(currentPassword))
            return Result.Failure("Укажите текущий пароль.");

        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            return Result.Failure("Новый пароль должен содержать не менее 6 символов.");

        if (string.Equals(newPassword, LegacyDefaultAdminPassword, StringComparison.Ordinal))
            return Result.Failure("Использование стандартного пароля запрещено. Выберите надёжный пароль.");

        if (string.Equals(newPassword, currentPassword, StringComparison.Ordinal))
            return Result.Failure("Новый пароль должен отличаться от текущего.");

        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        string dbUsername;
        string currentHash;
        bool isActive;

        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.CommandText = "SELECT Username, PasswordHash, IsActive FROM Users WHERE Id = @Id LIMIT 1;";
            selectCmd.Parameters.AddWithValue("@Id", userId);
            await using var reader = await selectCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return Result.Failure("Пользователь не найден.");

            dbUsername = reader.GetString(0);
            currentHash = reader.GetString(1);
            isActive = reader.GetInt32(2) != 0;
        }

        if (!isActive)
            return Result.Failure("Учётная запись неактивна.");

        if (!VerifyPassword(currentPassword, currentHash))
            return Result.Failure("Текущий пароль указан неверно.");

        if (VerifyPassword(newPassword, currentHash))
            return Result.Failure("Новый пароль должен отличаться от текущего.");

        string newStamp = Guid.NewGuid().ToString("N");
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.CommandText = """
                UPDATE Users
                SET PasswordHash = @Hash, MustChangePassword = 0, SecurityStamp = @Stamp
                WHERE Id = @Id;
                """;
            updateCmd.Parameters.AddWithValue("@Hash", HashPassword(newPassword));
            updateCmd.Parameters.AddWithValue("@Stamp", newStamp);
            updateCmd.Parameters.AddWithValue("@Id", userId);
            await updateCmd.ExecuteNonQueryAsync(ct);
        }

        InvalidateUserCache(userId);

        int? primaryAdminId = await GetPrimaryAdminIdAsync(ct);
        if (string.Equals(dbUsername, "admin", StringComparison.OrdinalIgnoreCase) ||
            (primaryAdminId.HasValue && userId == primaryAdminId.Value))
        {
            SecureDeleteInitialCredentialsFile();
        }

        _logger.LogInformation("Password changed by user '{Username}' (Id={Id}). SecurityStamp rotated and MustChangePassword cleared.", dbUsername, userId);
        return Result.Success();
    }

    /// <inheritdoc/>
    public string? TryReadInitialAdminPassword()
    {
        try
        {
            if (!File.Exists(_initialCredentialsPath))
                return null;

            string content = File.ReadAllText(_initialCredentialsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(content))
                return null;

            foreach (string rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("Password:", StringComparison.OrdinalIgnoreCase))
                {
                    string value = line["Password:".Length..].Trim();
                    return string.IsNullOrEmpty(value) ? null : value;
                }
            }

            string trimmed = content.Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read initial admin credentials file '{CredentialsPath}'.", _initialCredentialsPath);
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task<AppUser?> GetUserByIdAsync(int userId, CancellationToken ct = default)
    {
        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp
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

        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp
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
        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp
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

        await EnsureInitializedOnceAsync(ct);

        var existing = await GetUserByUsernameAsync(cleanUsername, ct);
        if (existing is not null)
            return Result<AppUser>.Failure($"Пользователь с логином «{cleanUsername}» уже существует.");

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        DateTime nowUtc = DateTime.UtcNow;
        string cleanDisplay = displayName.Trim();
        if (cleanDisplay.Length > 100)
            cleanDisplay = cleanDisplay[..100];

        string securityStamp = Guid.NewGuid().ToString("N");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, MustChangePassword, SecurityStamp)
            VALUES (@Username, @DisplayName, @PasswordHash, @Role, 1, @CreatedAt, 0, @SecurityStamp);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@Username", cleanUsername);
        cmd.Parameters.AddWithValue("@DisplayName", cleanDisplay);
        cmd.Parameters.AddWithValue("@PasswordHash", HashPassword(password));
        cmd.Parameters.AddWithValue("@Role", (int)role);
        cmd.Parameters.AddWithValue("@CreatedAt", nowUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@SecurityStamp", securityStamp);

        int newId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        var created = new AppUser(newId, cleanUsername, cleanDisplay, role, true, nowUtc, null, false, securityStamp);

        _logger.LogInformation("Created new user '{Username}' (Id={Id}, Role={Role}).", cleanUsername, newId, role);
        return Result<AppUser>.Success(created);
    }

    /// <inheritdoc/>
    public async Task<int?> GetPrimaryAdminIdAsync(CancellationToken ct = default)
    {
        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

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

        await EnsureInitializedOnceAsync(ct);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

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

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET Role = @Role, SecurityStamp = @Stamp WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Role", (int)newRole);
        cmd.Parameters.AddWithValue("@Stamp", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        InvalidateUserCache(userId);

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

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET PasswordHash = @Hash, SecurityStamp = @Stamp WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Hash", HashPassword(newPassword));
        cmd.Parameters.AddWithValue("@Stamp", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        InvalidateUserCache(userId);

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

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET IsActive = @IsActive, SecurityStamp = @Stamp WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@IsActive", isActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@Stamp", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        InvalidateUserCache(userId);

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

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Users WHERE Id = @Id;";
        cmd.Parameters.AddWithValue("@Id", userId);
        await cmd.ExecuteNonQueryAsync(ct);

        InvalidateUserCache(userId);

        _logger.LogInformation("Deleted user '{Username}' (Id={Id}) by actingUserId={ActingUserId}.",
            user.Username, userId, actingUserId);

        return Result.Success();
    }

    private async Task<int> CountActiveAdministratorsAsync(CancellationToken ct)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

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
            LastLoginAt: reader.IsDBNull(6) ? null : ParseUtcDate(reader.GetString(6)),
            MustChangePassword: !reader.IsDBNull(7) && reader.GetInt32(7) != 0,
            SecurityStamp: reader.IsDBNull(8) ? string.Empty : reader.GetString(8));
    }

    private static DateTime ParseUtcDate(string raw)
    {
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            return dt.ToUniversalTime();
        return DateTime.UtcNow;
    }

    private void WriteInitialAdminCredentialsFile(string password)
    {
        string content = $"Username: admin{Environment.NewLine}Password: {password}{Environment.NewLine}";
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        try
        {
            using var fs = KeyPermissionValidator.CreateSecureFileStream(_initialCredentialsPath, FileMode.Create);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void SecureDeleteInitialCredentialsFile()
    {
        try
        {
            if (!File.Exists(_initialCredentialsPath))
                return;

            long len = new FileInfo(_initialCredentialsPath).Length;
            if (len > 0)
            {
                using var fs = new FileStream(_initialCredentialsPath, FileMode.Open, FileAccess.Write, FileShare.None);
                byte[] zeros = new byte[(int)Math.Min(len, 4096)];
                long remaining = len;
                while (remaining > 0)
                {
                    int toWrite = (int)Math.Min(remaining, zeros.Length);
                    fs.Write(zeros, 0, toWrite);
                    remaining -= toWrite;
                }
                fs.Flush(flushToDisk: true);
            }

            File.Delete(_initialCredentialsPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to securely remove initial admin credentials file '{CredentialsPath}'.", _initialCredentialsPath);
        }
    }

    private static string GenerateSecureInitialPassword(int length)
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_+?";
        const string all = upper + lower + digits + symbols;

        char[] chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];

        for (int i = 4; i < length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        // Fisher-Yates shuffle
        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    private static async Task ExecuteSqlAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(SqliteConnection conn, string table, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(1))
                cols.Add(reader.GetString(1));
        }
        return cols;
    }

    private static async Task<bool> TryAddColumnAsync(SqliteConnection conn, string alterSql, CancellationToken ct)
    {
        try
        {
            await ExecuteSqlAsync(conn, alterSql, ct);
            return true;
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private static void RegisterFailedLoginAttempt(string trackerKey)
    {
        DateTime now = DateTime.UtcNow;

        if (FailedLoginTracker.Count >= MaxFailedLoginEntries && !FailedLoginTracker.ContainsKey(trackerKey))
        {
            PruneFailedLoginTracker(now);
        }

        FailedLoginTracker.AddOrUpdate(
            trackerKey,
            _ => new FailedLoginEntry(1, DateTime.MinValue, now),
            (_, prev) =>
            {
                bool wasLocked = prev.LockedUntilUtc != DateTime.MinValue;
                int nextCount = (now < prev.LockedUntilUtc)
                    ? prev.Count + 1
                    : (wasLocked ? 1 : prev.Count + 1);
                DateTime lockedUntil = nextCount >= MaxFailedLoginAttempts
                    ? now.Add(LockoutDuration)
                    : DateTime.MinValue;
                return new FailedLoginEntry(nextCount, lockedUntil, now);
            });
    }

    private static void PruneFailedLoginTracker(DateTime utcNow)
    {
        foreach (var kvp in FailedLoginTracker)
        {
            bool isLockExpired = kvp.Value.LockedUntilUtc != DateTime.MinValue && kvp.Value.LockedUntilUtc <= utcNow;
            bool isStaleAttempt = kvp.Value.LockedUntilUtc == DateTime.MinValue && (utcNow - kvp.Value.LastAttemptUtc) > LockoutDuration;
            if (isLockExpired || isStaleAttempt)
            {
                FailedLoginTracker.TryRemove(kvp.Key, out _);
            }
        }

        if (FailedLoginTracker.Count >= MaxFailedLoginEntries)
        {
            int toEvict = FailedLoginTracker.Count - MaxFailedLoginEntries + 100;
            foreach (var oldest in FailedLoginTracker.OrderBy(k => k.Value.LastAttemptUtc).Take(toEvict))
            {
                FailedLoginTracker.TryRemove(oldest.Key, out _);
            }
        }
    }

    private static string ResolveDatabasePath(IConfiguration config)
        => AppPathResolver.ResolveDatabasePath(config["Database:Path"]);

    private readonly record struct FailedLoginEntry(int Count, DateTime LockedUntilUtc, DateTime LastAttemptUtc);
}
