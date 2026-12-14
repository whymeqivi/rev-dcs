using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DocumentControl.Verifier.Pages;

/// <summary>
/// Page Model для страницы ошибки (/error).
///
/// ПАСПОРТ:
/// Назначение: Перехват необработанных исключений в Production через
/// UseExceptionHandler("/Error"). Намеренно не раскрывает детали ошибки
/// пользователю (CWE-209 Information Exposure Through Error Messages).
///
/// РИСКИ:
/// - CWE-209: stack trace, connection strings, internal paths — НИКОГДА
///   не включаются в ответ. Только generic-сообщение.
/// - Трассировка запроса доступна через ILogger на сервере (не клиенту).
/// </summary>
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
[IgnoreAntiforgeryToken]
public sealed class ErrorModel : PageModel
{
    public void OnGet() { }
}
