namespace DocumentControl.Web.Pages.Audit;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

[Authorize(Policy = RbacPolicies.CanManageDocuments)]
public sealed class IndexModel : PageModel
{
    private readonly IUserActionAuditService _auditService;

    private static readonly HashSet<string> AdminOnlyActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreateUser",
        "ChangeUserRole",
        "ResetPassword",
        "ActivateUser",
        "DeactivateUser",
        "DeleteUser",
        "CreateBackup",
        "DownloadBackup",
        "RestoreSettings",
        "DeleteBackup",
        "CreateBackupDenied",
        "DownloadBackupDenied",
        "RestoreSettingsDenied",
        "DeleteBackupDenied",
        "EnableNode",
        "DisableNode",
        "FullResyncNode",
        "SaveStampSettings",
        "SaveWorkerSettings",
        "SaveAuditSettings",
        "RotateKey",
        "DeleteVersion"
    };

    public IndexModel(IUserActionAuditService auditService)
    {
        _auditService = auditService;
    }

    public bool IsAdmin => User.IsInRole(RbacPolicies.RoleAdministrator);
    public bool IsEditor => User.IsInRole(RbacPolicies.RoleEditor);
    public bool IsAuthorizedForAudit => IsAdmin || IsEditor;

    public bool IsEnabled => _auditService.IsEnabled;
    public bool LogAdminActions => _auditService.LogAdminActions;
    public string LogFilePath => _auditService.LogFilePath;

    public IReadOnlyList<UserActionEvent> Events { get; private set; } = [];

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ActionFilter { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        // Белый список ролей (Fail-Closed): доступ разрешен строго Администратору и Инженеру ПТО
        if (!IsAuthorizedForAudit)
            return Forbid();

        var allEvents = await _auditService.GetRecentEventsAsync(1000, ct);

        if (!IsAdmin)
        {
            allEvents = allEvents
                .Where(e =>
                    !string.Equals(e.Role, RbacPolicies.RoleAdministrator, StringComparison.OrdinalIgnoreCase) &&
                    !AdminOnlyActions.Contains(e.Action))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(Search))
        {
            string s = Search.Trim();
            allEvents = allEvents.Where(e =>
                e.Username.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                e.Role.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                e.Action.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                (e.Target?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (e.Details?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (e.IpAddress?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false)
            ).ToList();
        }

        if (!string.IsNullOrWhiteSpace(ActionFilter))
        {
            string af = ActionFilter.Trim();
            allEvents = allEvents.Where(e => string.Equals(e.Action, af, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        Events = allEvents;
        return Page();
    }

    public IActionResult OnGetDownloadLog()
    {
        if (!IsAdmin)
            return Forbid();

        string path = _auditService.LogFilePath;
        if (!System.IO.File.Exists(path))
            return NotFound("Файл журнала user_actions.log пока не создан.");

        return PhysicalFile(path, "text/plain; charset=utf-8", "user_actions.log");
    }
}
