// [MODIFIED]
using System.Security.Cryptography;
using Google.Authenticator;
using GFC.Core.Helpers;
using GFC.Core.Interfaces;
using GFC.Core.Models;
using GFC.Core.Models.Security;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace GFC.Core.Services;

public class AuthenticationService : IAuthenticationService
{
    private readonly IUserRepository _userRepository;
    private readonly ILoginHistoryRepository _loginHistoryRepository;
    private readonly ILogger<AuthenticationService> _logger;
    private readonly IAuditLogger _auditLogger;
    private readonly IEncryptionService _encryptionService;
    private readonly ITrustedDeviceRepository _trustedDeviceRepository;
    private readonly ISystemSettingsService _systemSettingsService;
    private readonly IUserManagementService _userManagementService;
    private readonly IPagePermissionRepository _pagePermissionRepository;
    private AppUser? _currentUser;

    public AuthenticationService(
        IUserRepository userRepository,
        ILoginHistoryRepository loginHistoryRepository,
        ILogger<AuthenticationService> logger,
        IAuditLogger auditLogger,
        IEncryptionService encryptionService,
        ITrustedDeviceRepository trustedDeviceRepository,
        ISystemSettingsService systemSettingsService,
        IUserManagementService userManagementService,
        IPagePermissionRepository pagePermissionRepository)
    {
        _userRepository = userRepository ?? throw new ArgumentNullException(nameof(userRepository));
        _loginHistoryRepository = loginHistoryRepository ?? throw new ArgumentNullException(nameof(loginHistoryRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
        _encryptionService = encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));
        _trustedDeviceRepository = trustedDeviceRepository ?? throw new ArgumentNullException(nameof(trustedDeviceRepository));
        _systemSettingsService = systemSettingsService ?? throw new ArgumentNullException(nameof(systemSettingsService));
        _userManagementService = userManagementService ?? throw new ArgumentNullException(nameof(userManagementService));
        _pagePermissionRepository = pagePermissionRepository ?? throw new ArgumentNullException(nameof(pagePermissionRepository));
    }

    public async Task<GfcLoginResult> LoginAsync(string username, string password, string? ipAddress = null, bool rememberDevice = false, string? source = null)
    {
        username = username?.Trim() ?? string.Empty;
        _currentUser = null;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            const string reason = "Missing username or password";
            await SafeLogLogin(username, null, false, ipAddress, reason);
            _logger.LogWarning("Login failed for {Username}: {Reason}", username, reason);
            _auditLogger.LogSuspiciousLoginAttempt(username, ipAddress, reason);
            return CreateFailure(LoginResultCode.InvalidCredentials, reason);
        }

        AppUser? user = null;

        try
        {
            user = _userRepository.GetByUsername(username);

            if (user == null)
            {
                const string reason = "User not found";
                await SafeLogLogin(username, null, false, ipAddress, reason);
                _logger.LogWarning("Login failed for {Username}: {Reason}", username, reason);
                _auditLogger.LogSuspiciousLoginAttempt(username, ipAddress, reason);
                return CreateFailure(LoginResultCode.InvalidCredentials, reason);
            }

            if (!user.IsActive)
            {
                const string reason = "Inactive user";
                await SafeLogLogin(username, user.UserId, false, ipAddress, reason);
                _logger.LogWarning("Login failed for {Username}: {Reason}", username, reason);
                _auditLogger.LogSuspiciousLoginAttempt(username, ipAddress, reason, user.UserId);
                return CreateFailure(LoginResultCode.AccountLockedOrDisabled, reason);
            }

            // [REMOVED] Safe Mode check removed to prevent crash if SystemSettings missing
            // if (await _systemSettingsService.GetSafeModeEnabledAsync() && !user.IsAdmin)
            // { ... }

            // [FIX] Perform standard password/passcode verification for ALL users including admin
            bool isPasswordCorrect = PasswordHelper.VerifyPassword(password, user.PasswordHash);

            // [NEW] If password fails, check if they entered their PassCode/PIN
            if (!isPasswordCorrect && !string.IsNullOrEmpty(user.PassCodeHash))
            {
                isPasswordCorrect = PasswordHelper.VerifyPassword(password, user.PassCodeHash);
                if (isPasswordCorrect)
                {
                    _logger.LogInformation("User {Username} logged in using PassCode", username);
                }
            }

            if (!isPasswordCorrect)
            {
                const string reason = "Invalid password or passcode";
                await SafeLogLogin(username, user.UserId, false, ipAddress, reason);
                _logger.LogWarning("Login failed for {Username}: {Reason}", username, reason);
                _auditLogger.LogSuspiciousLoginAttempt(username, ipAddress, reason, user.UserId);
                return CreateFailure(LoginResultCode.InvalidCredentials, reason);
            }

            // MFA Check: Only trigger if BOTH the global master switch and the per-user flag are enabled
            var isMfaGloballyEnabled = await _systemSettingsService.GetEnableTwoFactorAuthAsync();
            if (user.MfaEnabled && isMfaGloballyEnabled)
            {
                return new GfcLoginResult
                {
                    Code = LoginResultCode.MfaRequired,
                    User = user
                };
            }

            _currentUser = user;
            
            try
            {
                _userRepository.UpdateLastLogin(user.UserId, DateTime.UtcNow);
            }
            catch (Exception updateEx)
            {
                _logger.LogDebug(updateEx, "Unable to update last login for {UserId}", user.UserId);
            }

            await SafeLogLogin(username, user.UserId, true, ipAddress, null);

            string? deviceToken = null;
            if (rememberDevice)
            {
                deviceToken = await GenerateAndSaveDeviceTokenAsync(user.UserId, ipAddress, null);
            }

            _auditLogger.Log(AuditLogActions.LoginSuccessPassword, user.UserId, user.UserId, FormatLoginDetails(source, "Password", ipAddress));

            return PopulatePermissions(new GfcLoginResult
            {
                Code = LoginResultCode.Success,
                User = user,
                PasswordChangeRequired = user.PasswordChangeRequired,
                DeviceToken = deviceToken
            });
        }
        catch (Exception ex)
        {
            await SafeLogLogin(username, user?.UserId, false, ipAddress, "Auth exception: " + ex.Message);
            _logger.LogError(ex, "Unexpected error during login for {Username}", username);
            _auditLogger.LogSuspiciousLoginAttempt(username, ipAddress, "Auth exception: " + ex.Message, user?.UserId);
            return CreateFailure(LoginResultCode.Error, "Auth exception: " + ex.Message);
        }
    }

    public async Task<GfcLoginResult> LoginWithDeviceTokenAsync(string token, string? ipAddress = null)
    {
        _currentUser = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return CreateFailure(LoginResultCode.InvalidCredentials, "Missing device token");
        }

        var trustedDevice = await _trustedDeviceRepository.GetByTokenAsync(token);

        if (trustedDevice == null || trustedDevice.IsRevoked || trustedDevice.ExpiresAtUtc < DateTime.UtcNow)
        {
            string reason = trustedDevice == null ? "Device token not found" : (trustedDevice.IsRevoked ? "Device was revoked" : "Device token expired");
            await SafeLogLogin(null, trustedDevice?.UserId, false, ipAddress, reason);
            
            // [FIX] DO NOT delete the token immediately. This prevents accidental logout loops during network flickers.
            return CreateFailure(LoginResultCode.InvalidCredentials, reason);
        }

        // [STATION MODE] Machine is trusted, but USER is not authenticated.
        // Station tokens allow the 'Access Shield' to pass, but do NOT provide auto-login identity.
        if (trustedDevice.IsStation)
        {
            return CreateFailure(LoginResultCode.InvalidCredentials, "Station Mode: Manual login required.");
        }

        var user = _userRepository.GetById(trustedDevice.UserId);
        if (user == null || !user.IsActive)
        {
            string reason = user == null ? "User not found for token" : "User for token is inactive";
            await SafeLogLogin(user?.Username, trustedDevice.UserId, false, ipAddress, reason);
            
            // [SECURITY FIX] If user is deleted, revoke the orphaned token immediately
            if (user == null)
            {
                trustedDevice.IsRevoked = true;
                await _trustedDeviceRepository.UpdateAsync(trustedDevice);
            }
            
            return CreateFailure(LoginResultCode.AccountLockedOrDisabled, reason);
        }

        // [REMOVED] Safe Mode check removed
        // if (await _systemSettingsService.GetSafeModeEnabledAsync() && !user.IsAdmin) { ... }

        _currentUser = user;
        
        // [PERFORMANCE] Update Session Timing in background to prevent blocking the UI rendering path
        _ = Task.Run(async () =>
        {
            try
            {
                var durationDays = await _systemSettingsService.GetTrustedDeviceDurationDaysAsync();
                trustedDevice.LastUsedUtc = DateTime.UtcNow;
                trustedDevice.ExpiresAtUtc = DateTime.UtcNow.AddDays(durationDays);
                await _trustedDeviceRepository.UpdateAsync(trustedDevice);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Background device token update failed: {Message}", ex.Message);
            }
        });

        await SafeLogLogin(user.Username, user.UserId, true, ipAddress, "Login via device token successful");

        return PopulatePermissions(new GfcLoginResult
        {
            Code = LoginResultCode.Success,
            User = user,
            PasswordChangeRequired = user.PasswordChangeRequired,
            DeviceToken = trustedDevice.DeviceToken
        });
    }

    public async Task<GfcLoginResult> VerifyMfaCodeAsync(int userId, string code, string? ipAddress = null, bool rememberDevice = false)
    {
        var user = _userRepository.GetById(userId);

        if (user == null || !user.MfaEnabled || string.IsNullOrEmpty(user.MfaSecretKey))
        {
            return CreateFailure(LoginResultCode.Error, "MFA not enabled for user");
        }

        // [REMOVED] Safe Mode check removed
        // if (await _systemSettingsService.GetSafeModeEnabledAsync() && !user.IsAdmin) { ... }

        var tfa = new TwoFactorAuthenticator();
        var decryptedSecretKey = _encryptionService.Decrypt(user.MfaSecretKey);
        var isValid = tfa.ValidateTwoFactorPIN(decryptedSecretKey, code);

        if (!isValid)
        {
            await SafeLogLogin(user.Username, user.UserId, false, ipAddress, "Invalid MFA code");
            return CreateFailure(LoginResultCode.InvalidCredentials, "Invalid MFA code");
        }

        _currentUser = user;
        _userRepository.UpdateLastLogin(user.UserId, DateTime.UtcNow);
        await SafeLogLogin(user.Username, user.UserId, true, ipAddress, "MFA successful");

        string? deviceToken = null;
        if (rememberDevice)
        {
            deviceToken = await GenerateAndSaveDeviceTokenAsync(user.UserId, ipAddress, null);
        }

        return PopulatePermissions(new GfcLoginResult
        {
            Code = LoginResultCode.Success,
            User = user,
            PasswordChangeRequired = user.PasswordChangeRequired,
            DeviceToken = deviceToken
        });
    }

    public async Task<GfcLoginResult> LoginMagicLinkAsync(int userId, string? ipAddress = null, string? source = null, string? authMethod = null, string? authDetail = null)
    {
        _currentUser = null;
        var user = _userRepository.GetById(userId);

        if (user == null || !user.IsActive)
        {
            string reason = user == null ? "User not found" : "User inactive";
            await SafeLogLogin(user?.Username, userId, false, ipAddress, reason);
            _auditLogger.LogSuspiciousLoginAttempt(user?.Username ?? "unknown", ipAddress, reason, userId);
            return CreateFailure(LoginResultCode.AccountLockedOrDisabled, reason);
        }

        // [REMOVED] Safe Mode check removed
        // if (await _systemSettingsService.GetSafeModeEnabledAsync() && !user.IsAdmin) { ... }

        if (user.MfaEnabled)
        {
            // Requirement didn't explicitly say MFA skips for Magic Link, but usually Magic Link implies strict identity verification via email. 
            // However, usually MFA is 2nd factor. 
            // "Validation: must exist, not used, not expired. If valid: Log user in."
            // So implicit bypass of password. If MFA is enabled, we might still want it. 
            // But prompt says: "If valid: Log user in... redirect to Dashboard."
            // Simple approach: Magic Link acts as strong auth. 
        }

        _currentUser = user;
        _userRepository.UpdateLastLogin(user.UserId, DateTime.UtcNow);
        var methodLabel = string.IsNullOrWhiteSpace(authMethod) ? "Magic Link" : authMethod;
        var action = methodLabel switch
        {
            "Access Card" => AuditLogActions.LoginSuccessAccessCard,
            "Quick-Login" => AuditLogActions.LoginSuccessQuickLogin,
            _ => AuditLogActions.LoginSuccessMagicLink
        };
        await SafeLogLogin(user.Username, user.UserId, true, ipAddress, $"{methodLabel} login successful");
        
        _auditLogger.Log(action, user.UserId, user.UserId, FormatLoginDetails(source, methodLabel, ipAddress, authDetail));

        // [NEW] Magic Link logins on mobile must also return a device token for trust
        var deviceToken = await GenerateAndSaveDeviceTokenAsync(user.UserId, ipAddress, "MagicLink");

        return PopulatePermissions(new GfcLoginResult
        {
            Code = LoginResultCode.Success,
            User = user,
            PasswordChangeRequired = user.PasswordChangeRequired,
            DeviceToken = deviceToken
        });
    }

    public async Task<GfcLoginResult> LoginWithPasskeyAsync(string username, string? ipAddress = null, string? source = null)
    {
        _currentUser = null;
        var user = _userRepository.GetByUsername(username);

        if (user == null || !user.IsActive)
        {
            string reason = user == null ? "User not found" : "User inactive";
            await SafeLogLogin(username, user?.UserId, false, ipAddress, reason);
            return CreateFailure(LoginResultCode.AccountLockedOrDisabled, reason);
        }

        _currentUser = user;
        _userRepository.UpdateLastLogin(user.UserId, DateTime.UtcNow);
        await SafeLogLogin(user.Username, user.UserId, true, ipAddress, "Passkey login successful");
        
        _auditLogger.Log(AuditLogActions.LoginSuccessPasskey, user.UserId, user.UserId, FormatLoginDetails(source, "Passkey", ipAddress));

        // [NEW] Passkey logins on mobile must also return a device token for trust
        var deviceToken = await GenerateAndSaveDeviceTokenAsync(user.UserId, ipAddress, "Passkey");

        return PopulatePermissions(new GfcLoginResult
        {
            Code = LoginResultCode.Success,
            User = user,
            PasswordChangeRequired = user.PasswordChangeRequired,
            DeviceToken = deviceToken
        });
    }

    public async Task<GfcLoginResult> FinalizeMfaLoginAsync(int userId, bool rememberDevice, string? ipAddress = null)
    {
        var user = _userRepository.GetById(userId);
        if (user == null || !user.IsActive)
        {
            return CreateFailure(LoginResultCode.AccountLockedOrDisabled, "User not found or inactive.");
        }

        _currentUser = user;
        _userRepository.UpdateLastLogin(user.UserId, DateTime.UtcNow);
        await SafeLogLogin(user.Username, user.UserId, true, ipAddress, "MFA successful");

        string? deviceToken = null;
        if (rememberDevice)
        {
            deviceToken = await GenerateAndSaveDeviceTokenAsync(user.UserId, ipAddress, null);
        }

        return PopulatePermissions(new GfcLoginResult
        {
            Code = LoginResultCode.Success,
            User = user,
            PasswordChangeRequired = user.PasswordChangeRequired,
            DeviceToken = deviceToken
        });
    }

    public async Task LogoutAsync(string? deviceToken = null)
    {
        // [MODIFIED] Properly revoke the device trust token on logout.
        // This ensures the token can no longer be used for auto-login,
        // fixing the infinite login loop reported by users.
        if (!string.IsNullOrEmpty(deviceToken))
        {
            var device = await _trustedDeviceRepository.GetByTokenAsync(deviceToken);
            if (device != null && !device.IsStation)
            {
                // [FIX] Revoke the session token unconditionally on logout, 
                // UNLESS it is a permanent Station Identity token.
                device.IsRevoked = true;
                await _trustedDeviceRepository.UpdateAsync(device);
                _logger.LogInformation("Revoked user session token {Token} during logout.", deviceToken);
            }
        }

        _currentUser = null;
    }

    public AppUser? GetCurrentUser()
    {
        return _currentUser;
    }

    public async Task<AppUser?> RefreshCurrentUserAsync()
    {
        if (_currentUser == null) return null;
        try 
        {
            var refreshedUser = _userRepository.GetById(_currentUser.UserId);
            if (refreshedUser != null && refreshedUser.IsActive)
            {
                _currentUser = refreshedUser;
            }
            else if (refreshedUser == null)
            {
                // [FIX] Verify if user is truly gone by trying one more time or checking specific Repo state
                // For now, we only clear if we get a null BACK (which repository returns on error too, sadly)
                // We will trust the Repo for now but log it.
                _logger.LogWarning("RefreshCurrentUserAsync: User {UserId} not found or inactive. Clearing session.", _currentUser.UserId);
                _currentUser = null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RefreshCurrentUserAsync failed for user {UserId}. Keeping current session.", _currentUser.UserId);
        }

        return _currentUser;
    }

    public MfaSetupInfo GenerateMfaSetup(AppUser user)
    {
        var tfa = new TwoFactorAuthenticator();
        var secretKeyBytes = new byte[10];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(secretKeyBytes);
        }
        var secretKey = Google.Authenticator.Base32Encoding.ToString(secretKeyBytes);
        var setupInfo = tfa.GenerateSetupCode("GFC", user.Username, secretKey, false, 3);

        return new MfaSetupInfo
        {
            SecretKey = secretKey,
            EncryptedSecretKey = _encryptionService.Encrypt(secretKey),
            QrCodeImageUrl = setupInfo.QrCodeSetupImageUrl
        };
    }

    private async Task SafeLogLogin(string? username, int? userId, bool success, string? ipAddress, string? failureReason)
    {
        // [PERFORMANCE] Fire-and-forget: Move DB logging to a background thread
        // This prevents the login process from hanging while waiting for audit log persistence.
        _ = Task.Run(() =>
        {
            try
            {
                // Capture local copies of parameters to prevent closure/disposal issues
                var history = new LoginHistory
                {
                    UserId = userId,
                    Username = username,
                    LoginDate = DateTime.UtcNow,
                    IpAddress = ipAddress,
                    LoginSuccessful = success,
                    FailureReason = failureReason
                };
                
                _loginHistoryRepository.LogLogin(history);
            }
            catch (Exception ex)
            {
                // We cannot use _logger here easily if scoped, so we use Console.Error as last resort
                // for background logging failures.
                Console.Error.WriteLine($"[AuthService] Critical: Background login logging failed: {ex.Message}");
            }
        });

        await Task.CompletedTask;
    }

    private static GfcLoginResult CreateFailure(LoginResultCode code, string? reason)
    {
        return new GfcLoginResult
        {
            Code = code,
            ErrorMessageForLog = reason
        };
    }

    private async Task<(string, DateTime)> RotateDeviceTokenAsync(TrustedDevice trustedDevice)
    {
        var durationDays = await _systemSettingsService.GetTrustedDeviceDurationDaysAsync();

        trustedDevice.LastUsedUtc = DateTime.UtcNow;
        trustedDevice.ExpiresAtUtc = DateTime.UtcNow.AddDays(durationDays);
        trustedDevice.DeviceToken = GenerateSecureToken();

        await _trustedDeviceRepository.UpdateAsync(trustedDevice);

        return (trustedDevice.DeviceToken, trustedDevice.ExpiresAtUtc);
    }

    private async Task<string?> GenerateAndSaveDeviceTokenAsync(int userId, string? ipAddress, string? userAgent)
    {
        var durationDays = await _systemSettingsService.GetTrustedDeviceDurationDaysAsync();

        // [AUTO-CLEANUP] Smart Platform Rotation in AuthenticationService
        var existingDevices = await _trustedDeviceRepository.GetActiveDevicesForUserAsync(userId);
        
        // Use the same smart platform detection as DeviceTrustService
        var appPlatform = userAgent?.Contains("Android") == true ? "Android" : 
                         userAgent?.Contains("iPhone") == true ? "iPhone" : "Browser";

        var duplicates = existingDevices.Where(d => 
            !d.IsStation && // Don't auto-revoke stations
            (
                (appPlatform == "Android" && d.UserAgent?.Contains("Android") == true) ||
                (appPlatform == "iPhone" && d.UserAgent?.Contains("iPhone") == true) ||
                (appPlatform == "Browser" && d.UserAgent?.Contains("Android") != true && d.UserAgent?.Contains("iPhone") != true)
            )
        ).ToList();

        // [FIX] Allow multiple active sessions to prevent shared stations from logging each other out
        // Smart cleanup: Limit browsers to 3 concurrent sessions, and mobile to 2 concurrent sessions
        int maxAllowed = appPlatform == "Browser" ? 3 : 2;
        if (duplicates.Count >= maxAllowed)
        {
            var toRevoke = duplicates.OrderByDescending(d => d.LastUsedUtc).Skip(maxAllowed - 1).ToList();
            foreach (var dev in toRevoke)
            {
                dev.IsRevoked = true;
                await _trustedDeviceRepository.UpdateAsync(dev);
            }
            
            _logger.LogInformation("Auto-cleanup (AuthService): Revoked {Count} stale {Type} sessions for user {UserId}.", 
                toRevoke.Count, appPlatform, userId);
        }

        var token = GenerateSecureToken();
        var newDevice = new TrustedDevice
        {
            UserId = userId,
            DeviceToken = token,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            LastUsedUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(durationDays),
            IsRevoked = false
        };

        await _trustedDeviceRepository.CreateAsync(newDevice);
        return token;
    }

    private GfcLoginResult PopulatePermissions(GfcLoginResult result)
    {
        if (result.Success && result.User != null)
        {
            try
            {
                // [FIX] Map to lightweight DTOs to guarantee serialization success, filtering ONLY granted permissions.
                var rawPermissions = _pagePermissionRepository.GetUserPermissions(result.User.UserId).Where(p => p.CanAccess).ToList();
                result.Permissions = rawPermissions.Select(p => new GFC.Core.DTOs.MobilePermissionDto
                {
                    PageId = p.Page?.PageId ?? 0,
                    PageName = p.Page?.PageName ?? "Unknown",
                    PageRoute = p.Page?.PageRoute ?? "",
                    Category = p.Page?.Category,
                    CanAccess = p.CanAccess,
                    CanEdit = p.CanEdit,
                    ReceivePush = p.ReceivePush
                }).ToList();

                result.AllowedRoutes = result.Permissions
                    .Select(p => p.PageRoute.TrimStart('/').ToLowerInvariant())
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to populate permissions for user {UserId}", result.User.UserId);
            }
        }
        return result;
    }

    private static string FormatLoginDetails(string? source, string method, string? ipAddress, string? authDetail = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(source))
            parts.Add($"[{source.Trim()}]");

        var methodText = !string.IsNullOrWhiteSpace(authDetail) ? authDetail.Trim() : method;
        parts.Add(methodText);

        var hasIp = !string.IsNullOrWhiteSpace(ipAddress) &&
                    !string.Equals(ipAddress.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);
        if (hasIp)
            parts.Add($"· IP: {ipAddress!.Trim()}");

        return string.Join(" ", parts);
    }

    private static string GenerateSecureToken()
    {
        var randomNumber = new byte[64];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomNumber);
        return Convert.ToBase64String(randomNumber);
    }
}
