using System.Security.Cryptography;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль управления пользователями ЦУ (RBAC), bootstrap-паролем и аварийным сбросом (H-2).
/// </summary>
internal static class UserAdminModule
{
    private const int InitialTempPasswordLength = 16;
    private const string InitialCredentialsFileName = "initial_admin_credentials.txt";

    public static void MenuUsersAndRbac(string repoRoot, string webSettingsPath, string workerSettingsPath)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("   👥 УПРАВЛЕНИЕ ПОЛЬЗОВАТЕЛЯМИ ЦУ (RBAC) И СБРОС ПАРОЛЯ       ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            string dbPath = DatabaseModule.ResolveDatabasePath(webSettingsPath, workerSettingsPath);
            Console.WriteLine($"  База данных ЦУ : {dbPath}");

            try
            {
                EnsureUsersTableAndSeedInConfigurator(dbPath, announceNewSeed: true);
                PrintUsersTableSummary(dbPath);
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  [-] Ошибка доступа к таблице Users: {ex.Message}");
                Console.ResetColor();
            }

            Console.WriteLine();
            Console.WriteLine("  1. 📋 Обновить / подробно показать список пользователей ЦУ");
            Console.WriteLine("  2. 🚨 Аварийный сброс пароля и разблокировка главного администратора (admin)");
            Console.WriteLine("  3. 🔑 Сброс пароля и разблокировка любого пользователя");
            Console.WriteLine("  4. ➕ Создать нового пользователя ЦУ");
            Console.WriteLine("  5. 🛡️ Изменить роль существующего пользователя (Guest / Editor / Administrator)");
            Console.WriteLine("  6. 🔒 Заблокировать / Разблокировать аккаунт пользователя");
            Console.WriteLine("  7. 🔓 Показать первичный пароль главного администратора");
            Console.WriteLine("  0. 🔙 Назад в главное меню");
            Console.WriteLine();
            Console.Write("Выберите действие [0-7]: ");

            var choice = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(choice) || choice == "0") return;

            switch (choice)
            {
                case "1":
                    ShowDetailedUsersList(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "2":
                    EmergencyResetAdminPassword(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "3":
                    ResetAnyUserPassword(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "4":
                    CreateNewUserInConsole(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "5":
                    ChangeUserRoleInConsole(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "6":
                    ToggleUserActiveStatusInConsole(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "7":
                    ShowInitialAdminPassword(dbPath);
                    ConsoleUiHelper.Pause();
                    break;
                default:
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Неизвестный пункт меню.");
                    Console.ResetColor();
                    Thread.Sleep(800);
                    break;
            }
        }
    }

    public static void EnsureUsersTableAndSeedInConfigurator(string dbPath, bool announceNewSeed = false)
    {
        string? dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        bool hadUsersBefore = HasAnyUsersInDatabase(dbPath);

        var authService = CreateUserAuthService(dbPath);
        authService.EnsureSeededAsync().GetAwaiter().GetResult();

        if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
        {
            ConsoleUiHelper.TryChownToServiceUser(dbPath);
            string credPath = GetInitialCredentialsPath(dbPath);
            if (File.Exists(credPath))
                ConsoleUiHelper.TryChownToServiceUser(credPath);
        }

        if (announceNewSeed && !hadUsersBefore)
        {
            string? generatedPassword = authService.TryReadInitialAdminPassword();
            if (!string.IsNullOrEmpty(generatedPassword))
            {
                Console.WriteLine();
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[!] Создана первичная учётная запись главного администратора (MustChangePassword = 1):");
                Console.WriteLine("    Логин  : admin");
                Console.WriteLine($"    Пароль : {generatedPassword}");
                Console.WriteLine($"    Файл   : {GetInitialCredentialsPath(dbPath)}");
                Console.WriteLine("    При первом входе в веб-панель система потребует сменить этот пароль.");
                Console.ResetColor();
            }
        }
    }

    private static UserAuthService CreateUserAuthService(string dbPath)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = dbPath
            })
            .Build();
        return new UserAuthService(config, NullLogger<UserAuthService>.Instance);
    }

    private static string GetInitialCredentialsPath(string dbPath)
    {
        string dir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
        return Path.Combine(dir, InitialCredentialsFileName);
    }

    private static bool HasAnyUsersInDatabase(string dbPath)
    {
        if (!File.Exists(dbPath))
            return false;

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            conn.Open();
            using var tableCmd = conn.CreateCommand();
            tableCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Users';";
            if (Convert.ToInt64(tableCmd.ExecuteScalar()) == 0)
                return false;

            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM Users;";
            return Convert.ToInt64(countCmd.ExecuteScalar()) > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ShowInitialAdminPassword(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 🔓 Первичный пароль главного администратора (bootstrap) ───");
        Console.ResetColor();

        var authService = CreateUserAuthService(dbPath);
        string? initialPassword = authService.TryReadInitialAdminPassword();

        if (!string.IsNullOrEmpty(initialPassword))
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\n[OK] Первичный bootstrap-пароль найден (пароль администратора ещё не менялся):");
            Console.ResetColor();
            Console.WriteLine("     Логин  : admin");
            Console.WriteLine($"     Пароль : {initialPassword}");
            Console.WriteLine($"     Файл   : {GetInitialCredentialsPath(dbPath)}");
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("\n[!] После первого входа и обязательной смены пароля в веб-панели этот файл будет автоматически удалён.");
            Console.ResetColor();
            return;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\n[i] Первичный пароль недоступен: пароль главного администратора уже был изменён");
        Console.WriteLine("    и bootstrap-файл initial_admin_credentials.txt удалён (либо БД создана до внедрения bootstrap-пароля).");
        Console.ResetColor();

        Console.Write("\nВыполнить штатный/аварийный сброс пароля главного администратора 'admin' сейчас? (y/n) [n]: ");
        var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (ans == "y" || ans == "д" || ans == "yes")
        {
            EmergencyResetAdminPassword(dbPath);
        }
    }

    private static void PrintUsersTableSummary(string dbPath)
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("─── Текущие учётные записи пользователей ЦУ ───");
        Console.ResetColor();
        Console.WriteLine($"  {"ID",-4} | {"Логин",-14} | {"Имя",-24} | {"Роль",-15} | {"Статус",-13} | {"Последний вход"}");
        Console.WriteLine("  " + new string('─', 92));

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive, LastLoginAt FROM Users ORDER BY Id;";
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            string username = reader.GetString(1);
            string displayName = reader.GetString(2);
            int role = reader.GetInt32(3);
            bool isActive = reader.GetInt32(4) != 0;
            string lastLogin = reader.IsDBNull(5) ? "никогда" : reader.GetString(5);
            if (DateTime.TryParse(lastLogin, out var dt))
                lastLogin = dt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

            string roleShort = ((SystemRole)role).ToString();
            string statusText = isActive ? "Активен" : "Заблокирован";

            Console.ForegroundColor = isActive ? ConsoleColor.White : ConsoleColor.DarkGray;
            Console.WriteLine($"  {id,-4} | {username,-14} | {displayName,-24} | {roleShort,-15} | {statusText,-13} | {lastLogin}");
            Console.ResetColor();
        }
    }

    private static void ShowDetailedUsersList(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 📋 Подробный список пользователей ЦУ (Таблица Users) ───");
        Console.ResetColor();

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword FROM Users ORDER BY Id;";
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            string username = reader.GetString(1);
            string displayName = reader.GetString(2);
            int role = reader.GetInt32(3);
            bool isActive = reader.GetInt32(4) != 0;
            string createdAt = reader.GetString(5);
            string lastLogin = reader.IsDBNull(6) ? "никогда" : reader.GetString(6);
            bool mustChange = !reader.IsDBNull(7) && reader.GetInt32(7) != 0;

            Console.ForegroundColor = isActive ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.WriteLine($"  [{id}] {username} — {displayName}");
            Console.ResetColor();
            Console.WriteLine($"      Роль           : {FormatRoleTitle(role)}");
            Console.WriteLine($"      Статус         : {(isActive ? "Активен (вход разрешён)" : "Заблокирован (вход запрещён)")}");
            Console.WriteLine($"      Смена пароля   : {(mustChange ? "Обязательна при следующем входе" : "Не требуется")}");
            Console.WriteLine($"      Дата создания  : {createdAt}");
            Console.WriteLine($"      Последний вход : {lastLogin}");
            Console.WriteLine();
        }
    }

    private static void EmergencyResetAdminPassword(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 🚨 Аварийный сброс пароля главного администратора (admin) ───");
        Console.ResetColor();
        Console.WriteLine("Эта операция принудительно разблокирует учётную запись 'admin',");
        Console.WriteLine("восстановит ей роль Administrator, обновит SecurityStamp (отзыв всех активных сессий)");
        Console.WriteLine("и установит новый криптостойкий хэш PBKDF2-HMAC-SHA256.");
        Console.WriteLine();

        EnsureUsersTableAndSeedInConfigurator(dbPath, announceNewSeed: false);

        Console.WriteLine("Выберите способ задания пароля для 'admin':");
        Console.WriteLine("  1. Сгенерировать случайный временный пароль (CSPRNG, MustChangePassword = 1) [Рекомендуется]");
        Console.WriteLine("  2. Ввести новый пароль вручную (не менее 6 символов)");
        Console.WriteLine("  0. Отмена");
        Console.Write("Выбор [1-2, 0 — отмена]: ");

        var mode = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(mode) || mode == "0")
        {
            Console.WriteLine("Сброс пароля отменён.");
            return;
        }

        string newPassword;
        bool mustChangePassword;

        if (mode == "1")
        {
            newPassword = GenerateSecureRandomPassword(InitialTempPasswordLength);
            mustChangePassword = true;
        }
        else if (mode == "2")
        {
            Console.Write("Введите новый пароль для 'admin' (не менее 6 символов): ");
            string? entered = ConsoleUiHelper.ReadSecretLine()?.Trim();
            if (!ValidateNewPasswordInput(entered, out string validationError))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[-] {validationError}");
                Console.ResetColor();
                return;
            }
            newPassword = entered!;
            mustChangePassword = false;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Неизвестный выбор.");
            Console.ResetColor();
            return;
        }

        string hash = UserAuthService.HashPassword(newPassword);
        string newStamp = Guid.NewGuid().ToString("N");

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "SELECT Id FROM Users WHERE Username = 'admin' COLLATE NOCASE LIMIT 1;";
        var existingId = checkCmd.ExecuteScalar();

        if (existingId != null && existingId != DBNull.Value)
        {
            using var upd = conn.CreateCommand();
            upd.CommandText = @"
                UPDATE Users
                SET PasswordHash = $hash,
                    Role = $role,
                    IsActive = 1,
                    MustChangePassword = $mustChange,
                    SecurityStamp = $stamp
                WHERE Id = $id;";
            upd.Parameters.AddWithValue("$hash", hash);
            upd.Parameters.AddWithValue("$role", (int)SystemRole.Administrator);
            upd.Parameters.AddWithValue("$mustChange", mustChangePassword ? 1 : 0);
            upd.Parameters.AddWithValue("$stamp", newStamp);
            upd.Parameters.AddWithValue("$id", Convert.ToInt32(existingId));
            upd.ExecuteNonQuery();
        }
        else
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = @"
                INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp)
                VALUES ('admin', 'Администратор ЦУ', $hash, $role, 1, $createdAt, NULL, $mustChange, $stamp);";
            ins.Parameters.AddWithValue("$hash", hash);
            ins.Parameters.AddWithValue("$role", (int)SystemRole.Administrator);
            ins.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
            ins.Parameters.AddWithValue("$mustChange", mustChangePassword ? 1 : 0);
            ins.Parameters.AddWithValue("$stamp", newStamp);
            ins.ExecuteNonQuery();
        }

        // Удаляем устаревший bootstrap-файл, чтобы в нём не оставался недействительный старый пароль
        TryRemoveStaleInitialCredentialsFile(dbPath);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[OK] Доступ главного администратора 'admin' успешно восстановлен!");
        Console.WriteLine("     Логин              : admin");
        if (mustChangePassword)
        {
            Console.WriteLine($"     Временный пароль   : {newPassword}");
            Console.WriteLine("     MustChangePassword : Да (система потребует смену пароля при первом входе)");
        }
        else
        {
            Console.WriteLine("     Пароль             : (установлен вручную)");
            Console.WriteLine("     MustChangePassword : Нет");
        }
        Console.WriteLine("     Роль               : Administrator");
        Console.WriteLine("     Статус             : Активен (разблокирован)");
        Console.WriteLine("     SecurityStamp      : Обновлён (все старые сессии отозваны)");
        Console.ResetColor();
    }

    private static void ResetAnyUserPassword(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 🔑 Сброс пароля и разблокировка пользователя ───");
        Console.ResetColor();

        Console.Write("Введите ID или логин (Username) пользователя: ");
        string? identifier = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(identifier)) return;

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        var user = FindUserByIdOrUsername(conn, identifier);
        if (user == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
            Console.ResetColor();
            return;
        }

        Console.WriteLine($"Выбран пользователь: [{user.Value.Id}] {user.Value.Username} ({user.Value.DisplayName})");
        Console.WriteLine("  1. Сгенерировать случайный временный пароль (CSPRNG, MustChangePassword = 1)");
        Console.WriteLine("  2. Ввести новый пароль вручную (не менее 6 символов)");
        Console.WriteLine("  0. Отмена");
        Console.Write("Выбор [1-2, 0 — отмена]: ");
        var mode = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(mode) || mode == "0") return;

        string newPass;
        bool mustChange;
        if (mode == "1")
        {
            newPass = GenerateSecureRandomPassword(InitialTempPasswordLength);
            mustChange = true;
        }
        else if (mode == "2")
        {
            Console.Write("Введите новый пароль (не менее 6 символов): ");
            string? entered = ConsoleUiHelper.ReadSecretLine()?.Trim();
            if (!ValidateNewPasswordInput(entered, out string validationError))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[-] {validationError}");
                Console.ResetColor();
                return;
            }
            newPass = entered!;
            mustChange = false;
        }
        else
        {
            return;
        }

        string hash = UserAuthService.HashPassword(newPass);
        string newStamp = Guid.NewGuid().ToString("N");
        using var upd = conn.CreateCommand();
        upd.CommandText = @"
            UPDATE Users
            SET PasswordHash = $hash,
                IsActive = 1,
                MustChangePassword = $mustChange,
                SecurityStamp = $stamp
            WHERE Id = $id;";
        upd.Parameters.AddWithValue("$hash", hash);
        upd.Parameters.AddWithValue("$mustChange", mustChange ? 1 : 0);
        upd.Parameters.AddWithValue("$stamp", newStamp);
        upd.Parameters.AddWithValue("$id", user.Value.Id);
        upd.ExecuteNonQuery();

        if (string.Equals(user.Value.Username, "admin", StringComparison.OrdinalIgnoreCase))
            TryRemoveStaleInitialCredentialsFile(dbPath);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Пароль пользователя '{user.Value.Username}' успешно обновлён, SecurityStamp перевыпущен, аккаунт активирован.");
        if (mustChange)
            Console.WriteLine($"     Временный пароль (MustChangePassword = 1): {newPass}");
        Console.ResetColor();
    }

    private static void CreateNewUserInConsole(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── ➕ Создание нового пользователя ЦУ ───");
        Console.ResetColor();

        Console.Write("Введите логин (Username, латиница/цифры): ");
        string? username = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(username)) return;

        Console.Write("Введите отображаемое имя (Ф.И.О. / должность): ");
        string? displayName = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(displayName)) displayName = username;

        Console.Write("Введите пароль (не менее 6 символов): ");
        string? password = ConsoleUiHelper.ReadSecretLine()?.Trim();
        if (!ValidateNewPasswordInput(password, out string validationError))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] {validationError}");
            Console.ResetColor();
            return;
        }

        Console.WriteLine("\nВыберите системную роль:");
        Console.WriteLine("  0 — Guest (Гость: только просмотр реестра комплектов и версий)");
        Console.WriteLine("  1 — Editor (Редактор / Инженер ПТО: выпуск и отзыв версий, примечания, просмотр настроек)");
        Console.WriteLine("  2 — Administrator (Администратор ЦУ: полный доступ к настройкам, бэкапам и пользователям)");
        Console.Write("Укажите роль [0-2, по умолчанию 1 (Editor)]: ");
        string? roleStr = Console.ReadLine()?.Trim();
        SystemRole role = roleStr switch
        {
            "0" or "Guest" or "guest" => SystemRole.Guest,
            "2" or "Administrator" or "admin" => SystemRole.Administrator,
            _ => SystemRole.Editor
        };

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM Users WHERE Username = $u COLLATE NOCASE;";
            check.Parameters.AddWithValue("$u", username);
            if (Convert.ToInt64(check.ExecuteScalar()) > 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[-] Ошибка: пользователь с логином '{username}' уже существует.");
                Console.ResetColor();
                return;
            }
        }

        using var ins = conn.CreateCommand();
        ins.CommandText = @"
            INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, LastLoginAt, MustChangePassword, SecurityStamp)
            VALUES ($u, $dn, $hash, $role, 1, $createdAt, NULL, 0, $stamp);";
        ins.Parameters.AddWithValue("$u", username);
        ins.Parameters.AddWithValue("$dn", displayName);
        ins.Parameters.AddWithValue("$hash", UserAuthService.HashPassword(password!));
        ins.Parameters.AddWithValue("$role", (int)role);
        ins.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
        ins.Parameters.AddWithValue("$stamp", Guid.NewGuid().ToString("N"));
        ins.ExecuteNonQuery();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Пользователь '{username}' ({displayName}) успешно создан с ролью {role}!");
        Console.ResetColor();
    }

    private static void ChangeUserRoleInConsole(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 🛡️ Изменение роли пользователя ЦУ ───");
        Console.ResetColor();

        Console.Write("Введите ID или логин (Username) пользователя: ");
        string? identifier = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(identifier)) return;

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        var user = FindUserByIdOrUsername(conn, identifier);
        if (user == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
            Console.ResetColor();
            return;
        }

        Console.WriteLine($"Пользователь : [{user.Value.Id}] {user.Value.Username} ({user.Value.DisplayName})");
        Console.WriteLine($"Текущая роль : {FormatRoleTitle(user.Value.Role)}");
        Console.WriteLine("\nДоступные роли:");
        Console.WriteLine("  0 — Guest (Гость)");
        Console.WriteLine("  1 — Editor (Редактор / Инженер ПТО)");
        Console.WriteLine("  2 — Administrator (Администратор ЦУ)");
        Console.Write("Выберите новую роль [0-2]: ");

        string? roleInput = Console.ReadLine()?.Trim();
        SystemRole? newRole = roleInput switch
        {
            "0" or "Guest" or "guest" => SystemRole.Guest,
            "1" or "Editor" or "editor" => SystemRole.Editor,
            "2" or "Administrator" or "admin" => SystemRole.Administrator,
            _ => null
        };

        if (newRole == null)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Действие отменено.");
            Console.ResetColor();
            return;
        }

        int? primaryAdminId = GetPrimaryAdminId(conn);
        if (primaryAdminId.HasValue && user.Value.Id == primaryAdminId.Value && newRole.Value != SystemRole.Administrator)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя понизить роль Владельца (главного администратора) системы!");
            Console.ResetColor();
            return;
        }

        // Защита последнего активного Администратора
        if (user.Value.Role == (int)SystemRole.Administrator &&
            user.Value.IsActive &&
            newRole.Value != SystemRole.Administrator)
        {
            if (CountOtherActiveAdministrators(conn, user.Value.Id) == 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя понизить роль последнего активного Администратора ЦУ!");
                Console.ResetColor();
                return;
            }
        }

        using var upd = conn.CreateCommand();
        upd.CommandText = "UPDATE Users SET Role = $role, SecurityStamp = $stamp WHERE Id = $id;";
        upd.Parameters.AddWithValue("$role", (int)newRole.Value);
        upd.Parameters.AddWithValue("$stamp", Guid.NewGuid().ToString("N"));
        upd.Parameters.AddWithValue("$id", user.Value.Id);
        upd.ExecuteNonQuery();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Роль пользователя '{user.Value.Username}' изменена на: {FormatRoleTitle((int)newRole.Value)}");
        Console.ResetColor();
    }

    private static void ToggleUserActiveStatusInConsole(string dbPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 🔒 Блокировка / Разблокировка пользователя ЦУ ───");
        Console.ResetColor();

        Console.Write("Введите ID или логин (Username) пользователя: ");
        string? identifier = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(identifier)) return;

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        var user = FindUserByIdOrUsername(conn, identifier);
        if (user == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Пользователь '{identifier}' не найден.");
            Console.ResetColor();
            return;
        }

        bool targetActive = !user.Value.IsActive;

        int? primaryAdminId = GetPrimaryAdminId(conn);
        if (!targetActive && primaryAdminId.HasValue && user.Value.Id == primaryAdminId.Value)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя заблокировать Владельца (главного администратора) системы!");
            Console.ResetColor();
            return;
        }

        // Защита последнего активного Администратора от блокировки
        if (!targetActive && user.Value.Role == (int)SystemRole.Administrator && user.Value.IsActive)
        {
            if (CountOtherActiveAdministrators(conn, user.Value.Id) == 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("[-] ОШИБКА БЕЗОПАСНОСТИ: Нельзя заблокировать последнего активного Администратора ЦУ!");
                Console.ResetColor();
                return;
            }
        }

        using var upd = conn.CreateCommand();
        upd.CommandText = "UPDATE Users SET IsActive = $active, SecurityStamp = $stamp WHERE Id = $id;";
        upd.Parameters.AddWithValue("$active", targetActive ? 1 : 0);
        upd.Parameters.AddWithValue("$stamp", Guid.NewGuid().ToString("N"));
        upd.Parameters.AddWithValue("$id", user.Value.Id);
        upd.ExecuteNonQuery();

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] Статус пользователя '{user.Value.Username}' изменён на: {(targetActive ? "АКТИВЕН" : "ЗАБЛОКИРОВАН")}");
        Console.ResetColor();
    }

    private static bool ValidateNewPasswordInput(string? password, out string error)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            error = "Ошибка: пароль не может быть пустым.";
            return false;
        }

        if (password.Length < 6)
        {
            error = "Ошибка: пароль должен содержать не менее 6 символов.";
            return false;
        }

        // Запрещаем задавать устаревший небезопасный пароль из ранних версий (H-2)
        if (string.Equals(password, "Admin" + "123!", StringComparison.OrdinalIgnoreCase))
        {
            error = "Ошибка безопасности: использование стандартного пароля запрещено. Выберите надёжный пароль.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static string GenerateSecureRandomPassword(int length)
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
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];

        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    private static void TryRemoveStaleInitialCredentialsFile(string dbPath)
    {
        try
        {
            string credPath = GetInitialCredentialsPath(dbPath);
            if (!File.Exists(credPath))
                return;

            long len = new FileInfo(credPath).Length;
            if (len > 0)
            {
                using var fs = new FileStream(credPath, FileMode.Open, FileAccess.Write, FileShare.None);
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

            File.Delete(credPath);
        }
        catch
        {
            // Non-fatal cleanup
        }
    }

    private static string FormatRoleTitle(int roleValue)
    {
        return (SystemRole)roleValue switch
        {
            SystemRole.Administrator => "Administrator (Администратор ЦУ)",
            SystemRole.Editor => "Editor (Редактор / Инженер ПТО)",
            SystemRole.Guest => "Guest (Гость / Только просмотр)",
            _ => $"Unknown ({roleValue})"
        };
    }

    private static (int Id, string Username, string DisplayName, int Role, bool IsActive)? FindUserByIdOrUsername(
        SqliteConnection conn,
        string identifier)
    {
        using var cmd = conn.CreateCommand();
        if (int.TryParse(identifier, out int id))
        {
            cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive FROM Users WHERE Id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
        }
        else
        {
            cmd.CommandText = "SELECT Id, Username, DisplayName, Role, IsActive FROM Users WHERE Username = $u COLLATE NOCASE LIMIT 1;";
            cmd.Parameters.AddWithValue("$u", identifier);
        }

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4) != 0
            );
        }
        return null;
    }

    private static int? GetPrimaryAdminId(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id FROM Users WHERE Role = $adminRole ORDER BY Id ASC LIMIT 1;";
        cmd.Parameters.AddWithValue("$adminRole", (int)SystemRole.Administrator);
        object? scalar = cmd.ExecuteScalar();
        return scalar is null || scalar is DBNull ? null : Convert.ToInt32(scalar);
    }

    private static long CountOtherActiveAdministrators(SqliteConnection conn, int excludeUserId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Users WHERE Role = $adminRole AND IsActive = 1 AND Id != $id;";
        cmd.Parameters.AddWithValue("$adminRole", (int)SystemRole.Administrator);
        cmd.Parameters.AddWithValue("$id", excludeUserId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
