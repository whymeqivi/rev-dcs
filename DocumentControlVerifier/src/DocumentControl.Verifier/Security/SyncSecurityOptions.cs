namespace DocumentControl.Verifier.Security;

/// <summary>
/// Настройки безопасности для Sync API и проверки асимметричных подписей Ed25519.
/// 
/// ПАСПОРТ КЛАССА:
/// Назначение: Модель строго типизированной конфигурации (Options Pattern).
/// Источник данных: appsettings.json, appsettings.Production.json или переменные окружения (DCS_SYNC__*).
/// 
/// ИНВАРИАНТЫ:
/// - RouteToken не должен быть пустым (иначе Kestrel вернёт ошибку при маппинге эндпоинта).
/// - TrustedPublicKeys содержит исключительно публичные ключи ЦУ (RFC 8032 Ed25519, 32 байта).
///   Приватный ключ никогда не появляется в конфигурации Edge-сервера!
/// </summary>
public sealed class SyncSecurityOptions
{
    public const string SectionName = "Sync";

    /// <summary>
    /// Динамический токен маршрута для Stealth-защиты (/api/v1/sync-{RouteToken}).
    /// Предотвращает сканирование стандартных путей злоумышленниками.
    /// </summary>
    public string RouteToken { get; set; } = "sec-default-token";

    /// <summary>
    /// Динамический токен маршрута для эндпоинта Health Check (/api/v1/health-{HealthRouteToken}).
    /// Изолирован от токена синхронизации: запрос к health с RouteToken возвращает 404,
    /// и наоборот.
    /// </summary>
    public string HealthRouteToken { get; set; } = "hlt-default-token";

    /// <summary>
    /// Допустимое расхождение системных часов (UTC) в секундах.
    /// По умолчанию: 300 секунд (5 минут) в соответствии с NTP best-practices.
    /// </summary>
    public int AllowedTimestampSkewSeconds { get; set; } = 300;

    /// <summary>
    /// Список доверенных публичных ключей Ed25519 ЦУ (в формате Hex или Base64).
    /// Поддерживает горячую ротацию ключей: в процессе обновления принимаются
    /// и старый, и новый открытый ключ.
    /// </summary>
    public List<string> TrustedPublicKeys { get; set; } = new();

    /// <summary>
    /// Список разрешённых сетевых хостов для API (семиколон-разделитель: "sync.internal;127.0.0.1;localhost").
    /// Если запрос пришёл с внешнего домена публичного UI, возвращается 404 (Dual AllowedHosts).
    /// </summary>
    public string ApiAllowedHosts { get; set; } = "127.0.0.1;localhost;sync.internal";
}
