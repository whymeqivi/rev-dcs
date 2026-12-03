using System.Globalization;
using DocumentControl.Verifier.Services;
using Xunit;

namespace DocumentControl.Verifier.Tests.Services;

/// <summary>
/// Unit-тесты для DrawingIdParser.
///
/// ПАСПОРТ:
/// Назначение: Верификация всех допустимых и недопустимых форматов входных данных.
/// Охватывает: валидные пути, граничные значения, атаки злоумышленника,
///             Unicode-уловки, переполнение, path-traversal через строки.
///
/// Категории тестов:
/// 1. Valid_Formats  — успешный разбор корректных вводов
/// 2. Invalid_Formats — отклонение некорректных вводов
/// 3. Boundary_Values — граничные значения диапазона [1, 999 999]
/// 4. AttackerInputs  — специально сформированные вредоносные строки
/// 5. FormattedId     — корректность форматирования вывода
/// </summary>
public sealed class DrawingIdParserTests
{
    // ================================================================
    // 1. VALID FORMATS — ожидаем true + правильный Id
    // ================================================================

    [Theory]
    [InlineData("45",       45)]
    [InlineData("000045",   45)]
    [InlineData("#000045",  45)]
    [InlineData("# 000045", 45)]   // пробел между # и числом
    [InlineData(" # 45",   45)]   // пробел ДО '#' — тоже допустим (copy-paste из буфера)
    [InlineData(" 045 ",    45)]   // пробелы по краям
    [InlineData("1",        1)]    // минимальный Id
    [InlineData("999999",   999999)]
    [InlineData("1000000",  1000000)] // 7-значный Id (> 999999)
    [InlineData("9999999",  9999999)]
    [InlineData("2147483647", int.MaxValue)] // максимальный Id (int.MaxValue)
    [InlineData("000001",   1)]
    [InlineData("#1",       1)]
    [InlineData("# 1",      1)]
    [InlineData("100000",   100000)]
    public void TryParse_ValidInput_ReturnsTrueAndCorrectId(string input, int expectedId)
    {
        bool result = DrawingIdParser.TryParse(input, out int id);

        Assert.True(result, $"TryParse должен вернуть true для ввода: '{input}'");
        Assert.Equal(expectedId, id);
    }

    // ================================================================
    // 2. INVALID FORMATS — ожидаем false + id == 0
    // ================================================================

    [Theory]
    [InlineData(null)]               // null
    [InlineData("")]                 // пустая строка
    [InlineData("   ")]              // только пробелы
    [InlineData("#")]                // только решётка
    [InlineData("# ")]               // решётка с пробелом, без цифр
    [InlineData("abc")]              // буквы
    [InlineData("12.5")]             // дробное число
    [InlineData("1e5")]              // экспоненциальная запись
    [InlineData("0x2D")]             // hex-запись
    [InlineData("12 34")]            // пробел внутри числа
    [InlineData("-1")]               // отрицательное
    [InlineData("-000001")]          // отрицательное с нулями
    [InlineData("0")]                // ноль (ниже MinId=1)
    [InlineData("2147483648")]       // int.MaxValue + 1 (overflow)
    [InlineData("99999999999")]      // long-уровень (overflow)
    [InlineData("123abc")]           // цифры + буквы
    [InlineData("##45")]             // двойная решётка
    // Примечание: " # 45" (пробел перед '#') — ДОПУСТИМ: Trim() убирает пробел,
    // результат идентичен "# 45". Это защита от ошибки пользователя (copy-paste).
    public void TryParse_InvalidInput_ReturnsFalseAndZeroId(string? input)
    {
        bool result = DrawingIdParser.TryParse(input, out int id);

        Assert.False(result, $"TryParse должен вернуть false для ввода: '{input}'");
        Assert.Equal(0, id);
    }

    // ================================================================
    // 3. BOUNDARY VALUES — граничные значения [1, 999 999]
    // ================================================================

    [Fact]
    public void TryParse_MinId_ReturnsTrue()
    {
        bool result = DrawingIdParser.TryParse("1", out int id);
        Assert.True(result);
        Assert.Equal(1, id);
    }

    [Fact]
    public void TryParse_MaxId_ReturnsTrue()
    {
        bool result = DrawingIdParser.TryParse("999999", out int id);
        Assert.True(result);
        Assert.Equal(999_999, id);
    }

    [Fact]
    public void TryParse_ZeroId_ReturnsFalse()
    {
        bool result = DrawingIdParser.TryParse("0", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_OneAboveSixDigits_ReturnsTrue()
    {
        bool result = DrawingIdParser.TryParse("1000000", out int id);
        Assert.True(result);
        Assert.Equal(1_000_000, id);
    }

    [Fact]
    public void TryParse_IntMaxValue_ReturnsTrue()
    {
        // int.MaxValue = 2 147 483 647 — максимальный поддерживаемый Id
        bool result = DrawingIdParser.TryParse(int.MaxValue.ToString(CultureInfo.InvariantCulture), out int id);
        Assert.True(result);
        Assert.Equal(int.MaxValue, id);
    }

    // ================================================================
    // 4. ATTACKER INPUTS — смоделированные вредоносные строки
    // ================================================================

    [Fact]
    public void TryParse_SqlInjectionPayload_ReturnsFalse()
    {
        // Имитация попытки SQL-инъекции через поле ввода номера чертежа
        bool result = DrawingIdParser.TryParse("' OR 1=1--", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_PathTraversalInString_ReturnsFalse()
    {
        bool result = DrawingIdParser.TryParse("../../../etc/passwd", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_XssPayload_ReturnsFalse()
    {
        bool result = DrawingIdParser.TryParse("<script>alert(1)</script>", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_UnicodeArabicDigits_ReturnsFalse()
    {
        // ٤٥ = арабские цифры "45". char.IsDigit() вернул бы true,
        // но наш парсер явно проверяет диапазон '0'–'9' (ASCII only).
        // Это защита от подмены Unicode-digits для обхода валидации.
        bool result = DrawingIdParser.TryParse("٤٥", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_StringExceedingMaxLength_ReturnsFalse()
    {
        // Строка длиной 21 символ — превышает MaxInputLength (20).
        // Защита от DoS через длинные входы.
        string longInput = new string('1', 21);
        bool result = DrawingIdParser.TryParse(longInput, out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_ExactlyAtMaxLength_ParsedCorrectly()
    {
        // Строка ровно 20 символов — на границе ограничения.
        // "00000000000000000045" — 20 символов, числовое значение 45.
        string input = "00000000000000000045"; // 20 chars
        Assert.Equal(20, input.Length); // sanity check длины теста

        bool result = DrawingIdParser.TryParse(input, out int id);
        // Значение 45 входит в диапазон 1–999999, но строка длиной 20 допустима.
        Assert.True(result);
        Assert.Equal(45, id);
    }

    [Fact]
    public void TryParse_NullTerminatorInString_ReturnsFalse()
    {
        // Строка с нулевым байтом — потенциальный вектор атаки
        // на парсеры, которые используют C-стиль null-terminated strings.
        bool result = DrawingIdParser.TryParse("45\0evil", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    [Fact]
    public void TryParse_WhitespaceOnlyAfterHash_ReturnsFalse()
    {
        bool result = DrawingIdParser.TryParse("#   ", out int id);
        Assert.False(result);
        Assert.Equal(0, id);
    }

    // ================================================================
    // 5. FormattedId — корректность форматирования
    // ================================================================

    [Theory]
    [InlineData(1,          "000001")]
    [InlineData(45,         "000045")]
    [InlineData(1000,       "001000")]
    [InlineData(999999,     "999999")]
    [InlineData(1000000,    "1000000")]
    [InlineData(2147483647, "2147483647")]
    public void FormattedId_ValidId_ReturnsCorrectString(int id, string expected)
    {
        string result = DrawingIdParser.FormattedId(id);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void FormattedId_Zero_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DrawingIdParser.FormattedId(0));
    }

    [Fact]
    public void FormattedId_Negative_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DrawingIdParser.FormattedId(-1));
    }

    [Fact]
    public void FormattedId_AboveSixDigits_FormatsWithoutTruncation()
    {
        Assert.Equal("1000000", DrawingIdParser.FormattedId(1_000_000));
    }

    [Fact]
    public void FormattedId_ResultAlwaysSixChars()
    {
        // Инвариант: FormattedId ВСЕГДА возвращает строку ровно из 6 символов.
        for (int id = 1; id <= 999_999; id += 12345)
        {
            string formatted = DrawingIdParser.FormattedId(id);
            Assert.Equal(6, formatted.Length);
        }
    }

    // ================================================================
    // 6. ROUNDTRIP — TryParse(FormattedId(x)) == x
    // ================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    [InlineData(1000)]
    [InlineData(999999)]
    public void Roundtrip_FormattedIdThenTryParse_YieldsOriginalId(int originalId)
    {
        string formatted = DrawingIdParser.FormattedId(originalId);
        bool success = DrawingIdParser.TryParse(formatted, out int parsedId);

        Assert.True(success);
        Assert.Equal(originalId, parsedId);
    }
}
