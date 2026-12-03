namespace DocumentControl.Application.Security;

/// <summary>
/// Константы ролей и политик авторизации Центра Управления (RBAC).
/// Разграничивает доступ между Гостем, Редактором (Инженером ПТО), Администратором ЦУ
/// и операциями уровня хоста (доступными исключительно через консольный Конфигуратор).
/// </summary>
public static class RbacPolicies
{
    // Имена ролей (Claims / Identity Roles)
    public const string RoleGuest = "Guest";
    public const string RoleEditor = "Editor";
    public const string RoleAdministrator = "Administrator";

    // Политики авторизации (Authorization Policies)

    /// <summary>Доступно всем авторизованным пользователям (Guest, Editor, Administrator): просмотр реестра (/packages).</summary>
    public const string CanViewRegistry = "CanViewRegistry";

    /// <summary>Доступно Редактору и Администратору: регистрация комплектов, выпуск и отзыв версий, редактирование примечаний, мониторинг (/dashboard, /monitor).</summary>
    public const string CanManageDocuments = "CanManageDocuments";

    /// <summary>Доступно Редактору (read-only обзор) и Администратору (полный просмотр): просмотр прикладных настроек системы (/settings).</summary>
    public const string CanViewSettings = "CanViewSettings";

    /// <summary>Доступно ТОЛЬКО Администратору: изменение прикладных настроек (QR-штамп, лимиты воркера, логирование, управление нодами, пользователи) и удаление ошибочных версий.</summary>
    public const string CanAdministerSystem = "CanAdministerSystem";
}
