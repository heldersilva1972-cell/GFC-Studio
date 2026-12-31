using GFC.Core.Interfaces;
using GFC.Core.Models;
using GFC.Core.DTOs;
using GFC.BlazorServer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;

namespace GFC.BlazorServer.Controllers;

[ApiController]
[Route("api/mobile-auth")]
[Microsoft.AspNetCore.Authorization.AllowAnonymous]
[Microsoft.AspNetCore.Cors.EnableCors("GfcEcosystemPolicy")]
public class MobileAuthController : ControllerBase
{
    private readonly CustomAuthenticationStateProvider _authStateProvider;
    private readonly IUserManagementService _userManagementService;
    private readonly IPagePermissionRepository _pagePermissionRepository;
    private readonly ITrustedDeviceRepository _deviceTrustRepository;
    private readonly IUserRepository _userRepository;
    private readonly IDeviceTrustService _deviceTrustService;
    private readonly ILogger<MobileAuthController> _logger;

    public MobileAuthController(
        AuthenticationStateProvider authStateProvider,
        IUserManagementService userManagementService,
        IPagePermissionRepository pagePermissionRepository,
        ITrustedDeviceRepository deviceTrustRepository,
        IUserRepository userRepository,
        IDeviceTrustService deviceTrustService,
        ILogger<MobileAuthController> logger)
    {
        _authStateProvider = (CustomAuthenticationStateProvider)authStateProvider;
        _userManagementService = userManagementService;
        _pagePermissionRepository = pagePermissionRepository;
        _deviceTrustRepository = deviceTrustRepository;
        _userRepository = userRepository;
        _deviceTrustService = deviceTrustService;
        _logger = logger;
    }

    [HttpGet("validate-device")]
    [AllowAnonymous]
    public async Task<ActionResult<object>> ValidateDevice([FromQuery] string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return Ok(new { valid = false });
        }

        try
        {
            bool isValid = await _deviceTrustService.ValidateTokenAsync(token) || 
                           await _deviceTrustService.IsStationTokenAsync(token);
            return Ok(new { valid = isValid });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating device token via API");
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpPost("redeem-setup-code")]
    [AllowAnonymous]
    public async Task<ActionResult<object>> RedeemSetupCode([FromBody] SetupCodeRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Code))
        {
            return BadRequest(new { error = "Setup code is required" });
        }

        try
        {
            var token = await _deviceTrustService.ValidateSetupCodeAsync(request.Code);
            if (string.IsNullOrEmpty(token))
            {
                return BadRequest(new { error = "Invalid or expired setup code" });
            }

            // Retrieve user and permission details for atomic single-roundtrip activation
            AppUser? user = null;
            var session = await _deviceTrustRepository.GetByTokenAsync(token);
            if (session != null)
            {
                user = _userRepository.GetById(session.UserId);
            }

            if (user != null)
            {
                var rawPermissions = _pagePermissionRepository.GetUserPermissions(user.UserId).Where(p => p.CanAccess).ToList();
                var permissions = rawPermissions.Select(p => new GFC.Core.DTOs.MobilePermissionDto
                {
                    PageId = p.Page?.PageId ?? 0,
                    PageName = p.Page?.PageName ?? "Unknown",
                    PageRoute = p.Page?.PageRoute ?? "",
                    Category = p.Page?.Category,
                    CanAccess = p.CanAccess,
                    CanEdit = p.CanEdit,
                    ReceivePush = p.ReceivePush
                }).ToList();

                var allowedRoutes = permissions
                    .Select(p => (p.PageRoute ?? "").Trim('/').ToLowerInvariant())
                    .Where(r => !string.IsNullOrEmpty(r))
                    .Distinct()
                    .ToList();

                return Ok(new
                {
                    token,
                    deviceToken = token,
                    user = new
                    {
                        userId = user.UserId,
                        username = user.Username,
                        firstName = (string?)null,
                        lastName = (string?)null,
                        isAdmin = user.IsAdmin,
                        memberId = user.MemberId
                    },
                    permissions,
                    allowedRoutes
                });
            }

            return Ok(new { token });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error redeeming setup code via API");
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpGet("users")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult<List<UserListItemDto>> GetUsers()
    {
        try
        {
            var allUsers = _userManagementService.GetAllUsers();
            var mobileUsers = new List<UserListItemDto>();
            var ua = Request.Headers["User-Agent"].ToString();

            Console.WriteLine($"[MOBILE-DIAG] GetUsers hit. UA: {ua} | Total users in DB: {allUsers.Count}");
            _logger.LogInformation("[MOBILE-AUTH] Filtering {Count} users for quick-login grid (UA: {UA})...", allUsers.Count, ua);

            foreach (var userDto in allUsers)
            {
                var user = _userManagementService.GetUser(userDto.UserId);
                if (user == null || !user.IsActive) continue;

                var permissions = _userManagementService.GetUserPagePermissions(user.UserId);
                
                // Broad Filter: Include anyone with access to 'Mobile Hub' category 
                // OR any page containing '(Mobile)' OR any route starting with 'mobile/'
                bool hasMobileAccess = permissions.Any(p => p.CanAccess && 
                    (p.Category?.ToUpper() == "MOBILE HUB" || 
                     (p.PageName != null && p.PageName.Contains("(Mobile)")) ||
                     (p.PageRoute != null && p.PageRoute.TrimStart('/').ToLower().StartsWith("mobile/"))));

                // [SECURITY] Exclude the primary 'admin' account from the quick-login grid.
                // The admin must log in using the 'Manual Login' form with username/passcode.
                if (user.Username.ToLower() == "admin")
                {
                    _logger.LogInformation("[MOBILE-AUTH] HIDDEN: admin account (Exempt from grid)");
                    continue;
                }

                if (hasMobileAccess || user.IsAdmin)
                {
                    _logger.LogInformation("[MOBILE-AUTH] AUTHORIZED: {Username} (ID: {UserId})", user.Username, user.UserId);
                    mobileUsers.Add(userDto);
                }
                else
                {
                    _logger.LogDebug("[MOBILE-AUTH] SKIPPED: {Username} (No mobile permissions found)", user.Username);
                }
            }

            return Ok(mobileUsers.OrderBy(u => u.Username).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch mobile users");
            return StatusCode(500, "Internal Server Error");
        }
    }

    private string? ResolveClientIp(string? fallbackIp = null)
    {
        if (Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp) && !string.IsNullOrWhiteSpace(cfIp))
            return cfIp.ToString().Trim();

        if (Request.Headers.TryGetValue("X-Forwarded-For", out var xff) && !string.IsNullOrWhiteSpace(xff))
        {
            var first = xff.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
                return first;
        }

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
            return remoteIp;

        return string.IsNullOrWhiteSpace(fallbackIp) ? null : fallbackIp.Trim();
    }

    [HttpPost("login")]
    public async Task<ActionResult<GFC.Core.Models.GfcLoginResult>> Login([FromBody] LoginRequest request)
    {
        try
        {
            var clientIp = ResolveClientIp(request.IpAddress);
            var result = await _authStateProvider.LoginAsync(request.Username, request.Password, request.RememberDevice, clientIp, "Mobile App");
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Mobile login failed for {Username}", request.Username);
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpPost("login-token")]
    public async Task<ActionResult<GFC.Core.Models.GfcLoginResult>> LoginWithToken([FromBody] string token)
    {
        try
        {
            var result = await _authStateProvider.LoginWithDeviceTokenAsync(token);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Mobile token login failed");
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpPost("login-user")]
    public async Task<ActionResult<GFC.Core.Models.GfcLoginResult>> LoginWithUser([FromBody] int userId)
    {
        try
        {
            var clientIp = ResolveClientIp();
            var result = await _authStateProvider.LoginWithUserAsync(userId, clientIp, "Mobile App", "Quick-Login");
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Mobile simple user login failed for ID {UserId}", userId);
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] string? token)
    {
        await _authStateProvider.LogoutAsync(token);
        return Ok();
    }

    [HttpGet("user")]
    public async Task<ActionResult<GFC.Core.Models.GfcLoginResult>> GetCurrentUser([FromQuery] string? token)
    {
        // If a token is provided, we can simulate the login context for this request
        if (!string.IsNullOrEmpty(token))
        {
            // The provider handles token validation and session restoration internally
            await _authStateProvider.LoginWithDeviceTokenAsync(token);
        }
        
        // [NUCLEAR FIX] Bypass provider and fetch user directly from token if possible
        AppUser? user = null;
        if (!string.IsNullOrEmpty(token))
        {
            var session = await _deviceTrustRepository.GetByTokenAsync(token);
            if (session != null && !session.IsRevoked && session.ExpiresAtUtc > DateTime.UtcNow)
            {
                user = _userRepository.GetById(session.UserId);
            }
        }

        if (user == null) 
        {
            user = _authStateProvider.GetCurrentUser();
        }

        if (user == null) return Unauthorized();

        // Fetch DIRECTLY from repository and map to DTOs
        var rawPermissions = _pagePermissionRepository.GetUserPermissions(user.UserId).Where(p => p.CanAccess).ToList();
        var permissions = rawPermissions.Select(p => new GFC.Core.DTOs.MobilePermissionDto
        {
            PageId = p.Page?.PageId ?? 0,
            PageName = p.Page?.PageName ?? "Unknown",
            PageRoute = p.Page?.PageRoute ?? "",
            Category = p.Page?.Category,
            CanAccess = p.CanAccess,
            CanEdit = p.CanEdit,
            ReceivePush = p.ReceivePush
        }).ToList();
        
        _logger.LogInformation("Mobile permissions requested for User {UserId}. Returning {Count} active routes.", user.UserId, permissions.Count);
        
        return Ok(new GFC.Core.Models.GfcLoginResult
        {
            Code = GFC.Core.Models.LoginResultCode.Success,
            User = user,
            DeviceToken = token,
            Permissions = permissions,
            AllowedRoutes = permissions
                .Select(p => (p.PageRoute ?? "").Trim('/').ToLowerInvariant())
                .Where(r => !string.IsNullOrEmpty(r))
                .ToList()
        });
    }

    [HttpGet("permissions/{userId}")]
    public ActionResult<List<UserPagePermission>> GetPermissions(int userId)
    {
        try
        {
            // [CRITICAL FIX] Hit repository directly
            var permissions = _pagePermissionRepository.GetUserPermissions(userId).ToList();
            return Ok(permissions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get permissions for user {UserId}", userId);
            return StatusCode(500, "Internal Server Error");
        }
    }
}

public class LoginRequest
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public bool RememberDevice { get; set; }
    public string? IpAddress { get; set; }
}

public class SetupCodeRequest
{
    public string Code { get; set; } = "";
}
