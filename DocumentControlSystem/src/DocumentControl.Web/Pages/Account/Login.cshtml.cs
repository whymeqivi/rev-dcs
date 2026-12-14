namespace DocumentControl.Web.Pages.Account;

using System.Security.Claims;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using DocumentControl.Domain.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

[AllowAnonymous]
public sealed class LoginModel : PageModel
{
    private readonly IUserAuthService _authService;
    private readonly IUserActionAuditService _auditService;

    public LoginModel(IUserAuthService authService, IUserActionAuditService auditService)
    {
        _authService = authService;
        _auditService = auditService;
    }

    [BindProperty]
    public string Username { get; set; } = string.Empty;

    [BindProperty]
    public string Password { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? ErrorMessage { get; private set; }

    public IActionResult OnGet(string? returnUrl = null)
    {
        ReturnUrl = returnUrl;
        if (User.Identity?.IsAuthenticated == true)
        {
            if (User.HasClaim("MustChangePassword", "true"))
                return RedirectToPage("/Account/ChangePassword");

            return RedirectToSafeTarget(ReturnUrl, User.IsInRole(RbacPolicies.RoleGuest));
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        string? clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        var result = await _authService.AuthenticateAsync(Username, Password, clientIp, ct);
        if (result.IsFailure)
        {
            ErrorMessage = result.Error;
            await _auditService.LogAsync(Username, "Guest", "LoginFailed", details: result.Error, ipAddress: clientIp, success: false, ct: ct);
            return Page();
        }

        var user = result.Value!;
        await _auditService.LogAsync(user.Username, user.RoleClaimName, "Login", details: $"Успешный вход ({user.DisplayName})", ipAddress: clientIp, success: true, ct: ct);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new("DisplayName", user.DisplayName),
            new(ClaimTypes.Role, user.RoleClaimName),
            new("SecurityStamp", user.SecurityStamp),
            new("MustChangePassword", user.MustChangePassword ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                AllowRefresh = true
            });

        if (user.MustChangePassword)
            return RedirectToPage("/Account/ChangePassword");

        return RedirectToSafeTarget(ReturnUrl, user.Role == SystemRole.Guest);
    }

    public async Task<IActionResult> OnPostLogoutAsync(CancellationToken ct = default)
    {
        string username = User.Identity?.Name ?? "Unknown";
        string role = User.FindFirst(ClaimTypes.Role)?.Value ?? "Guest";
        await _auditService.LogAsync(username, role, "Logout", details: "Выход из системы", ipAddress: HttpContext.Connection.RemoteIpAddress?.ToString(), success: true, ct: ct);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Account/Login");
    }

    private IActionResult RedirectToSafeTarget(string? returnUrl, bool isGuest)
    {
        // Защита от Open Redirect (CWE-601): разрешаем только локальные пути приложения
        if (!string.IsNullOrWhiteSpace(returnUrl) &&
            Url.IsLocalUrl(returnUrl) &&
            !returnUrl.StartsWith("/login", StringComparison.OrdinalIgnoreCase) &&
            !returnUrl.StartsWith("/access-denied", StringComparison.OrdinalIgnoreCase))
        {
            if (isGuest && (returnUrl.StartsWith("/dashboard", StringComparison.OrdinalIgnoreCase) ||
                            returnUrl.StartsWith("/monitor", StringComparison.OrdinalIgnoreCase) ||
                            returnUrl.StartsWith("/settings", StringComparison.OrdinalIgnoreCase)))
            {
                return LocalRedirect("/packages");
            }

            return LocalRedirect(returnUrl);
        }

        return LocalRedirect(isGuest ? "/packages" : "/dashboard");
    }
}
