using System.Security.Claims;
using GFC.Core.Interfaces;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;

namespace GFC.Accounting.Services.Security;

public sealed record AccountingUserContext(
    int UserId,
    string Username,
    bool IsAdmin,
    bool HasAccess,
    string? IpAddress);

public interface IAccountingPermissionGuard
{
    Task<AccountingUserContext> GetCurrentUserAsync();
    Task<bool> HasAccessAsync();
    Task<AccountingUserContext> EnsureAccessAsync(string operation);
}

/// <summary>
/// Single-permission defense-in-depth gate backed by <c>AppPages</c> / <c>UserPagePermissions</c>
/// for the <c>/accounting</c> route. Used by both <c>AccountingLayout.razor</c> and every
/// write/sensitive service method.
/// </summary>
public class AccountingPermissionGuard : IAccountingPermissionGuard
{
    private readonly AuthenticationStateProvider _authStateProvider;
    private readonly IPagePermissionRepository _pagePermissionRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AccountingPermissionGuard(
        AuthenticationStateProvider authStateProvider,
        IPagePermissionRepository pagePermissionRepository,
        IHttpContextAccessor httpContextAccessor)
    {
        _authStateProvider = authStateProvider;
        _pagePermissionRepository = pagePermissionRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<AccountingUserContext> GetCurrentUserAsync()
    {
        var authState = await _authStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;

        if (user?.Identity?.IsAuthenticated != true)
            return new AccountingUserContext(0, string.Empty, false, false, GetIpAddress());

        var userIdRaw = user.FindFirst("UserId")?.Value
                        ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (!int.TryParse(userIdRaw, out var userId) || userId <= 0)
            return new AccountingUserContext(0, user.Identity.Name ?? string.Empty, false, false, GetIpAddress());

        var username = user.Identity.Name ?? $"user-{userId}";
        var isAdmin = string.Equals(user.FindFirst("IsAdmin")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        var hasAccess = isAdmin || _pagePermissionRepository.HasPermission(userId, AccountingModule.RoutePrefix);

        return new AccountingUserContext(userId, username, isAdmin, hasAccess, GetIpAddress());
    }

    public async Task<bool> HasAccessAsync()
    {
        var ctx = await GetCurrentUserAsync();
        return ctx.HasAccess;
    }

    public async Task<AccountingUserContext> EnsureAccessAsync(string operation)
    {
        var ctx = await GetCurrentUserAsync();
        if (!ctx.HasAccess)
        {
            throw new UnauthorizedAccessException(
                $"Access denied for accounting operation '{operation}'. The '{AccountingModule.RoutePrefix}' permission is required.");
        }

        return ctx;
    }

    private string? GetIpAddress()
    {
        try
        {
            return _httpContextAccessor.HttpContext?.Connection?.RemoteIpAddress?.ToString();
        }
        catch
        {
            return null;
        }
    }
}
