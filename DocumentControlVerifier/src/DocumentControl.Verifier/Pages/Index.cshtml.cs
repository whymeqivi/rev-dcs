using DocumentControl.Verifier.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DocumentControl.Verifier.Pages;

/// <summary>
/// Page Model для главной страницы поиска чертежа.
///
/// ПАСПОРТ:
/// Назначение: Принять ввод пользователя, провалидировать через DrawingIdParser,
/// при успехе — перенаправить на карточку /v/{id}.
/// При ошибке — вернуть ту же страницу с сообщением.
///
/// РИСКИ:
/// - CWE-601 (Open Redirect): Redirect только на локальный /v/{id}, где id —
///   целое число из DrawingIdParser (не пользовательская строка). Нет редиректа
///   на внешние URL.
/// - CWE-20: входная строка передаётся в DrawingIdParser, который ограничивает
///   длину (20 символов) и принимает только ASCII-цифры с опциональным '#'.
/// - CWE-116 (XSS через ErrorMessage): сообщение об ошибке — жёстко заданная
///   константа, не включает пользовательский ввод. InputValue экранируется
///   Razor автоматически через @Model.InputValue.
/// - POST-Redirect-GET Pattern (PRG): успешная отправка формы всегда
///   завершается редиректом, исключая дублирование запроса при F5.
/// </summary>
[IgnoreAntiforgeryToken]
public sealed class IndexModel : PageModel
{
    public string InputValue { get; private set; } = string.Empty;
    public bool HasError { get; private set; }
    public string ErrorMessage { get; private set; } = string.Empty;

    public void OnGet() { }

    public IActionResult OnPost(string? drawingId)
    {
        // Сохраняем ввод для отображения в поле (Razor экранирует автоматически)
        InputValue = drawingId ?? string.Empty;

        if (!DrawingIdParser.TryParse(drawingId, out int id))
        {
            HasError = true;
            // Намеренно НЕ включаем пользовательский ввод в сообщение об ошибке:
            // исключаем потенциальный XSS и утечку данных в логи через ErrorMessage.
            ErrorMessage = "Неверный формат. Введите положительный номер версии (например: 000045).";
            return Page();
        }

        // PRG: перенаправляем на GET /v/{id}
        // Используем canonical formatted id ("000045") для консистентности URL.
        return RedirectToPage("/V", new { id = DrawingIdParser.FormattedId(id) });
    }
}
