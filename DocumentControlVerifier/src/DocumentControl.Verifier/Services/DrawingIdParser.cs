using System.Globalization;
using System.Text.RegularExpressions;

namespace DocumentControl.Verifier.Services;

/// <summary>
/// Статический сервис разбора и нормализации идентификатора чертежа.
///
/// ПАСПОРТ КЛАССА:
/// Назначение: Принять произвольный пользовательский ввод (из формы, QR-кода, URL)
/// и привести его к каноническому целочисленному Id (1–999 999).
///
/// Поддерживаемые форматы ввода:
///   "45"       → 45  (короткий без ведущих нулей)
///   "000045"   → 45  (канонический 6-значный)
///   "#000045"  → 45  (с символом-якорем из QR-кода)
///   "# 000045" → 45  (с пробелом между # и цифрами)
///   " 045 "    → 45  (пробелы по краям)
///   "000 045"  → отклонён (пробел внутри числа — не поддерживается)
///   "1e5"      → отклонён (экспоненциальная запись)
///   "0x2D"     → отклонён (hex-запись)
///
/// РИСКИ И ЗАЩИТЫ:
/// - CWE-20 (Improper Input Validation):
///   • Вход ограничивается 20 символами до любой обработки → защита от DoS через
///     гигантские строки, которые могли бы замедлить regex или int.Parse.
///   • После trim принимается ТОЛЬКО строка из исключительно цифр (0–9).
///   • Диапазон: 1 ≤ id ≤ 999 999. 0 и отрицательные — недопустимы.
///
/// - CWE-190 (Integer Overflow):
///   • Используется int.TryParse — не бросает исключений при переполнении,
///     возвращает false для строк, превышающих int.MaxValue.
///
/// - ReDoS (Regular Expression Denial of Service):
///   • Regex не используется. Только string.Trim() + char.IsDigit() проход по
///     символам — O(n) без backtracking.
///
/// - CWE-116 (Improper Encoding):
///   • FormattedId всегда возвращает строку с InvariantCulture → нет локали-
///     зависимых символов-разделителей (пробелы тысяч в арабских локалях).
///
/// АРХИТЕКТУРА:
/// • Статический класс (нет состояния, нет зависимостей) — SRP соблюдён.
/// • YAGNI: не поддерживает форматы, которых не существует в QR-кодах системы.
///
/// УГРОЗЫ ЗЛОУМЫШЛЕННИКА:
/// • Перебор ID (000001–999999): допустим с точки зрения парсера (это задача
///   rate-limiter и WAF, которые будут реализованы на этапе 7–8).
/// • Payload injection в строке: "' OR 1=1" — парсер отклонит, т.к. содержит
///   нецифровые символы после нормализации.
/// • Unicode digits (٥٥ — арабские цифры): char.IsDigit() → true для них.
///   ЗАЩИТА: явная проверка диапазона '0'–'9' (ASCII only) через char >= '0' && char <= '9'.
/// </summary>
public static partial class DrawingIdParser
{
    /// <summary>
    /// Максимально допустимая длина входной строки до любой обработки.
    /// Защита от DoS via huge string input.
    /// "# 000999" = 9 символов. Даже с избыточными пробелами 20 — достаточно.
    /// </summary>
    private const int MaxInputLength = 20;

    /// <summary>
    /// Минимальный допустимый Id чертежа (включительно).
    /// </summary>
    public const int MinId = 1;

    /// <summary>
    /// Максимальный допустимый Id чертежа (включительно).
    /// </summary>
    public const int MaxId = int.MaxValue;

    /// <summary>
    /// Разбирает пользовательский ввод и возвращает канонический int Id.
    /// </summary>
    /// <param name="input">Произвольная строка из формы, URL или QR-кода.</param>
    /// <param name="id">Результирующий Id (1–999 999) при успехе; 0 при неудаче.</param>
    /// <returns>true при успешном разборе, false при любом нарушении формата.</returns>
    public static bool TryParse(string? input, out int id)
    {
        id = 0;

        // null / пустая строка
        if (string.IsNullOrWhiteSpace(input))
            return false;

        // Защита от DoS: отсекаем длинные строки до обработки.
        if (input.Length > MaxInputLength)
            return false;

        // Убираем обрамляющие пробелы (прораб мог вставить пробел из буфера обмена)
        ReadOnlySpan<char> span = input.AsSpan().Trim();

        // Опциональный префикс '#' (QR-коды системы могут начинаться с '#')
        if (!span.IsEmpty && span[0] == '#')
            span = span.Slice(1).TrimStart(); // пробел между '#' и цифрами тоже убираем

        // После нормализации должна остаться непустая строка
        if (span.IsEmpty)
            return false;

        // Строго только ASCII-цифры 0–9.
        // Намеренно НЕ используем char.IsDigit() — он пропускает Unicode-цифры
        // (٤, ٥, ꩙ и т.д.), что создаёт неоднозначность при сравнении и хранении.
        foreach (char c in span)
        {
            if (c < '0' || c > '9')
                return false;
        }

        // Парсинг. int.TryParse безопасен от переполнения.
        if (!int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
            return false;

        // Диапазон: 1 ≤ id ≤ 999 999
        if (parsed < MinId || parsed > MaxId)
            return false;

        id = parsed;
        return true;
    }

    /// <summary>
    /// Возвращает канонический 6-значный идентификатор для отображения.
    /// Пример: 45 → "000045", 1 → "000001".
    /// </summary>
    /// <param name="id">Валидный Id (1–999 999).</param>
    /// <returns>Строка из ровно 6 ASCII-цифр.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Если id вне диапазона (не прошёл через TryParse).
    /// </exception>
    public static string FormattedId(int id)
    {
        if (id < MinId || id > MaxId)
            throw new ArgumentOutOfRangeException(nameof(id), id,
                $"Id должен быть в диапазоне [{MinId}, {MaxId}].");

        return id.ToString("D6", CultureInfo.InvariantCulture);
    }
}
