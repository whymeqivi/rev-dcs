using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DocumentControl.Verifier.Pages;

/// <summary>
/// Page Model карточки версии чертежа.
///
/// ПАСПОРТ:
/// Назначение: По route-параметру {id} из URL /v/{id} найти запись в реестре
/// и отобразить карточку с полным статусом версии.
///
/// Поддерживаемые форматы URL:
///   /v/000045  — 6-значный канонический
///   /v/45      — без ведущих нулей (нормализуется парсером)
///   /v/45abc   — отклонить → 400 Bad Request
///
/// РИСКИ:
/// - CWE-20 (Input Validation): параметр {id} приходит из URL и может содержать
///   произвольные символы. DrawingIdParser отклоняет всё, кроме ASCII-цифр.
///
/// - CWE-200 (Information Exposure): страница 404 показывает только номер
///   чертежа (RequestedId), а не внутренние пути, SQL-ошибки или stack trace.
///   PageModel никогда не бросает необработанных исключений наружу — только
///   возвращает Page() или NotFound().
///
/// - Enumeration Attack (CWE-200): злоумышленник (ffuf) может перебирать
///   /v/000001 ... /v/999999, наблюдая 404 vs 200.
///   ОЦЕНКА: данные публичны по природе (прораб должен знать статус любого
///   чертежа). Rate limiting — этап 7-8.
///   Negative cache (10 сек) в VerificationRepository снижает нагрузку на SQLite
///   при брутфорсе.
///
/// - Cache TOCTOU: между кэшем и реальным состоянием ≤60 сек задержка.
///   Для строительной документации — приемлемо (аннулирование занимает часы).
///
/// - XSS: все поля модели (PackageName, RawSourceName, Note) экранируются
///   Razor автоматически через @Model.Result.*. Явный Html.Raw не используется.
/// </summary>
public sealed class VModel : PageModel
{
    private readonly IVerificationRepository _repository;
    private readonly ILogger<VModel> _logger;

    /// <summary>Результат поиска. null = не найдено (404).</summary>
    public VerificationResult? Result { get; private set; }

    /// <summary>
    /// Запрошенный идентификатор для отображения в сообщении 404.
    /// Всегда отформатированный (6 цифр) или исходная строка при невалидном вводе.
    /// </summary>
    public string RequestedId { get; private set; } = string.Empty;

    public VModel(IVerificationRepository repository, ILogger<VModel> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public async Task<IActionResult> OnGetAsync(string id, CancellationToken ct = default)
    {
        // Шаг 1: Валидация и нормализация входного id
        if (!DrawingIdParser.TryParse(id, out int parsedId))
        {
            // Невалидный ввод — 400 Bad Request, не 404.
            // Это отличает "неверный формат" от "не найдено в реестре".
            // Злоумышленник, пробующий /v/../../etc/passwd, получит 400 без информации.
            _logger.LogWarning("Invalid drawing id requested: '{Id}'", id);
            return BadRequest("Неверный формат номера версии.");
        }

        RequestedId = DrawingIdParser.FormattedId(parsedId);

        // Шаг 2: Поиск в реестре (с кэшированием)
        Result = await _repository.GetByIdAsync(parsedId, ct);

        if (Result is null)
        {
            // Явный NotFound: устанавливаем HTTP 404 для корректной индексации
            // (хотя noindex стоит в meta, CDN/прокси могут кэшировать по статусу).
            Response.StatusCode = StatusCodes.Status404NotFound;
        }

        // Всегда возвращаем Page() — шаблон сам решает что рисовать (404 или карточку).
        // Это принципиально важно: мы НЕ вызываем NotFound(), чтобы иметь
        // кастомную страницу с брендингом и ссылкой "проверить другой номер".
        return Page();
    }
}
