using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GFC.BlazorServer.Data.Entities;
using GFC.Core.Models;

namespace GFC.BlazorServer.Services.Signage;

public sealed record SignageSlideDto(
    string Title,
    string? Body,
    string? ImageUrl,
    string SlideType,
    string Theme,
    string ImageLayout,
    List<string> GalleryUrls,
    int SlideDurationSeconds,
    int DurationSeconds,
    string PulseStyle = "None",
    string PulseColor = "#fbbf24",
    string PulseSpeed = "Medium",
    string EntranceAnimation = "None",
    string CardStyle = "Dark",
    string? CardColor = null,
    string TextSize = "Normal"
);

public sealed record SignageSettingsDto(
    string BoardTitle,
    string StandbySubtitle,
    string? StandbyLogoUrl,
    string DefaultTheme,
    string TransitionStyle,
    int DefaultDurationSeconds,
    int DefaultPhotoSeconds,
    bool ShowClock,
    string ClockFormat,
    string ClockPosition,
    bool ShowProgressBar,
    bool ShowBoardTitleOnSlides,
    bool ShowTicker,
    string? TickerText,
    int PollIntervalSeconds
);

public sealed record SignageBoardResponse(
    string VersionHash,
    string ClientVersion,
    DateTime LastUpdated,
    SignageSettingsDto Settings,
    List<SignageSlideDto> Messages
);

public sealed record CreatedSignageDeviceResult(
    SignageDevice Device,
    string PlaintextToken,
    string BookmarkUrl
);

public interface ISignageService
{
    // Admin - Messages
    Task<List<SignageMessage>> GetAllMessagesAsync(CancellationToken ct = default);
    Task<SignageMessage> SaveMessageAsync(SignageMessage message, CancellationToken ct = default);
    Task DeleteMessageAsync(int id, CancellationToken ct = default);
    Task ToggleMessageActiveAsync(int id, bool isActive, CancellationToken ct = default);
    Task ToggleMessageCustomerDisplayAsync(int id, bool showOnCustomerDisplay, CancellationToken ct = default);
    Task MoveMessageOrderAsync(int id, int direction, CancellationToken ct = default);

    // Admin - Devices
    Task<List<SignageDevice>> GetAllDevicesAsync(CancellationToken ct = default);
    Task<CreatedSignageDeviceResult> CreateDeviceAsync(string deviceName, string? locationNote, string? baseUrlOverride = null, CancellationToken ct = default);
    Task ToggleDeviceEnabledAsync(int id, bool isEnabled, CancellationToken ct = default);
    Task DeleteDeviceAsync(int id, CancellationToken ct = default);

    // Admin - Settings
    Task<SignageSettings> GetSettingsAsync(CancellationToken ct = default);
    Task<SignageSettings> SaveSettingsAsync(SignageSettings settings, CancellationToken ct = default);

    // Admin - Saved Tickers
    Task<List<SignageTicker>> GetAllTickersAsync(CancellationToken ct = default);
    Task<SignageTicker> SaveTickerAsync(SignageTicker ticker, CancellationToken ct = default);
    Task DeleteTickerAsync(int id, CancellationToken ct = default);
    Task ToggleTickerActiveAsync(int id, bool isActive, CancellationToken ct = default);
    Task MoveTickerOrderAsync(int id, int direction, CancellationToken ct = default);

    // Public Board / Token Auth
    Task<SignageDevice?> ValidateDeviceTokenAsync(string? rawToken, CancellationToken ct = default);
    Task RecordDeviceSeenAsync(int deviceId, CancellationToken ct = default);
    Task<SignageBoardResponse> GetActiveBoardAsync(CancellationToken ct = default);

    // Media Upload & Helpers
    Task<string> SaveUploadedImageAsync(Stream stream, string originalFileName, long fileSizeBytes, CancellationToken ct = default);
    List<string> ParseGalleryUrls(string? galleryJson);
    string? SanitizeImageUrl(string? url);
    string BuildBookmarkUrl(string plaintextToken, string? baseUrlOverride = null);
    Task<List<string>> GetEffectiveAllowedSubnetsAsync(CancellationToken ct = default);
    Task<bool> IsIpRestrictionRequiredAsync(CancellationToken ct = default);
    void InvalidateSubnetCache();

    // Legacy POS Customer Screen Announcements (for unified management & migration)
    Task<List<PosCustomerAnnouncement>> GetLegacyCustomerAnnouncementsAsync(CancellationToken ct = default);
    Task SaveLegacyCustomerAnnouncementAsync(PosCustomerAnnouncement announcement, CancellationToken ct = default);
    Task ToggleLegacyCustomerAnnouncementActiveAsync(int id, bool isActive, CancellationToken ct = default);
    Task DeleteLegacyCustomerAnnouncementAsync(int id, CancellationToken ct = default);
    Task<SignageMessage> MoveLegacyAnnouncementToSignageAsync(int legacyId, string? username, CancellationToken ct = default);
}
