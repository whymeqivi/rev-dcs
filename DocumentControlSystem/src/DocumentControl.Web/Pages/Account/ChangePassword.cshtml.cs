namespace DocumentControl.Web.Pages.Account;

using System.Security.Claims;
using DocumentControl.Application.Interfaces;
using DocumentControl.Domain.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

[Authorize]
public sealed class ChangePasswordModel : PageModel
{
    private readonly IUserAuthService _authService;
    private readonly IUserActionAuditService _auditService;

    public ChangePasswordModel(IUserAuthService authService, IUserActionAuditService auditService)
    {
        _authService = authService;
        _auditService = auditService;
    }

    [BindProperty]
    public string CurrentPassword { get; set; } = string.Empty;

    [BindProperty]
    public string NewPassword { get; set; } = string.Empty;

    [BindProperty]
    public string ConfirmPassword { get; set; } = string.Empty;

    public bool IsForcedChange { get; private set; }

    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!int.TryParse(userIdClaim, out int userId))
            return RedirectToPage("/Account/Login");

        var dbUser = await _authService.GetUserByIdAsync(userId, ct);
        if (dbUser is null || !dbUser.IsActive)
            return RedirectToPage("/Account/Login");

        IsForcedChange = dbUser.MustChangePassword;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!int.TryParse(userIdClaim, out int userId))
            return RedirectToPage("/Account/Login");

        var existingUser = await _authService.GetUserByIdAsync(userId, ct);
        if (existingUser is null || !existingUser.IsActive)
            return RedirectToPage("/Account/Login");

        IsForcedChange = existingUser.MustChangePassword;
        string? clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        if (!string.Equals(NewPassword, ConfirmPassword, StringComparison.Ordinal))
        {
            ErrorMessage = "Новый пароль и подтверждение не совпадают.";
            return Page();
        }

        var result = await _authService.ChangePasswordAsync(userId, CurrentPassword, NewPassword, ct);
        if (result.IsFailure)
        {
            ErrorMessage = result.Error;
            await _auditService.LogAsync(
                existingUser.Username,
                existingUser.RoleClaimName,
                "ChangePasswordFailed",
                details: result.Error,
                ipAddress: clientIp,
                success: false,
                ct: ct);
            return Page();
        }

        await _auditService.LogAsync(
            existingUser.Username,
            existingUser.RoleClaimName,
            "ChangePassword",
            details: "Пользователь сменил пароль",
            ipAddress: clientIp,
            success: true,
            ct: ct);

        var updatedUser = await _authService.GetUserByIdAsync(userId, ct);
        if (updatedUser is null)
            return RedirectToPage("/Account/Login");

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, updatedUser.Id.ToString()),
            new(ClaimTypes.Name, updatedUser.Username),
            new("DisplayName", updatedUser.DisplayName),
            new(ClaimTypes.Role, updatedUser.RoleClaimName),
            new("SecurityStamp", updatedUser.SecurityStamp),
            new("MustChangePassword", updatedUser.MustChangePassword ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = true,
                AllowRefresh = true
            });

        return LocalRedirect(updatedUser.Role == SystemRole.Guest ? "/packages" : "/dashboard");
    }
}
