namespace DocumentControl.Web.Pages.Dashboard;

using System.Text.Json.Serialization;
using DocumentControl.Application.DTOs;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

[Authorize(Policy = RbacPolicies.CanManageDocuments)]
public class IndexModel : PageModel
{
    private readonly IPackageService _packageService;
    private readonly IBatchRegistrationService _batchService;
    private readonly IChangeTrackingService _tracker;
    private readonly IOptionsMonitor<StorageOptions> _storageOptions;
    private readonly IOptionsMonitor<FileMonitorOptions> _monitorOptions;
    private readonly IUserActionAuditService? _auditService;

    public StorageOptions StorageOptions => _storageOptions.CurrentValue;
    public FileMonitorOptions FileMonitorOptions => _monitorOptions.CurrentValue;

    public IndexModel(
        IPackageService packageService,
        IBatchRegistrationService batchService,
        IChangeTrackingService tracker,
        IOptionsMonitor<StorageOptions> storageOptions,
        IOptionsMonitor<FileMonitorOptions> monitorOptions,
        IUserActionAuditService? auditService = null)
    {
        _packageService = packageService;
        _batchService = batchService;
        _tracker = tracker;
        _storageOptions = storageOptions;
        _monitorOptions = monitorOptions;
        _auditService = auditService;
    }

    public DashboardStatsDto Stats { get; private set; } = null!;
    public IReadOnlyList<FileChangeEvent> RecentChanges { get; private set; } = [];

    // Form binding
    [BindProperty] public string FolderPath { get; set; } = string.Empty;
    [BindProperty] public string? PackageNote { get; set; }
    [BindProperty] public string VersionPath { get; set; } = string.Empty;
    [BindProperty] public string? VersionNote { get; set; }

    // Feedback messages via TempData (preserves messages across Post-Redirect-Get pattern)
    [TempData] public string? SuccessMessage { get; set; }
    [TempData] public string? ErrorMessage { get; set; }
    [TempData] public string? SuccessMessageVersion { get; set; }
    [TempData] public string? ErrorMessageVersion { get; set; }

    public async Task OnGetAsync()
    {
        Stats = await _packageService.GetStatsAsync();
        RecentChanges = _tracker.GetRecentChanges();
    }

    public async Task<IActionResult> OnGetStatsAsync()
    {
        var stats = await _packageService.GetStatsAsync();
        return new JsonResult(stats);
    }

    public async Task<IActionResult> OnPostRegisterAsync()
    {
        if (string.IsNullOrWhiteSpace(FolderPath))
        {
            ErrorMessage = "Путь к папке не может быть пустым.";
            await LogUserActionAsync("RegisterPackage", target: null, details: ErrorMessage, success: false);
            return RedirectToPage();
        }

        string trimmedPath = FolderPath.Trim();
        string? trimmedNote = PackageNote?.Trim();

        var result = await _packageService.RegisterOrRetryAsync(trimmedPath, trimmedNote);

        if (result.IsSuccess)
            SuccessMessage = "Запрос на регистрацию принят. Воркер обработает папку в течение нескольких секунд.";
        else
            ErrorMessage = result.Error;

        await LogUserActionAsync(
            action: "RegisterPackage",
            target: trimmedPath,
            details: result.IsSuccess
                ? (string.IsNullOrWhiteSpace(trimmedNote) ? "Комплект отправлен в очередь регистрации" : trimmedNote)
                : result.Error,
            success: result.IsSuccess);

        // Post-Redirect-Get: prevents accidental duplicate registration on page reload (F5)
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPublishVersionAsync(
        [FromServices] IVersionService versionService)
    {
        if (string.IsNullOrWhiteSpace(VersionPath))
        {
            ErrorMessageVersion = "Путь к файлу/папке версии не может быть пустым.";
            await LogUserActionAsync("RegisterVersion", target: null, details: ErrorMessageVersion, success: false);
            return RedirectToPage();
        }

        string trimmedPath = VersionPath.Trim();
        string? trimmedNote = VersionNote?.Trim();

        var result = await versionService.RegisterNewVersionAsync(trimmedPath, trimmedNote);

        if (result.IsSuccess)
            SuccessMessageVersion = "Версия поставлена в очередь. Воркер обработает её в течение нескольких секунд.";
        else
            ErrorMessageVersion = result.Error;

        await LogUserActionAsync(
            action: "RegisterVersion",
            target: trimmedPath,
            details: result.IsSuccess
                ? (string.IsNullOrWhiteSpace(trimmedNote) ? "Версия поставлена в очередь публикации" : trimmedNote)
                : result.Error,
            success: result.IsSuccess);

        // Post-Redirect-Get: prevents accidental duplicate version registration on page reload (F5)
        return RedirectToPage();
    }

    /// <summary>
    /// AJAX POST: возвращает предварительный просмотр пакетной операции в формате JSON.
    /// Не выполняет никаких изменений — только анализирует и возвращает прогноз.
    /// </summary>
    public async Task<IActionResult> OnPostBatchPreviewAsync(
        [FromBody] BatchAjaxRequest request,
        CancellationToken ct)
    {
        if (request?.Items is not { Count: > 0 })
            return BadRequest(new { error = "Список задач не может быть пустым." });

        var items = request.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.FullPath))
            .Select(i => new BatchRequestItem(i.FullPath.Trim(), (BatchActionType)i.Action))
            .ToList();

        if (items.Count == 0)
            return BadRequest(new { error = "Нет допустимых элементов для обработки." });

        var result = await _batchService.PreviewAsync(items, ct);
        return new JsonResult(result);
    }

    /// <summary>
    /// AJAX POST: ставит подтверждённые элементы пакетной операции в очередь воркера.
    /// </summary>
    public async Task<IActionResult> OnPostBatchConfirmAsync(
        [FromBody] BatchAjaxRequest request,
        CancellationToken ct)
    {
        if (request?.Items is not { Count: > 0 })
            return BadRequest(new { error = "Список задач не может быть пустым." });

        var items = request.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.FullPath))
            .Select(i => new BatchRequestItem(i.FullPath.Trim(), (BatchActionType)i.Action))
            .ToList();

        if (items.Count == 0)
            return BadRequest(new { error = "Нет допустимых элементов для обработки." });

        var result = await _batchService.QueueAsync(items, ct);

        string batchTarget = items.Count == 1
            ? items[0].FullPath
            : $"{Path.GetDirectoryName(items[0].FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? items[0].FullPath} ({items.Count} элем.)";

        string batchDetails = $"В очереди: {result.QueuedCount}, пропущено/ошибок: {result.SkippedCount}";
        if (result.Messages.Count > 0)
        {
            batchDetails += $" ({result.Messages[0]})";
        }

        await LogUserActionAsync(
            action: "BatchRegister",
            target: batchTarget,
            details: batchDetails,
            success: result.QueuedCount > 0 || result.SkippedCount == 0,
            ct: ct);

        return new JsonResult(result);
    }

    private async Task LogUserActionAsync(
        string action,
        string? target,
        string? details,
        bool success,
        CancellationToken ct = default)
    {
        if (_auditService is null)
            return;

        await _auditService.LogAsync(
            User?.Identity?.Name ?? "Unknown",
            User?.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? RbacPolicies.RoleEditor,
            action,
            target: target,
            details: details,
            ipAddress: HttpContext?.Connection?.RemoteIpAddress?.ToString(),
            success: success,
            ct: ct);
    }
}

// AJAX DTOs (только для этого слоя, не раскрываются наружу)

/// <summary>
/// Входящий JSON-запрос для пакетных AJAX-обработчиков страницы Dashboard.
/// </summary>
public sealed class BatchAjaxRequest
{
    public List<BatchAjaxItem> Items { get; set; } = [];
}

public sealed class BatchAjaxItem
{
    public string FullPath { get; set; } = string.Empty;

    /// <summary>0 = RegisterPackage, 1 = AddVersion</summary>
    public int Action { get; set; }
}
