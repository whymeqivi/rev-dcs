namespace DocumentControl.Domain.Enums;

/// <summary>
/// Статус жизненного цикла комплекта документов (State Machine).
/// Переходы: InQueue → Registered → Active → Archived
///                  ↘ Error ↗ (при ошибке воркер переводит в Error,
///                              повторная отправка того же пути сбрасывает в InQueue)
/// </summary>
public enum PackageStatus
{
    /// <summary>Зарегистрирован, ожидает обработки воркером.</summary>
    InQueue = 0,

    /// <summary>Воркер подтвердил существование папки и валидность структуры.</summary>
    Registered = 1,

    /// <summary>Имеется хотя бы одна опубликованная версия.</summary>
    Active = 2,

    /// <summary>Переведен в архив (неактивен).</summary>
    Archived = 3,

    /// <summary>Воркер зафиксировал ошибку (папка недоступна и т.п.).</summary>
    Error = 4
}

/// <summary>
/// Статус физической готовности версии документации.
/// Переходы: Processing → Actual → Obsolete / Canceled
///                      ↘ Error (при сбое штамповки/копирования)
/// </summary>
public enum VersionStatus
{
    /// <summary>Запись создана в БД, воркер еще не обработал.</summary>
    Processing = 0,

    /// <summary>Файл скопирован в Выход, QR-штамп нанесен.</summary>
    Actual = 1,

    /// <summary>Заменена более новой версией, хранится в Выходе как архив.</summary>
    Obsolete = 2,

    /// <summary>Воркер зафиксировал ошибку обработки.</summary>
    Error = 3,

    /// <summary>Отозвана / удалена из производства без авто-замены. Работы запрещены.</summary>
    Canceled = 4
}

/// <summary>
/// Системная роль пользователя Центра Управления (RBAC).
/// </summary>
public enum SystemRole
{
    /// <summary>Гость: только просмотр реестра комплектов и версий.</summary>
    Guest = 0,

    /// <summary>Редактор (Инженер ПТО): регистрация комплектов, выпуск и отзыв версий, примечания, просмотр базовых настроек.</summary>
    Editor = 1,

    /// <summary>Администратор ЦУ: управление пользователями, узлами верификации и прикладными настройками системы (кроме Host-Only параметров конфигуратора).</summary>
    Administrator = 2
}
