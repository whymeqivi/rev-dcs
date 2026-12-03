namespace DocumentControl.Web.Pages.Packages;

using DocumentControl.Application.DTOs;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

[Authorize(Policy = RbacPolicies.CanViewRegistry)]
public class IndexModel : PageModel
{
    private readonly IPackageService _packageService;

    public IndexModel(IPackageService packageService)
    {
        _packageService = packageService;
    }

    public IReadOnlyList<PackageDto> Packages { get; private set; } = [];
    public int TotalCount { get; private set; }
    public int ActiveCount { get; private set; }
    public int NewCount { get; private set; }
    public int QueueCount { get; private set; }
    public int ErrorCount { get; private set; }
    public int RevokedCount { get; private set; }
    public int PageNumber { get; private set; } = 1;
    public int PageSize { get; private set; } = 50;
    public int TotalPages { get; private set; } = 1;
    public int TotalFilteredCount { get; private set; }
    public string? FilterMode { get; private set; }
    public string? SearchQuery { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public string? ErrorMessage { get; set; }

    public bool CanManage =>
        User.IsInRole(RbacPolicies.RoleEditor) || User.IsInRole(RbacPolicies.RoleAdministrator);

    public bool IsAdmin =>
        User.IsInRole(RbacPolicies.RoleAdministrator);

    public async Task OnGetAsync(string? filter, string? q, int p = 1)
    {
        FilterMode = filter;
        SearchQuery = string.IsNullOrWhiteSpace(q) ? null : q.Trim();

        var pageResult = await _packageService.GetRegistryPageAsync(
            filter: FilterMode,
            search: SearchQuery,
            page: Math.Max(1, p),
            pageSize: 50,
            ct: HttpContext.RequestAborted);

        Packages = pageResult.Items;
        PageNumber = pageResult.PageNumber;
        PageSize = pageResult.PageSize;
        TotalPages = pageResult.TotalPages;
        TotalFilteredCount = pageResult.TotalFilteredCount;
        TotalCount = pageResult.TotalCount;
        ActiveCount = pageResult.ActiveCount;
        NewCount = pageResult.NewCount;
        QueueCount = pageResult.QueueCount;
        ErrorCount = pageResult.ErrorCount;
        RevokedCount = pageResult.RevokedCount;
    }

    public async Task<IActionResult> OnPostUpdatePackageNoteAsync(
        Guid packageId,
        string? note,
        string? filter,
        [FromServices] IUserActionAuditService? auditService = null)
    {
        if (!CanManage)
            return Forbid();

        var res = await _packageService.UpdatePackageNoteAsync(packageId, note?.Trim());
        if (res.IsFailure)
            ErrorMessage = res.Error;

        if (auditService != null)
        {
            await auditService.LogAsync(
                User.Identity?.Name ?? "Unknown",
                User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "Editor",
                "UpdatePackageNote",
                target: $"Комплект {packageId}",
                details: res.IsSuccess ? note : res.Error,
                ipAddress: HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                success: res.IsSuccess);
        }

        return RedirectToPage(new { filter });
    }

    public async Task<IActionResult> OnPostUpdateVersionNoteAsync(
        [FromServices] IVersionService versionService,
        int versionId,
        string? note,
        string? filter,
        [FromServices] IUserActionAuditService? auditService = null)
    {
        if (!CanManage)
            return Forbid();

        var res = await versionService.UpdateVersionNoteAsync(versionId, note?.Trim());
        if (res.IsFailure)
            ErrorMessage = res.Error;

        if (auditService != null)
        {
            await auditService.LogAsync(
                User.Identity?.Name ?? "Unknown",
                User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "Editor",
                "UpdateVersionNote",
                target: $"Версия #{versionId:D6}",
                details: res.IsSuccess ? note : res.Error,
                ipAddress: HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                success: res.IsSuccess);
        }

        return RedirectToPage(new { filter });
    }

    public async Task<IActionResult> OnPostCancelVersionAsync(
        [FromServices] IVersionService versionService,
        int versionId,
        string? reasonNote,
        string? filter,
        [FromServices] IUserActionAuditService? auditService = null)
    {
        if (!CanManage)
            return Forbid();

        var res = await versionService.CancelVersionAsync(versionId, reasonNote?.Trim());
        if (res.IsFailure)
            ErrorMessage = res.Error;
        else
            StatusMessage = $"Версия #{versionId:D6} отозвана из производства.";

        if (auditService != null)
        {
            await auditService.LogAsync(
                User.Identity?.Name ?? "Unknown",
                User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "Editor",
                "CancelVersion",
                target: $"Версия #{versionId:D6}",
                details: string.IsNullOrWhiteSpace(reasonNote) ? "Отозвана из производства" : $"Причина: {reasonNote.Trim()}",
                ipAddress: HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                success: res.IsSuccess);
        }

        return RedirectToPage(new { filter });
    }

    public async Task<IActionResult> OnPostDeleteVersionAsync(
        [FromServices] IVersionService versionService,
        int versionId,
        string? filter,
        [FromServices] IUserActionAuditService? auditService = null)
    {
        if (!IsAdmin)
            return Forbid();

        var res = await versionService.DeleteVersionAsync(versionId);
        if (res.IsFailure)
            ErrorMessage = res.Error;
        else
            StatusMessage = $"Версия #{versionId:D6} удалена из реестра.";

        if (auditService != null)
        {
            await auditService.LogAsync(
                User.Identity?.Name ?? "Unknown",
                User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "Administrator",
                "DeleteVersion",
                target: $"Версия #{versionId:D6}",
                details: "Удаление версии из реестра",
                ipAddress: HttpContext?.Connection?.RemoteIpAddress?.ToString(),
                success: res.IsSuccess);
        }

        return RedirectToPage(new { filter });
    }
}
