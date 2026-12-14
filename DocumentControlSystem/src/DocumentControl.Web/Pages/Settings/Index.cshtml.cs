namespace DocumentControl.Web.Pages.Settings;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Enums;
using DocumentControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

[Authorize(Policy = RbacPolicies.CanViewSettings)]
public class IndexModel : PageModel
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true
    };

    private readonly IOptionsSnapshot<SecurityOptions> _securityOptions;
    private readonly IOptionsSnapshot<FileMonitorOptions> _fileMonitorOptions;
    private readonly IOptionsSnapshot<WorkerOptions> _workerOptions;
    private readonly IOptionsSnapshot<StorageOptions> _storageOptions;
    private readonly IOptionsSnapshot<StampOptions> _stampOptions;
    private readonly IOptionsSnapshot<VerifierNodesOptions> _nodesOptions;
    private readonly IApplicationDbContext _db;
    private readonly IConfiguration _config;
    private readonly IBackupService _backupService;
    private readonly IUserAuthService _userAuthService;
    private readonly INodeSyncService _nodeSyncService;
    private readonly IBackgroundResyncService? _backgroundResyncService;
    private readonly IOptionsSnapshot<UserActionsLogOptions>? _userActionsLogOptions;
    private readonly IUserActionAuditService? _auditService;
    private readonly INodeHealthMonitorService? _nodeHealthMonitor;

    public IndexModel(
        IOptionsSnapshot<SecurityOptions> securityOptions,
        IOptionsSnapshot<FileMonitorOptions> fileMonitorOptions,
        IOptionsSnapshot<WorkerOptions> workerOptions,
        IOptionsSnapshot<StorageOptions> storageOptions,
        IOptionsSnapshot<StampOptions> stampOptions,
        IOptionsSnapshot<VerifierNodesOptions> nodesOptions,
        IApplicationDbContext db,
        IConfiguration config,
        IBackupService backupService,
        IUserAuthService userAuthService,
        INodeSyncService nodeSyncService,
        IOptionsSnapshot<UserActionsLogOptions>? userActionsLogOptions = null,
        IUserActionAuditService? auditService = null,
        IBackgroundResyncService? backgroundResyncService = null,
        INodeHealthMonitorService? nodeHealthMonitor = null)
    {
        _securityOptions = securityOptions;
        _fileMonitorOptions = fileMonitorOptions;
        _workerOptions = workerOptions;
        _storageOptions = storageOptions;
        _stampOptions = stampOptions;
        _nodesOptions = nodesOptions;
        _db = db;
        _config = config;
        _backupService = backupService;
        _userAuthService = userAuthService;
        _nodeSyncService = nodeSyncService;
        _userActionsLogOptions = userActionsLogOptions;
        _auditService = auditService;
        _backgroundResyncService = backgroundResyncService;
        _nodeHealthMonitor = nodeHealthMonitor;
    }

    public bool IsAdmin => User.IsInRole(RbacPolicies.RoleAdministrator);

    public int? CurrentUserId =>
        int.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out int id)
            ? id
            : null;

    public int? PrimaryAdminId { get; private set; }

    public bool IsPrimaryAdmin =>
        CurrentUserId.HasValue && PrimaryAdminId.HasValue && CurrentUserId.Value == PrimaryAdminId.Value;

    private string CurrentUser => User.Identity?.Name ?? "Unknown";
    private string CurrentRole => User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? (IsAdmin ? RbacPolicies.RoleAdministrator : RbacPolicies.RoleEditor);
    private string? ClientIp => HttpContext?.Connection?.RemoteIpAddress?.ToString();

    public SecurityOptions Security { get; private set; } = new();
    public FileMonitorOptions FileMonitor { get; private set; } = new();
    public WorkerOptions Worker { get; private set; } = new();
    public StorageOptions Storage { get; private set; } = new();
    public StampOptions Stamp { get; private set; } = new();
    public UserActionsLogOptions UserActionsLog { get; private set; } = new();
    public IReadOnlyList<VerifierNodeConfig> Nodes { get; private set; } = [];
    public IReadOnlyDictionary<string, ResyncNodeStatus> ResyncStatuses { get; private set; } =
        new Dictionary<string, ResyncNodeStatus>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, NodeHealthItem> NodeHealthById { get; private set; } =
        new Dictionary<string, NodeHealthItem>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<BackupArchiveInfo> Backups { get; private set; } = [];
    public IReadOnlyList<AppUser> Users { get; private set; } = [];

    public string DatabasePath { get; private set; } = string.Empty;
    public string PrivateKeyPath { get; private set; } = string.Empty;
    public string ConfiguredUrls { get; private set; } = string.Empty;
    public string DefaultLogLevel { get; private set; } = "Information";
    public int PackagesCount { get; private set; }
    public int VersionsCount { get; private set; }
    public string MachineName => IsAdmin ? Environment.MachineName : string.Empty;
    public string BackupDirectory => IsAdmin ? _backupService.BackupDirectory : string.Empty;

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public string? ErrorMessage { get; set; }

    public string EffectiveSourceRoot =>
        !string.IsNullOrWhiteSpace(Storage?.SourceRoot)
            ? Storage.SourceRoot
            : (FileMonitor?.WatchPath ?? string.Empty);

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadPageDataAsync(ct);
    }

    public IActionResult OnGetResyncStatusAsync()
    {
        if (!IsAdmin)
            return Forbid();

        var statuses = _backgroundResyncService?.GetAllStatuses() ?? Array.Empty<ResyncNodeStatus>();
        return new JsonResult(statuses);
    }

    // 1. Сохранение настроек QR-штампа (ТОЛЬКО Administrator)
    public async Task<IActionResult> OnPostSaveStampAsync(
        StampPositioningMode positioningMode,
        QrBadgeType badgeType,
        string? badgeText,
        float maxQrSizeMm,
        float minQrSizeMm,
        string? eccLevel,
        StampTargetPages targetPages,
        string? pageRange,
        string? verificationBaseUrl,
        float offsetXMm,
        float offsetYMm,
        float manualA4X,
        float manualA4Y,
        CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        try
        {
            float clampedMaxQr = Math.Clamp(maxQrSizeMm, 8.0f, 50.0f);
            float clampedMinQr = Math.Clamp(minQrSizeMm, 8.0f, clampedMaxQr);
            string cleanEcc = (eccLevel ?? "H").Trim().ToUpperInvariant();
            if (cleanEcc is not ("L" or "M" or "Q" or "H"))
                cleanEcc = "H";

            string cleanBadgeText = string.IsNullOrWhiteSpace(badgeText) ? "DCS" : badgeText.Trim();
            if (cleanBadgeText.Length > 20)
                cleanBadgeText = cleanBadgeText[..20];

            string cleanRange = string.IsNullOrWhiteSpace(pageRange) ? "1-All" : pageRange.Trim();
            string cleanBaseUrl = (verificationBaseUrl ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cleanBaseUrl))
            {
                if (!Uri.TryCreate(cleanBaseUrl, UriKind.Absolute, out var parsedBaseUri) ||
                    (parsedBaseUri.Scheme != Uri.UriSchemeHttp && parsedBaseUri.Scheme != Uri.UriSchemeHttps))
                {
                    ErrorMessage = "Базовый URL верификации должен начинаться с http:// или https://.";
                    return Redirect("/settings#stamp");
                }
            }

            var configPaths = ResolveAppSettingsPaths();
            int updatedCount = 0;

            foreach (string path in configPaths)
            {
                if (!System.IO.File.Exists(path))
                    continue;

                string rawJson = await System.IO.File.ReadAllTextAsync(path, Encoding.UTF8, ct);
                var root = JsonNode.Parse(rawJson)?.AsObject() ?? new JsonObject();

                var stampObj = root["StampOptions"]?.AsObject() ?? new JsonObject();
                stampObj["PositioningMode"] = positioningMode.ToString();
                stampObj["BadgeType"] = badgeType.ToString();
                stampObj["BadgeText"] = cleanBadgeText;
                stampObj["MaxQrSizeMm"] = Math.Round(clampedMaxQr, 1);
                stampObj["MinQrSizeMm"] = Math.Round(clampedMinQr, 1);
                stampObj["QrSizeMm"] = Math.Round(clampedMaxQr, 1);
                stampObj["EccLevel"] = cleanEcc;
                stampObj["TargetPages"] = targetPages.ToString();
                stampObj["PageRange"] = cleanRange;
                stampObj["VerificationBaseUrl"] = cleanBaseUrl;
                stampObj["OffsetXMm"] = Math.Round(offsetXMm, 1);
                stampObj["OffsetYMm"] = Math.Round(offsetYMm, 1);
                stampObj["ManualA4X"] = Math.Round(manualA4X, 1);
                stampObj["ManualA4Y"] = Math.Round(manualA4Y, 1);
                root["StampOptions"] = stampObj;

                string updatedJson = root.ToJsonString(JsonWriteOptions);
                await System.IO.File.WriteAllTextAsync(path, updatedJson, Encoding.UTF8, ct);
                updatedCount++;
            }

            (_config as IConfigurationRoot)?.Reload();

            if (_auditService != null)
            {
                await _auditService.LogAsync(
                    CurrentUser, CurrentRole, "SaveStampSettings",
                    details: $"URL: {cleanBaseUrl}, Бейдж: {cleanBadgeText}, Режим: {positioningMode}",
                    ipAddress: ClientIp, ct: ct);
            }

            StatusMessage = $"Параметры QR-штампа и ссылки верификации успешно сохранены (обновлено конфигураций: {updatedCount}). Изменения применены на лету.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Ошибка сохранения настроек QR-штампа: {ex.Message}";
        }

        return Redirect("/settings#stamp");
    }

    // 1.1 Сохранение параметров воркера и логирования (Administrator)
    public async Task<IActionResult> OnPostSaveWorkerAsync(
        int pollingIntervalMs,
        int errorTtlHours,
        int maxPackageSizeMb,
        int maxVersionSizeMb,
        string? logLevel,
        CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        try
        {
            int clampedPoll = Math.Clamp(pollingIntervalMs, 250, 60_000);
            int clampedTtl = Math.Clamp(errorTtlHours, 1, 720);
            int clampedPkgMb = Math.Clamp(maxPackageSizeMb, 0, 10_000);
            int clampedVerMb = Math.Clamp(maxVersionSizeMb, 0, 10_000);
            string cleanLogLevel = (logLevel ?? "Information").Trim();
            if (cleanLogLevel is not ("Debug" or "Information" or "Warning" or "Error"))
                cleanLogLevel = "Information";

            var configPaths = ResolveAppSettingsPaths();
            int updatedCount = 0;

            foreach (string path in configPaths)
            {
                if (!System.IO.File.Exists(path))
                    continue;

                string rawJson = await System.IO.File.ReadAllTextAsync(path, Encoding.UTF8, ct);
                var root = JsonNode.Parse(rawJson)?.AsObject() ?? new JsonObject();

                var workerObj = root["Worker"]?.AsObject() ?? new JsonObject();
                workerObj["PollingIntervalMs"] = clampedPoll;
                workerObj["ErrorTtlHours"] = clampedTtl;
                workerObj["MaxPackageSizeMb"] = clampedPkgMb;
                workerObj["MaxVersionSizeMb"] = clampedVerMb;
                root["Worker"] = workerObj;

                var loggingObj = root["Logging"]?.AsObject() ?? new JsonObject();
                var logLevelObj = loggingObj["LogLevel"]?.AsObject() ?? new JsonObject();
                logLevelObj["Default"] = cleanLogLevel;
                loggingObj["LogLevel"] = logLevelObj;
                root["Logging"] = loggingObj;

                string updatedJson = root.ToJsonString(JsonWriteOptions);
                await System.IO.File.WriteAllTextAsync(path, updatedJson, Encoding.UTF8, ct);
                updatedCount++;
            }

            (_config as IConfigurationRoot)?.Reload();

            if (_auditService != null)
            {
                await _auditService.LogAsync(
                    CurrentUser, CurrentRole, "SaveWorkerSettings",
                    details: $"Интервал: {clampedPoll}мс, Ошибки TTL: {clampedTtl}ч, Логи: {cleanLogLevel}",
                    ipAddress: ClientIp, ct: ct);
            }

            StatusMessage = $"Параметры службы воркера и уровень логирования сохранены (обновлено конфигов: {updatedCount}).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Ошибка сохранения параметров воркера: {ex.Message}";
        }

        return Redirect("/settings#system");
    }

    // 1.2 Сохранение настроек журнала действий пользователей (Administrator)
    public async Task<IActionResult> OnPostSaveAuditSettingsAsync(
        bool isEnabled,
        bool logAdminActions,
        string? rollingInterval,
        int retainedFileCountLimit,
        int fileSizeLimitMb,
        CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        try
        {
            string cleanInterval = (rollingInterval ?? "Day").Trim();
            if (cleanInterval is not ("Day" or "Hour" or "Month" or "None"))
                cleanInterval = "Day";

            int clampedRetained = Math.Clamp(retainedFileCountLimit, 1, 365);
            int clampedFileSize = Math.Clamp(fileSizeLimitMb, 0, 1000);

            var configPaths = ResolveAppSettingsPaths();
            int updatedCount = 0;

            foreach (string path in configPaths)
            {
                if (!System.IO.File.Exists(path))
                    continue;

                string rawJson = await System.IO.File.ReadAllTextAsync(path, Encoding.UTF8, ct);
                var root = JsonNode.Parse(rawJson)?.AsObject() ?? new JsonObject();

                var auditObj = root["UserActionsLog"]?.AsObject() ?? new JsonObject();
                auditObj["IsEnabled"] = isEnabled;
                auditObj["LogAdminActions"] = logAdminActions;
                auditObj["RollingInterval"] = cleanInterval;
                auditObj["RetainedFileCountLimit"] = clampedRetained;
                auditObj["FileSizeLimitMb"] = clampedFileSize;
                auditObj["FileName"] = "user_actions.log";
                root["UserActionsLog"] = auditObj;

                string updatedJson = root.ToJsonString(JsonWriteOptions);
                await System.IO.File.WriteAllTextAsync(path, updatedJson, Encoding.UTF8, ct);
                updatedCount++;
            }

            (_config as IConfigurationRoot)?.Reload();

            if (_auditService != null)
            {
                await _auditService.LogAsync(
                    CurrentUser, CurrentRole, "SaveAuditSettings",
                    details: $"Включен: {isEnabled}, Логировать админов: {logAdminActions}, Ротация: {cleanInterval}, Файлов: {clampedRetained}, Макс: {clampedFileSize}МБ",
                    ipAddress: ClientIp, ct: ct);
            }

            StatusMessage = $"Параметры журнала действий пользователей (user_actions.log) сохранены (обновлено конфигов: {updatedCount}). Изменения применены на лету.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Ошибка сохранения настроек журнала аудита: {ex.Message}";
        }

        return Redirect("/settings#system");
    }

    // Совместимость с предыдущей версией формы
    public async Task<IActionResult> OnPostSaveStampAndWorkerAsync(
        StampPositioningMode positioningMode,
        QrBadgeType badgeType,
        string? badgeText,
        float maxQrSizeMm,
        float minQrSizeMm,
        string? eccLevel,
        StampTargetPages targetPages,
        string? pageRange,
        string? verificationBaseUrl,
        float offsetXMm,
        float offsetYMm,
        float manualA4X,
        float manualA4Y,
        int pollingIntervalMs,
        int errorTtlHours,
        int maxPackageSizeMb,
        int maxVersionSizeMb,
        string? logLevel,
        CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        await OnPostSaveStampAsync(positioningMode, badgeType, badgeText, maxQrSizeMm, minQrSizeMm, eccLevel, targetPages, pageRange, verificationBaseUrl, offsetXMm, offsetYMm, manualA4X, manualA4Y, ct);
        await OnPostSaveWorkerAsync(pollingIntervalMs, errorTtlHours, maxPackageSizeMb, maxVersionSizeMb, logLevel, ct);
        return Redirect("/settings#stamp");
    }

    // 2. Резервное копирование БД и настроек (ТОЛЬКО Administrator + пароль Владельца)
    public async Task<IActionResult> OnPostCreateBackupAsync(string? label, string? ownerPassword, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        if (!await VerifyOwnerPasswordForBackupAsync(ownerPassword, "CreateBackupDenied", label, ct))
            return Redirect("/settings#backups");

        var result = await _backupService.CreateBackupAsync(label, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "CreateBackup",
                target: label,
                details: result.IsSuccess ? $"Создана копия {result.Value?.FileName}" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
        {
            var info = result.Value!;
            StatusMessage = $"Создана резервная копия «{info.FileName}» ({info.SizeBytes / 1024.0:F1} КБ, комплектов: {info.PackagesCount}, версий: {info.VersionsCount}).";
        }
        else
        {
            ErrorMessage = result.Error;
        }

        return Redirect("/settings#backups");
    }

    public async Task<IActionResult> OnPostDownloadBackupAsync(string fileName, string? ownerPassword, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        if (!await VerifyOwnerPasswordForBackupAsync(ownerPassword, "DownloadBackupDenied", fileName, ct))
            return Redirect("/settings#backups");

        try
        {
            string fullPath = _backupService.GetBackupFilePath(fileName);
            if (_auditService != null)
            {
                await _auditService.LogAsync(
                    CurrentUser, CurrentRole, "DownloadBackup",
                    target: fileName,
                    details: "Архив резервной копии скачан",
                    ipAddress: ClientIp,
                    success: true,
                    ct: ct);
            }
            return PhysicalFile(fullPath, "application/zip", Path.GetFileName(fullPath));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return Redirect("/settings#backups");
        }
    }

    public async Task<IActionResult> OnPostRestoreSettingsAsync(string fileName, string? ownerPassword, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        if (!await VerifyOwnerPasswordForBackupAsync(ownerPassword, "RestoreSettingsDenied", fileName, ct))
            return Redirect("/settings#backups");

        var result = await _backupService.RestoreSettingsFromBackupAsync(fileName, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "RestoreSettings",
                target: fileName,
                details: result.IsSuccess ? "Настройки восстановлены из архива" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = $"Прикладные настройки (appsettings.json, nodes.json) успешно восстановлены из архива «{fileName}».";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#backups");
    }

    public async Task<IActionResult> OnPostDeleteBackupAsync(string fileName, string? ownerPassword, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        if (!await VerifyOwnerPasswordForBackupAsync(ownerPassword, "DeleteBackupDenied", fileName, ct))
            return Redirect("/settings#backups");

        var result = _backupService.DeleteBackup(fileName);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "DeleteBackup",
                target: fileName,
                details: result.IsSuccess ? "Архив удален" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = $"Архив резервной копии «{fileName}» удалён.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#backups");
    }

    private async Task<bool> VerifyOwnerPasswordForBackupAsync(
        string? ownerPassword,
        string auditAction,
        string? target,
        CancellationToken ct)
    {
        var verifyResult = await _userAuthService.VerifyPrimaryAdminPasswordAsync(ownerPassword ?? string.Empty, ct);
        if (verifyResult.IsSuccess)
            return true;

        ErrorMessage = verifyResult.Error ?? "Неверный пароль Владельца системы.";
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser,
                CurrentRole,
                auditAction,
                target: target,
                details: $"Отказ подтверждения пароля Владельца: {ErrorMessage}",
                ipAddress: ClientIp,
                success: false,
                ct: ct);
        }
        return false;
    }

    // 3. Управление узлами Верификатора (ТОЛЬКО Administrator)
    public async Task<IActionResult> OnPostToggleNodeAsync(string nodeId, bool isEnabled, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        if (string.IsNullOrWhiteSpace(nodeId))
        {
            ErrorMessage = "ID узла не указан.";
            return Redirect("/settings#nodes");
        }

        try
        {
            var targetPaths = ResolveAllNodesJsonPaths();
            if (targetPaths.Count == 0)
            {
                ErrorMessage = "Файлы конфигурации узлов (nodes.json) не найдены.";
                return Redirect("/settings#nodes");
            }

            int updatedFiles = 0;
            foreach (string nodesPath in targetPaths)
            {
                try
                {
                    string rawJson = await System.IO.File.ReadAllTextAsync(nodesPath, Encoding.UTF8, ct);
                    var root = JsonNode.Parse(rawJson)?.AsObject() ?? new JsonObject();
                    var nodesArray = root["VerifierNodes"]?.AsArray();
                    if (nodesArray is null) continue;

                    bool foundInThis = false;
                    foreach (var item in nodesArray)
                    {
                        var obj = item?.AsObject();
                        if (obj is null) continue;
                        string? id = obj["Id"]?.GetValue<string>();
                        if (string.Equals(id, nodeId, StringComparison.OrdinalIgnoreCase))
                        {
                            obj["IsEnabled"] = isEnabled;
                            foundInThis = true;
                            break;
                        }
                    }

                    if (foundInThis)
                    {
                        await System.IO.File.WriteAllTextAsync(nodesPath, root.ToJsonString(JsonWriteOptions), Encoding.UTF8, ct);
                        updatedFiles++;
                    }
                }
                catch
                {
                }
            }

            if (updatedFiles == 0)
            {
                ErrorMessage = $"Узел «{nodeId}» не найден в nodes.json.";
                return Redirect("/settings#nodes");
            }

            (_config as IConfigurationRoot)?.Reload();

            StartResyncResult? resyncStart = null;
            if (isEnabled && _backgroundResyncService != null)
            {
                resyncStart = _backgroundResyncService.StartResync(nodeId, CurrentUser, CurrentRole, ClientIp);
            }

            if (_auditService != null)
            {
                await _auditService.LogAsync(
                    CurrentUser, CurrentRole, isEnabled ? "EnableNode" : "DisableNode",
                    target: nodeId,
                    details: isEnabled ? "Узел включен (запущена фоновая синхронизация)" : "Узел отключен (синхронизация приостановлена)",
                    ipAddress: ClientIp,
                    ct: ct);
            }

            StatusMessage = isEnabled
                ? $"Узел «{nodeId}» включён. {(resyncStart?.Message ?? "Фоновая синхронизация запущена.")}"
                : $"Узел «{nodeId}» отключён (синхронизация приостановлена).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Ошибка обновления nodes.json: {ex.Message}";
        }

        return Redirect("/settings#nodes");
    }

    public Task<IActionResult> OnPostFullResyncNodeAsync(string nodeId, CancellationToken ct = default)
    {
        if (!IsAdmin)
            return Task.FromResult<IActionResult>(Forbid());

        if (string.IsNullOrWhiteSpace(nodeId))
        {
            ErrorMessage = "ID узла не указан.";
            return Task.FromResult<IActionResult>(Redirect("/settings#nodes"));
        }

        if (_backgroundResyncService is null)
        {
            ErrorMessage = "Служба фоновой синхронизации недоступна.";
            return Task.FromResult<IActionResult>(Redirect("/settings#nodes"));
        }

        var result = _backgroundResyncService.StartResync(nodeId, CurrentUser, CurrentRole, ClientIp);
        StatusMessage = result.Message;

        return Task.FromResult<IActionResult>(Redirect("/settings#nodes"));
    }

    // 4. Управление пользователями ЦУ (RBAC, ТОЛЬКО Administrator)
    public async Task<IActionResult> OnPostCreateUserAsync(
        string newUsername,
        string newDisplayName,
        string newPassword,
        SystemRole newRole,
        CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        var result = await _userAuthService.CreateUserAsync(newUsername, newDisplayName, newPassword, newRole, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "CreateUser",
                target: newUsername,
                details: result.IsSuccess ? $"Создан {result.Value!.Username} ({result.Value.RoleDisplayLabel})" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = $"Пользователь «{result.Value!.Username}» ({result.Value.RoleDisplayLabel}) успешно создан.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#users");
    }

    public async Task<IActionResult> OnPostChangeUserRoleAsync(int userId, SystemRole role, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        var result = await _userAuthService.ChangeUserRoleAsync(userId, role, CurrentUserId, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "ChangeUserRole",
                target: $"UserId={userId}",
                details: result.IsSuccess ? $"Роль изменена на {role}" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = "Роль пользователя успешно обновлена.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#users");
    }

    public async Task<IActionResult> OnPostResetUserPasswordAsync(int userId, string newPassword, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        var result = await _userAuthService.ResetPasswordAsync(userId, newPassword, CurrentUserId, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "ResetPassword",
                target: $"UserId={userId}",
                details: result.IsSuccess ? "Пароль успешно сброшен" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = "Пароль пользователя успешно изменён.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#users");
    }

    public async Task<IActionResult> OnPostToggleUserActiveAsync(int userId, bool isActive, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        var result = await _userAuthService.SetUserActiveAsync(userId, isActive, CurrentUserId, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, isActive ? "ActivateUser" : "DeactivateUser",
                target: $"UserId={userId}",
                details: isActive ? "Учетная запись активирована" : "Учетная запись заблокирована",
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = isActive ? "Учётная запись пользователя активирована." : "Учётная запись пользователя заблокирована.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#users");
    }

    public async Task<IActionResult> OnPostDeleteUserAsync(int userId, CancellationToken ct)
    {
        if (!IsAdmin)
            return Forbid();

        var result = await _userAuthService.DeleteUserAsync(userId, CurrentUserId, ct);
        if (_auditService != null)
        {
            await _auditService.LogAsync(
                CurrentUser, CurrentRole, "DeleteUser",
                target: $"UserId={userId}",
                details: result.IsSuccess ? "Учетная запись удалена" : result.Error,
                ipAddress: ClientIp,
                success: result.IsSuccess,
                ct: ct);
        }

        if (result.IsSuccess)
            StatusMessage = "Учётная запись пользователя удалена.";
        else
            ErrorMessage = result.Error;

        return Redirect("/settings#users");
    }

    private async Task LoadPageDataAsync(CancellationToken ct)
    {
        Worker = _workerOptions.Value;
        Stamp = _stampOptions.Value;
        UserActionsLog = _userActionsLogOptions?.Value ?? new UserActionsLogOptions();
        DefaultLogLevel = _config["Logging:LogLevel:Default"] ?? "Information";

        if (IsAdmin)
        {
            Security = _securityOptions.Value;
            FileMonitor = _fileMonitorOptions.Value;
            Storage = _storageOptions.Value;
            Nodes = _nodesOptions.Value.VerifierNodes ?? [];
            ResyncStatuses = (_backgroundResyncService?.GetAllStatuses() ?? Array.Empty<ResyncNodeStatus>())
                .ToDictionary(s => s.NodeId, s => s, StringComparer.OrdinalIgnoreCase);
            NodeHealthById = (_nodeHealthMonitor?.GetCurrentSummary().Nodes ?? Array.Empty<NodeHealthItem>())
                .Where(n => !string.IsNullOrWhiteSpace(n.Id))
                .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            DatabasePath = _config["Database:Path"] ?? "data/document_control.db";
            PrivateKeyPath = _config["Security:Ed25519:PrivateKeyPath"] ?? @"C:\DocControl\Data\keys\dcs_master.key";
            ConfiguredUrls = _config["Urls"] ?? _config["Web:Urls"] ?? "http://localhost:5000";
        }
        else
        {
            Security = new SecurityOptions();
            FileMonitor = new FileMonitorOptions();
            Storage = new StorageOptions();
            Nodes = (_nodesOptions.Value.VerifierNodes ?? [])
                .Select(n => new VerifierNodeConfig
                {
                    Name = n.Name,
                    IsEnabled = n.IsEnabled
                })
                .ToList();
            ResyncStatuses = new Dictionary<string, ResyncNodeStatus>(StringComparer.OrdinalIgnoreCase);
            NodeHealthById = new Dictionary<string, NodeHealthItem>(StringComparer.OrdinalIgnoreCase);
            DatabasePath = string.Empty;
            PrivateKeyPath = string.Empty;
            ConfiguredUrls = string.Empty;
        }

        try
        {
            PackagesCount = await _db.Packages.CountAsync(ct);
            VersionsCount = await _db.Versions.CountAsync(ct);
        }
        catch
        {
            PackagesCount = -1;
            VersionsCount = -1;
        }

        if (IsAdmin)
        {
            PrimaryAdminId = await _userAuthService.GetPrimaryAdminIdAsync(ct);
            Backups = _backupService.ListBackups();
            Users = await _userAuthService.GetAllUsersAsync(ct);
        }
    }

    private IReadOnlyList<string> ResolveAppSettingsPaths()
    {
        var paths = new List<string>();
        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "appsettings.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "appsettings.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "appsettings.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "appsettings.json"));
            paths.Add(Path.Combine(repoRoot, "appsettings.json"));
        }

        // Продакшн-раскладка Linux (/etc/doccontrol) и опубликованный деплой (Web + Worker рядом)
        if (OperatingSystem.IsLinux())
        {
            paths.Add("/etc/doccontrol/web.appsettings.json");
            paths.Add("/etc/doccontrol/worker.appsettings.json");
        }

        string trimmedBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(trimmedBase);
        if (!string.IsNullOrEmpty(parentDir))
        {
            paths.Add(Path.Combine(parentDir, "web", "appsettings.json"));
            paths.Add(Path.Combine(parentDir, "Web", "appsettings.json"));
            paths.Add(Path.Combine(parentDir, "worker", "appsettings.json"));
            paths.Add(Path.Combine(parentDir, "Worker", "appsettings.json"));
        }

        paths.Add(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        paths.Add(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"));

        return DeduplicateRealPaths(paths);
    }

    private static IReadOnlyList<string> ResolveAllNodesJsonPaths()
    {
        var paths = new List<string>();
        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "nodes.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "nodes.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Web", "bin", "Debug", "net8.0", "nodes.json"));
            paths.Add(Path.Combine(repoRoot, "src", "DocumentControl.Worker", "bin", "Debug", "net8.0", "nodes.json"));
            paths.Add(Path.Combine(repoRoot, "nodes.json"));
        }

        if (OperatingSystem.IsLinux())
        {
            paths.Add("/etc/doccontrol/nodes.json");
        }

        string trimmedBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(trimmedBase);
        if (!string.IsNullOrEmpty(parentDir))
        {
            paths.Add(Path.Combine(parentDir, "web", "nodes.json"));
            paths.Add(Path.Combine(parentDir, "Web", "nodes.json"));
            paths.Add(Path.Combine(parentDir, "worker", "nodes.json"));
            paths.Add(Path.Combine(parentDir, "Worker", "nodes.json"));
        }

        paths.Add(Path.Combine(AppContext.BaseDirectory, "nodes.json"));
        paths.Add(Path.Combine(Directory.GetCurrentDirectory(), "nodes.json"));

        return DeduplicateRealPaths(paths);
    }

    private static List<string> DeduplicateRealPaths(IEnumerable<string> candidates)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string candidate in candidates)
        {
            if (!System.IO.File.Exists(candidate))
                continue;

            string realPath = Path.GetFullPath(candidate);
            try
            {
                var target = new FileInfo(realPath).ResolveLinkTarget(returnFinalTarget: true);
                if (target != null && System.IO.File.Exists(target.FullName))
                    realPath = target.FullName;
            }
            catch { }

            if (seen.Add(realPath))
                result.Add(realPath);
        }
        return result;
    }

    private static string? FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (System.IO.File.Exists(Path.Combine(dir, "DocumentControlSystem.slnx")) ||
                System.IO.File.Exists(Path.Combine(dir, "DocumentControlSystem.sln")) ||
                Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Web")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        string cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "src", "DocumentControl.Web")))
            return cwd;

        return null;
    }
}
