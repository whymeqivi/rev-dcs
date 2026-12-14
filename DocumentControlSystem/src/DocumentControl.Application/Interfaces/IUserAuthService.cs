namespace DocumentControl.Application.Interfaces;

using DocumentControl.Application.Common;
using DocumentControl.Application.Security;
using DocumentControl.Domain.Enums;

/// <summary>
/// Модель пользователя Центра Управления (RBAC).
/// </summary>
public sealed record AppUser(
    int Id,
    string Username,
    string DisplayName,
    SystemRole Role,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? LastLoginAt,
    bool MustChangePassword = false,
    string SecurityStamp = "")
{
    /// <summary>Имя роли для ClaimsIdentity (Guest, Editor, Administrator).</summary>
    public string RoleClaimName => Role switch
    {
        SystemRole.Administrator => RbacPolicies.RoleAdministrator,
        SystemRole.Editor => RbacPolicies.RoleEditor,
        _ => RbacPolicies.RoleGuest
    };

    /// <summary>Человекочитаемое название роли для интерфейса ЦУ.</summary>
    public string RoleDisplayLabel => Role switch
    {
        SystemRole.Administrator => "Администратор",
        SystemRole.Editor => "Редактор",
        _ => "Гость"
    };
}

/// <summary>
/// Сервис аутентификации и управления пользователями Центра Управления (RBAC).
/// </summary>
public interface IUserAuthService
{
    /// <summary>
    /// Гарантирует существование таблицы Users и первичной учётной записи (admin), если таблица пуста.
    /// </summary>
    Task EnsureSeededAsync(CancellationToken ct = default);

    /// <summary>
    /// Проверяет логин и пароль пользователя (PBKDF2-HMAC-SHA256) и обновляет время последнего входа.
    /// </summary>
    Task<Result<AppUser>> AuthenticateAsync(string username, string password, CancellationToken ct = default);

    /// <summary>
    /// Проверяет логин и пароль пользователя (PBKDF2-HMAC-SHA256) с привязкой lockout-счётчика к IP клиента.
    /// </summary>
    Task<Result<AppUser>> AuthenticateAsync(string username, string password, string? clientIp, CancellationToken ct = default);

    /// <summary>
    /// Изменяет пароль пользователя с проверкой текущего пароля, сбрасывает MustChangePassword,
    /// обновляет SecurityStamp и безопасно удаляет initial_admin_credentials.txt (для главного администратора).
    /// </summary>
    Task<Result> ChangePasswordAsync(int userId, string currentPassword, string newPassword, CancellationToken ct = default);

    /// <summary>
    /// Возвращает первичный bootstrap-пароль администратора из защищённого файла Data/initial_admin_credentials.txt,
    /// если он ещё существует и пароль не был сменён.
    /// </summary>
    string? TryReadInitialAdminPassword();

    /// <summary>Возвращает пользователя по ID или null.</summary>
    Task<AppUser?> GetUserByIdAsync(int userId, CancellationToken ct = default);

    /// <summary>Возвращает пользователя по логину (регистронезависимо) или null.</summary>
    Task<AppUser?> GetUserByUsernameAsync(string username, CancellationToken ct = default);

    /// <summary>Возвращает список всех пользователей ЦУ.</summary>
    Task<IReadOnlyList<AppUser>> GetAllUsersAsync(CancellationToken ct = default);

    /// <summary>Создаёт нового пользователя с указанной ролью и паролем.</summary>
    Task<Result<AppUser>> CreateUserAsync(
        string username,
        string displayName,
        string password,
        SystemRole role,
        CancellationToken ct = default);

    /// <summary>
    /// Возвращает идентификатор Владельца (главного администратора — самого раннего администратора в таблице Users) или null.
    /// </summary>
    Task<int?> GetPrimaryAdminIdAsync(CancellationToken ct = default);

    /// <summary>
    /// Проверяет пароль Владельца (главного администратора) для подтверждения критических операций (резервное копирование/восстановление).
    /// </summary>
    Task<Result> VerifyPrimaryAdminPasswordAsync(string password, CancellationToken ct = default);

    /// <summary>
    /// Изменяет системную роль пользователя.
    /// Блокирует понижение прав Владельца и последнего активного Администратора.
    /// </summary>
    Task<Result> ChangeUserRoleAsync(int userId, SystemRole newRole, CancellationToken ct = default);

    /// <summary>
    /// Изменяет системную роль пользователя с проверкой прав инициатора.
    /// Блокирует понижение прав Владельца и последнего активного Администратора.
    /// </summary>
    Task<Result> ChangeUserRoleAsync(int userId, SystemRole newRole, int? actingUserId, CancellationToken ct = default);

    /// <summary>Сбрасывает/изменяет пароль пользователя.</summary>
    Task<Result> ResetPasswordAsync(int userId, string newPassword, CancellationToken ct = default);

    /// <summary>
    /// Сбрасывает/изменяет пароль пользователя с проверкой прав инициатора.
    /// Сброс пароля Владельца доступен только самому Владельцу.
    /// </summary>
    Task<Result> ResetPasswordAsync(int userId, string newPassword, int? actingUserId, CancellationToken ct = default);

    /// <summary>
    /// Активирует или блокирует учётную запись пользователя.
    /// Запрещает блокировку Владельца и последнего активного Администратора.
    /// </summary>
    Task<Result> SetUserActiveAsync(int userId, bool isActive, CancellationToken ct = default);

    /// <summary>
    /// Активирует или блокирует учётную запись пользователя с проверкой прав инициатора.
    /// Запрещает блокировку Владельца и последнего активного Администратора.
    /// </summary>
    Task<Result> SetUserActiveAsync(int userId, bool isActive, int? actingUserId, CancellationToken ct = default);

    /// <summary>
    /// Удаляет учётную запись пользователя.
    /// Запрещает удаление Владельца и последнего активного Администратора.
    /// </summary>
    Task<Result> DeleteUserAsync(int userId, int? actingUserId = null, CancellationToken ct = default);
}
