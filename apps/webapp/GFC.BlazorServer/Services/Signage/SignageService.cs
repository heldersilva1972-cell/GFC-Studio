using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GFC.BlazorServer.Data;
using GFC.BlazorServer.Data.Entities;
using GFC.Core.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace GFC.BlazorServer.Services.Signage;

public sealed class SignageService : ISignageService
{
    public const string SubnetCacheKey = "Signage:EffectiveAllowedSubnets";
    public const string IpRestrictionCacheKey = "Signage:RequireIpRestriction";
    public static readonly string ClientVersion = ComputeClientVersion();

    private static string ComputeClientVersion()
    {
        try
        {
            var loc = typeof(SignageService).Assembly.Location;
            if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
                return File.GetLastWriteTimeUtc(loc).Ticks.ToString();
        }
        catch { }
        return DateTime.UtcNow.Ticks.ToString();
    }
    private const long MaxUploadBytes = 10 * 1024 * 1024; // 10 MB per image
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IDbContextFactory<GfcDbContext> _dbFactory;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly IOptionsMonitor<SignageOptions> _options;
    private readonly IMemoryCache _cache;

    public SignageService(
        IDbContextFactory<GfcDbContext> dbFactory,
        IWebHostEnvironment env,
        IConfiguration config,
        IOptionsMonitor<SignageOptions> options,
        IMemoryCache cache)
    {
        _dbFactory = dbFactory;
        _env = env;
        _config = config;
        _options = options;
        _cache = cache;
    }

    // ------------------------------------------------------------------------
    // Messages CRUD
    // ------------------------------------------------------------------------
    public async Task<List<SignageMessage>> GetAllMessagesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SignageMessages
            .AsNoTracking()
            .OrderBy(m => m.DisplayOrder)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);
    }

    public async Task<SignageMessage> SaveMessageAsync(SignageMessage message, CancellationToken ct = default)
    {
        message.SlideType = NormalizeSlideType(message.SlideType);
        message.Title = (message.Title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(message.Title)
            && message.SlideType is not ("FullPhoto" or "PhotoSlideshow"))
        {
            throw new ArgumentException("Title is required.");
        }

        message.ImageUrl = SanitizeImageUrl(message.ImageUrl);
        message.DurationSeconds = Math.Clamp(message.DurationSeconds, 3, 300);
        message.SlideDurationSeconds = Math.Clamp(message.SlideDurationSeconds, 2, 120);
        message.Theme = string.Equals(message.Theme, "Default", StringComparison.OrdinalIgnoreCase)
            ? "Default"
            : NormalizeTheme(message.Theme);
        message.PulseStyle = NormalizePulseStyle(message.PulseStyle);
        message.PulseColor = NormalizePulseColor(message.PulseColor);
        message.PulseSpeed = NormalizePulseSpeed(message.PulseSpeed);
        message.EntranceAnimation = NormalizeEntranceAnimation(message.EntranceAnimation);
        message.CardStyle = NormalizeCardStyle(message.CardStyle);
        message.CardColor = NormalizeOptionalHexColor(message.CardColor);
        message.TextSize = NormalizeTextSize(message.TextSize);
        message.ImageLayout = message.ImageLayout is "Overlay" ? "Overlay" : "Split";
        message.CustomerDisplayTitle = string.IsNullOrWhiteSpace(message.CustomerDisplayTitle)
            ? null
            : message.CustomerDisplayTitle.Trim();
        message.CustomerDisplayMessage = string.IsNullOrWhiteSpace(message.CustomerDisplayMessage)
            ? null
            : message.CustomerDisplayMessage.Trim();
        message.CustomerDisplayTheme = string.IsNullOrWhiteSpace(message.CustomerDisplayTheme)
            ? null
            : message.CustomerDisplayTheme.Trim();
        message.CustomerDisplayBadge = string.IsNullOrWhiteSpace(message.CustomerDisplayBadge)
            ? null
            : message.CustomerDisplayBadge.Trim();
        message.CustomerDisplayIcon = string.IsNullOrWhiteSpace(message.CustomerDisplayIcon)
            ? null
            : message.CustomerDisplayIcon.Trim();

        // Sanitize gallery URLs
        var cleanGallery = ParseGalleryUrls(message.GalleryJson)
            .Select(SanitizeImageUrl)
            .Where(u => !string.IsNullOrEmpty(u))
            .Select(u => u!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        message.GalleryJson = cleanGallery.Count > 0 ? JsonSerializer.Serialize(cleanGallery) : null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        if (message.Id == 0)
        {
            if (message.DisplayOrder == 0)
            {
                var maxOrder = await db.SignageMessages.MaxAsync(m => (int?)m.DisplayOrder, ct) ?? -1;
                message.DisplayOrder = maxOrder + 1;
            }
            message.CreatedAt = now;
            message.UpdatedAt = now;
            db.SignageMessages.Add(message);
        }
        else
        {
            var existing = await db.SignageMessages.FirstOrDefaultAsync(m => m.Id == message.Id, ct)
                ?? throw new InvalidOperationException($"Message #{message.Id} not found.");

            existing.Title = message.Title;
            existing.Body = message.Body;
            existing.ImageUrl = message.ImageUrl;
            existing.SlideType = message.SlideType;
            existing.Theme = message.Theme;
            existing.PulseStyle = message.PulseStyle;
            existing.PulseColor = message.PulseColor;
            existing.PulseSpeed = message.PulseSpeed;
            existing.EntranceAnimation = message.EntranceAnimation;
            existing.CardStyle = message.CardStyle;
            existing.CardColor = message.CardColor;
            existing.TextSize = message.TextSize;
            existing.ImageLayout = message.ImageLayout;
            existing.GalleryJson = message.GalleryJson;
            existing.SlideDurationSeconds = message.SlideDurationSeconds;
            existing.DisplayOrder = message.DisplayOrder;
            existing.DurationSeconds = message.DurationSeconds;
            existing.StartDate = message.StartDate;
            existing.EndDate = message.EndDate;
            existing.IsActive = message.IsActive;
            existing.ShowOnCustomerDisplay = message.ShowOnCustomerDisplay;
            existing.CustomerDisplayTitle = message.CustomerDisplayTitle;
            existing.CustomerDisplayMessage = message.CustomerDisplayMessage;
            existing.CustomerDisplayTheme = message.CustomerDisplayTheme;
            existing.CustomerDisplayBadge = message.CustomerDisplayBadge;
            existing.CustomerDisplayIcon = message.CustomerDisplayIcon;
            existing.UpdatedBy = string.IsNullOrWhiteSpace(message.UpdatedBy) ? existing.UpdatedBy : message.UpdatedBy.Trim();
            existing.UpdatedAt = now;
            message = existing;
        }

        await db.SaveChangesAsync(ct);
        return message;
    }

    public async Task DeleteMessageAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.SignageMessages.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (entity is null) return;
        db.SignageMessages.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    public async Task ToggleMessageActiveAsync(int id, bool isActive, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.SignageMessages.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (entity is null) return;
        entity.IsActive = isActive;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task ToggleMessageCustomerDisplayAsync(int id, bool showOnCustomerDisplay, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.SignageMessages.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (entity is null) return;
        entity.ShowOnCustomerDisplay = showOnCustomerDisplay;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task MoveMessageOrderAsync(int id, int direction, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var items = await db.SignageMessages
            .OrderBy(m => m.DisplayOrder)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);

        var idx = items.FindIndex(m => m.Id == id);
        if (idx < 0) return;

        var targetIdx = idx + (direction < 0 ? -1 : 1);
        if (targetIdx < 0 || targetIdx >= items.Count) return;

        (items[idx], items[targetIdx]) = (items[targetIdx], items[idx]);
        var now = DateTime.UtcNow;
        for (int i = 0; i < items.Count; i++)
        {
            items[i].DisplayOrder = i;
            items[i].UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------------
    // Devices & Token Auth
    // ------------------------------------------------------------------------
    public async Task<List<SignageDevice>> GetAllDevicesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SignageDevices
            .AsNoTracking()
            .OrderBy(d => d.DeviceName)
            .ThenBy(d => d.Id)
            .ToListAsync(ct);
    }

    public async Task<CreatedSignageDeviceResult> CreateDeviceAsync(
        string deviceName,
        string? locationNote,
        string? baseUrlOverride = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            throw new ArgumentException("Device name is required.");

        var plaintextToken = GenerateToken();
        var tokenHash = HashToken(plaintextToken);

        var device = new SignageDevice
        {
            DeviceName = deviceName.Trim(),
            LocationNote = string.IsNullOrWhiteSpace(locationNote) ? null : locationNote.Trim(),
            AccessTokenHash = tokenHash,
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow
        };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.SignageDevices.Add(device);
        await db.SaveChangesAsync(ct);

        return new CreatedSignageDeviceResult(
            device,
            plaintextToken,
            BuildBookmarkUrl(plaintextToken, baseUrlOverride));
    }

    public async Task ToggleDeviceEnabledAsync(int id, bool isEnabled, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var device = await db.SignageDevices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return;
        device.IsEnabled = isEnabled;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteDeviceAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var device = await db.SignageDevices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return;
        db.SignageDevices.Remove(device);
        await db.SaveChangesAsync(ct);
    }

    public async Task<SignageDevice?> ValidateDeviceTokenAsync(string? rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return null;

        var trimmed = rawToken.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var enabledDevices = await db.SignageDevices
            .AsNoTracking()
            .Where(d => d.IsEnabled)
            .ToListAsync(ct);

        SignageDevice? matched = null;
        foreach (var device in enabledDevices)
        {
            if (VerifyToken(trimmed, device.AccessTokenHash))
            {
                matched = device;
            }
        }
        return matched;
    }

    public async Task RecordDeviceSeenAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var device = await db.SignageDevices.FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device is null) return;
        device.LastSeenAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------------
    public async Task<SignageSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.SignageSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        if (existing is not null)
            return existing;

        return new SignageSettings
        {
            PollIntervalSeconds = Math.Clamp(_options.CurrentValue.PollIntervalSeconds, 10, 300)
        };
    }

    public async Task<SignageSettings> SaveSettingsAsync(SignageSettings settings, CancellationToken ct = default)
    {
        settings.BoardTitle = string.IsNullOrWhiteSpace(settings.BoardTitle)
            ? "Gloucester Fraternity Club"
            : settings.BoardTitle.Trim();
        settings.StandbySubtitle = string.IsNullOrWhiteSpace(settings.StandbySubtitle)
            ? "Welcome — Announcements will appear here shortly"
            : settings.StandbySubtitle.Trim();
        settings.StandbyLogoUrl = SanitizeImageUrl(settings.StandbyLogoUrl);
        settings.DefaultTheme = NormalizeTheme(settings.DefaultTheme);
        settings.TransitionStyle = settings.TransitionStyle is "Zoom" or "Slide" ? settings.TransitionStyle : "Fade";
        settings.DefaultDurationSeconds = Math.Clamp(settings.DefaultDurationSeconds, 3, 300);
        settings.DefaultPhotoSeconds = Math.Clamp(settings.DefaultPhotoSeconds, 2, 120);
        settings.ClockFormat = settings.ClockFormat is "24h" ? "24h" : "12h";
        settings.ClockPosition = settings.ClockPosition is "TopLeft" or "BottomRight" ? settings.ClockPosition : "TopRight";
        settings.PollIntervalSeconds = Math.Clamp(settings.PollIntervalSeconds, 10, 300);
        settings.TickerText = string.IsNullOrWhiteSpace(settings.TickerText) ? null : settings.TickerText.Trim();
        settings.AllowedSubnetsOverride = string.IsNullOrWhiteSpace(settings.AllowedSubnetsOverride)
            ? null
            : settings.AllowedSubnetsOverride.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.SignageSettings.OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        if (existing is null)
        {
            settings.UpdatedAt = DateTime.UtcNow;
            db.SignageSettings.Add(settings);
            existing = settings;
        }
        else
        {
            existing.BoardTitle = settings.BoardTitle;
            existing.StandbySubtitle = settings.StandbySubtitle;
            existing.StandbyLogoUrl = settings.StandbyLogoUrl;
            existing.DefaultTheme = settings.DefaultTheme;
            existing.TransitionStyle = settings.TransitionStyle;
            existing.DefaultDurationSeconds = settings.DefaultDurationSeconds;
            existing.DefaultPhotoSeconds = settings.DefaultPhotoSeconds;
            existing.ShowClock = settings.ShowClock;
            existing.ClockFormat = settings.ClockFormat;
            existing.ClockPosition = settings.ClockPosition;
            existing.ShowProgressBar = settings.ShowProgressBar;
            existing.ShowBoardTitleOnSlides = settings.ShowBoardTitleOnSlides;
            existing.ShowTicker = settings.ShowTicker;
            existing.TickerText = settings.TickerText;
            existing.PollIntervalSeconds = settings.PollIntervalSeconds;
            existing.RequireIpRestriction = settings.RequireIpRestriction;
            existing.AllowedSubnetsOverride = settings.AllowedSubnetsOverride;
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        InvalidateSubnetCache();
        return existing;
    }

    // ------------------------------------------------------------------------
    // Public Board Payload
    // ------------------------------------------------------------------------
    // ------------------------------------------------------------------------
    // Saved Multiple Tickers
    // ------------------------------------------------------------------------
    public async Task<List<SignageTicker>> GetAllTickersAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SignageTickers
            .AsNoTracking()
            .OrderBy(t => t.DisplayOrder)
            .ThenBy(t => t.Id)
            .ToListAsync(ct);
    }

    public async Task<SignageTicker> SaveTickerAsync(SignageTicker ticker, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ticker.Text))
            throw new ArgumentException("Ticker text is required.");

        ticker.Text = ticker.Text.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        if (ticker.Id == 0)
        {
            var maxOrder = await db.SignageTickers.MaxAsync(t => (int?)t.DisplayOrder, ct) ?? -1;
            ticker.DisplayOrder = maxOrder + 1;
            ticker.CreatedAt = now;
            ticker.UpdatedAt = now;
            db.SignageTickers.Add(ticker);
        }
        else
        {
            var existing = await db.SignageTickers.FirstOrDefaultAsync(t => t.Id == ticker.Id, ct)
                ?? throw new InvalidOperationException($"Ticker #{ticker.Id} not found.");
            existing.Text = ticker.Text;
            existing.IsActive = ticker.IsActive;
            existing.UpdatedBy = string.IsNullOrWhiteSpace(ticker.UpdatedBy) ? existing.UpdatedBy : ticker.UpdatedBy.Trim();
            existing.UpdatedAt = now;
            ticker = existing;
        }

        await db.SaveChangesAsync(ct);
        return ticker;
    }

    public async Task DeleteTickerAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.SignageTickers.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (entity is null) return;
        db.SignageTickers.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    public async Task ToggleTickerActiveAsync(int id, bool isActive, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.SignageTickers.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (entity is null) return;
        entity.IsActive = isActive;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task MoveTickerOrderAsync(int id, int direction, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var items = await db.SignageTickers
            .OrderBy(t => t.DisplayOrder)
            .ThenBy(t => t.Id)
            .ToListAsync(ct);

        var idx = items.FindIndex(t => t.Id == id);
        if (idx < 0) return;

        var targetIdx = idx + (direction < 0 ? -1 : 1);
        if (targetIdx < 0 || targetIdx >= items.Count) return;

        (items[idx], items[targetIdx]) = (items[targetIdx], items[idx]);
        var now = DateTime.UtcNow;
        for (int i = 0; i < items.Count; i++)
        {
            items[i].DisplayOrder = i;
            items[i].UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task<string?> ResolveEffectiveTickerTextAsync(GfcDbContext db, SignageSettings settings, CancellationToken ct)
    {
        try
        {
            var activeTickers = await db.SignageTickers
                .AsNoTracking()
                .Where(t => t.IsActive)
                .OrderBy(t => t.DisplayOrder)
                .ThenBy(t => t.Id)
                .Select(t => t.Text)
                .ToListAsync(ct);

            var clean = activeTickers
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToList();

            if (clean.Count > 0)
                return string.Join("   •   ", clean);

            // If table exists and has rows, respect that 0 are active (don't fall back to stale text)
            if (await db.SignageTickers.AsNoTracking().AnyAsync(ct))
                return null;
        }
        catch
        {
            // Fall back to legacy single SignageSettings.TickerText if table isn't created yet
        }

        return string.IsNullOrWhiteSpace(settings.TickerText) ? null : settings.TickerText.Trim();
    }

    public async Task<SignageBoardResponse> GetActiveBoardAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var settings = await db.SignageSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct)
            ?? new SignageSettings();

        var activeMessages = await db.SignageMessages
            .AsNoTracking()
            .Where(m => m.IsActive
                        && (m.StartDate == null || m.StartDate <= now)
                        && (m.EndDate == null || m.EndDate >= now))
            .OrderBy(m => m.DisplayOrder)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);

        var slides = activeMessages.Select(m => new SignageSlideDto(
            Title: m.Title,
            Body: m.Body,
            ImageUrl: SanitizeImageUrl(m.ImageUrl),
            SlideType: NormalizeSlideType(m.SlideType),
            Theme: m.Theme == "Default" ? NormalizeTheme(settings.DefaultTheme) : NormalizeTheme(m.Theme),
            ImageLayout: m.ImageLayout is "Overlay" ? "Overlay" : "Split",
            GalleryUrls: ParseGalleryUrls(m.GalleryJson)
                .Select(SanitizeImageUrl)
                .Where(u => !string.IsNullOrEmpty(u))
                .Select(u => u!)
                .ToList(),
            SlideDurationSeconds: Math.Clamp(m.SlideDurationSeconds, 2, 120),
            DurationSeconds: Math.Clamp(m.DurationSeconds, 3, 300),
            PulseStyle: NormalizePulseStyle(m.PulseStyle),
            PulseColor: NormalizePulseColor(m.PulseColor),
            PulseSpeed: NormalizePulseSpeed(m.PulseSpeed),
            EntranceAnimation: NormalizeEntranceAnimation(m.EntranceAnimation),
            CardStyle: NormalizeCardStyle(m.CardStyle),
            CardColor: NormalizeOptionalHexColor(m.CardColor),
            TextSize: NormalizeTextSize(m.TextSize)
        )).ToList();

        var settingsDto = new SignageSettingsDto(
            BoardTitle: settings.BoardTitle,
            StandbySubtitle: settings.StandbySubtitle,
            StandbyLogoUrl: SanitizeImageUrl(settings.StandbyLogoUrl),
            DefaultTheme: NormalizeTheme(settings.DefaultTheme),
            TransitionStyle: settings.TransitionStyle,
            DefaultDurationSeconds: settings.DefaultDurationSeconds,
            DefaultPhotoSeconds: settings.DefaultPhotoSeconds,
            ShowClock: settings.ShowClock,
            ClockFormat: settings.ClockFormat,
            ClockPosition: settings.ClockPosition,
            ShowProgressBar: settings.ShowProgressBar,
            ShowBoardTitleOnSlides: settings.ShowBoardTitleOnSlides,
            ShowTicker: settings.ShowTicker,
            TickerText: await ResolveEffectiveTickerTextAsync(db, settings, ct),
            PollIntervalSeconds: Math.Clamp(settings.PollIntervalSeconds, 10, 300)
        );

        var lastUpdated = settings.UpdatedAt;
        foreach (var m in activeMessages)
        {
            if (m.UpdatedAt > lastUpdated) lastUpdated = m.UpdatedAt;
        }
        try
        {
            var latestTicker = await db.SignageTickers.AsNoTracking()
                .MaxAsync(t => (DateTime?)t.UpdatedAt, ct);
            if (latestTicker.HasValue && latestTicker.Value > lastUpdated)
                lastUpdated = latestTicker.Value;
        }
        catch { }

        var canonical = JsonSerializer.Serialize(new { settingsDto, slides }, JsonOptions);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var versionHash = Convert.ToHexString(hashBytes).ToLowerInvariant();

        return new SignageBoardResponse(versionHash, ClientVersion, lastUpdated, settingsDto, slides);
    }

    // ------------------------------------------------------------------------
    // Uploads & Helpers
    // ------------------------------------------------------------------------
    public async Task<string> SaveUploadedImageAsync(Stream stream, string originalFileName, long fileSizeBytes, CancellationToken ct = default)
    {
        if (fileSizeBytes <= 0 || fileSizeBytes > MaxUploadBytes)
            throw new InvalidOperationException("Image must be between 1 byte and 10 MB.");

        var ext = Path.GetExtension(originalFileName ?? string.Empty).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
            throw new InvalidOperationException("Allowed image types: .jpg, .jpeg, .png, .webp, .gif");

        var storageRoot = _config["Storage:Root"];
        var uploadDir = !string.IsNullOrWhiteSpace(storageRoot)
            ? Path.Combine(storageRoot, "Signage")
            : Path.Combine(string.IsNullOrWhiteSpace(_env.WebRootPath)
                ? Path.Combine(_env.ContentRootPath, "wwwroot")
                : _env.WebRootPath, "signage-uploads");
        Directory.CreateDirectory(uploadDir);

        var fileName = $"{Guid.NewGuid():N}{ext}";
        var fullPath = Path.Combine(uploadDir, fileName);

        await using var target = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.CopyToAsync(target, ct);

        return $"/signage-uploads/{fileName}";
    }

    public List<string> ParseGalleryUrls(string? galleryJson)
    {
        if (string.IsNullOrWhiteSpace(galleryJson))
            return new List<string>();

        try
        {
            return JsonSerializer.Deserialize<List<string>>(galleryJson) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    public string? SanitizeImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var trimmed = url.Trim();
        if (trimmed.StartsWith("/", StringComparison.Ordinal) && !trimmed.StartsWith("//", StringComparison.Ordinal))
            return trimmed;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return uri.ToString();
        }

        return null;
    }

    public string BuildBookmarkUrl(string plaintextToken, string? baseUrlOverride = null)
    {
        var baseUrl = (string.IsNullOrWhiteSpace(baseUrlOverride)
                ? _options.CurrentValue.DisplayBaseUrl
                : baseUrlOverride)
            .Trim()
            .TrimEnd('/');

        return $"{baseUrl}/display?token={Uri.EscapeDataString(plaintextToken)}";
    }

    public async Task<List<string>> GetEffectiveAllowedSubnetsAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(SubnetCacheKey, out List<string>? cached) && cached is not null)
            return cached;

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var settings = await db.SignageSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(settings?.AllowedSubnetsOverride))
            {
                var split = settings.AllowedSubnetsOverride
                    .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var entry in split)
                    result.Add(entry);
            }
        }
        catch
        {
            // Fall back to appsettings.json if the SignageSettings table is not created yet.
        }

        if (result.Count == 0 && _options.CurrentValue.AllowedSubnets is not null)
        {
            foreach (var entry in _options.CurrentValue.AllowedSubnets)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                    result.Add(entry.Trim());
            }
        }

        var list = result.ToList();
        _cache.Set(SubnetCacheKey, list, TimeSpan.FromSeconds(30));
        return list;
    }

    public async Task<bool> IsIpRestrictionRequiredAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(IpRestrictionCacheKey, out bool cached))
            return cached;

        bool required = true;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var settings = await db.SignageSettings.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
            if (settings is not null)
                required = settings.RequireIpRestriction;
        }
        catch
        {
            // Fail closed if table/column is not ready yet.
        }

        _cache.Set(IpRestrictionCacheKey, required, TimeSpan.FromSeconds(30));
        return required;
    }

    public void InvalidateSubnetCache()
    {
        _cache.Remove(SubnetCacheKey);
        _cache.Remove(IpRestrictionCacheKey);
    }

    // ------------------------------------------------------------------------
    // Legacy POS Customer Screen Announcements (unified view + 1-click migrate)
    // ------------------------------------------------------------------------
    public async Task<List<PosCustomerAnnouncement>> GetLegacyCustomerAnnouncementsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PosCustomerAnnouncements
            .AsNoTracking()
            .Where(a => !a.IsDeleted)
            .OrderBy(a => a.DisplayOrder)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);
    }

    public async Task SaveLegacyCustomerAnnouncementAsync(PosCustomerAnnouncement announcement, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(announcement.Title))
            throw new ArgumentException("Title is required.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == announcement.Id && !a.IsDeleted, ct)
            ?? throw new InvalidOperationException($"Legacy announcement #{announcement.Id} not found.");

        existing.Title = announcement.Title.Trim();
        existing.Message = announcement.Message?.Trim() ?? string.Empty;
        existing.Theme = string.IsNullOrWhiteSpace(announcement.Theme) ? "ClubInfo" : announcement.Theme.Trim();
        existing.BadgeText = string.IsNullOrWhiteSpace(announcement.BadgeText) ? null : announcement.BadgeText.Trim();
        existing.IconOrImageUrl = string.IsNullOrWhiteSpace(announcement.IconOrImageUrl) ? null : announcement.IconOrImageUrl.Trim();
        existing.StartDate = announcement.StartDate;
        existing.EndDate = announcement.EndDate;
        existing.DisplayOrder = announcement.DisplayOrder;
        existing.IsActive = announcement.IsActive;
        existing.ModifiedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
    }

    public async Task ToggleLegacyCustomerAnnouncementActiveAsync(int id, bool isActive, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, ct);
        if (existing is null) return;
        existing.IsActive = isActive;
        existing.ModifiedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteLegacyCustomerAnnouncementAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, ct);
        if (existing is null) return;
        existing.IsDeleted = true;
        existing.ModifiedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<SignageMessage> MoveLegacyAnnouncementToSignageAsync(int legacyId, string? username, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var legacy = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == legacyId && !a.IsDeleted, ct)
            ?? throw new InvalidOperationException($"Legacy announcement #{legacyId} not found.");

        var trimmedTitle = legacy.Title.Trim();
        var alreadyExists = await db.SignageMessages.AnyAsync(
            m => m.Title.ToLower() == trimmedTitle.ToLower(), ct);
        if (alreadyExists)
            throw new InvalidOperationException($"\"{trimmedTitle}\" is already on the TV Message Board.");

        var maxOrder = await db.SignageMessages.MaxAsync(m => (int?)m.DisplayOrder, ct) ?? -1;
        var now = DateTime.UtcNow;

        var mappedTvTheme = legacy.Theme switch
        {
            "Bakery" or "Sunset" => "Gold",
            "Teal" or "Promo" => "Emerald",
            "Event" or "Rose" => "Crimson",
            _ => "Midnight"
        };

        var migrated = new SignageMessage
        {
            Title = trimmedTitle,
            Body = legacy.Message?.Trim(),
            SlideType = "Message",
            Theme = mappedTvTheme,
            ImageLayout = "Split",
            DurationSeconds = 12,
            SlideDurationSeconds = 5,
            DisplayOrder = maxOrder + 1,
            StartDate = legacy.StartDate,
            EndDate = legacy.EndDate,
            IsActive = false,              // Safely lands in "Saved for Later" until you turn On TV on
            ShowOnCustomerDisplay = false, // Does NOT automatically turn on POS Screen
            CustomerDisplayTitle = null,
            CustomerDisplayMessage = null,
            CustomerDisplayTheme = string.IsNullOrWhiteSpace(legacy.Theme) ? "ClubInfo" : legacy.Theme,
            CustomerDisplayBadge = legacy.BadgeText,
            CustomerDisplayIcon = legacy.IconOrImageUrl,
            CreatedBy = username,
            UpdatedBy = username,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.SignageMessages.Add(migrated);
        await db.SaveChangesAsync(ct);
        return migrated;
    }

    // ------------------------------------------------------------------------
    // Crypto helpers (32-byte random token, per-device salted SHA-256)
    // ------------------------------------------------------------------------
    private const string TokenAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";

    private static string GenerateToken()
    {
        // 48 chars from a 55-char lookalike-free alphabet (~277 bits of entropy, > 32 bytes).
        // Excludes 0/O/o and 1/I/i/L/l so tokens are easy to type on a TV remote.
        var chars = new char[48];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = TokenAlphabet[RandomNumberGenerator.GetInt32(TokenAlphabet.Length)];
        }
        return new string(chars);
    }

    private static string HashToken(string token)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var combined = new byte[salt.Length + tokenBytes.Length];
        Buffer.BlockCopy(salt, 0, combined, 0, salt.Length);
        Buffer.BlockCopy(tokenBytes, 0, combined, salt.Length, tokenBytes.Length);
        var hash = SHA256.HashData(combined);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyToken(string token, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(storedHash))
            return false;

        var parts = storedHash.Split(':');
        if (parts.Length != 2)
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[0]);
            var expectedHash = Convert.FromBase64String(parts[1]);
            var tokenBytes = Encoding.UTF8.GetBytes(token);
            var combined = new byte[salt.Length + tokenBytes.Length];
            Buffer.BlockCopy(salt, 0, combined, 0, salt.Length);
            Buffer.BlockCopy(tokenBytes, 0, combined, salt.Length, tokenBytes.Length);
            var actualHash = SHA256.HashData(combined);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeSlideType(string? slideType) => slideType switch
    {
        "ImageWithText" => "ImageWithText",
        "FullPhoto" => "FullPhoto",
        "PhotoSlideshow" => "PhotoSlideshow",
        _ => "Message"
    };

    private static string NormalizeTheme(string? theme) => theme switch
    {
        "Midnight" => "Midnight",
        "Emerald" => "Emerald",
        "Crimson" => "Crimson",
        "Gold" => "Gold",
        "AlertRed" => "AlertRed",
        "SpotlightGold" => "SpotlightGold",
        "CleanLight" => "CleanLight",
        "RoyalEvent" => "RoyalEvent",
        "BrightGold" => "BrightGold",
        "BrightBlue" => "BrightBlue",
        "BrightGreen" => "BrightGreen",
        "BrightCoral" => "BrightCoral",
        _ => "Gold"
    };

    private static string NormalizeCardStyle(string? cardStyle) => cardStyle switch
    {
        "Open" => "Open",
        "Colored" => "Colored",
        "Poster" => "Poster",
        _ => "Dark"
    };

    private static string NormalizeTextSize(string? textSize) => textSize switch
    {
        "Large" => "Large",
        "ExtraLarge" => "ExtraLarge",
        "Huge" => "Huge",
        _ => "Normal"
    };

    private static string NormalizePulseStyle(string? style) => style switch
    {
        "BorderGlow" => "BorderGlow",
        "AccentBar" => "AccentBar",
        "AmbientGlow" => "AmbientGlow",
        "CardPulse" => "CardPulse",
        "TextPulse" => "TextPulse",
        _ => "None"
    };

    private static string NormalizePulseSpeed(string? speed) => speed switch
    {
        "Slow" => "Slow",
        "Alert" => "Alert",
        _ => "Medium"
    };

    private static string NormalizeEntranceAnimation(string? anim) => anim switch
    {
        "PopIn" => "PopIn",
        "SlideUp" => "SlideUp",
        "Shimmer" => "Shimmer",
        "ZoomOut" => "ZoomOut",
        "SlideRight" => "SlideRight",
        "Bounce" => "Bounce",
        _ => "None"
    };

    private static string NormalizePulseColor(string? color)
    {
        return NormalizeOptionalHexColor(color) ?? "#fbbf24";
    }

    private static string? NormalizeOptionalHexColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        var trimmed = color.Trim();
        if (trimmed.Length == 7 && trimmed[0] == '#')
        {
            for (var i = 1; i < 7; i++)
            {
                if (!Uri.IsHexDigit(trimmed[i])) return null;
            }
            return trimmed.ToLowerInvariant();
        }
        return null;
    }
}
