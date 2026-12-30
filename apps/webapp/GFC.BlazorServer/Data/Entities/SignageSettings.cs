using System;
using System.ComponentModel.DataAnnotations;

namespace GFC.BlazorServer.Data.Entities;

public class SignageSettings
{
    public int Id { get; set; }

    [Required]
    [MaxLength(120)]
    public string BoardTitle { get; set; } = "Gloucester Fraternity Club";

    [Required]
    [MaxLength(200)]
    public string StandbySubtitle { get; set; } = "Welcome — Announcements will appear here shortly";

    [MaxLength(500)]
    public string? StandbyLogoUrl { get; set; }

    /// <summary>
    /// Gold | Midnight | Emerald | Crimson
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string DefaultTheme { get; set; } = "Gold";

    /// <summary>
    /// Fade | Zoom | Slide
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string TransitionStyle { get; set; } = "Fade";

    public int DefaultDurationSeconds { get; set; } = 10;

    public int DefaultPhotoSeconds { get; set; } = 10;

    public bool ShowClock { get; set; } = true;

    /// <summary>
    /// 12h | 24h
    /// </summary>
    [Required]
    [MaxLength(10)]
    public string ClockFormat { get; set; } = "12h";

    /// <summary>
    /// TopLeft | TopRight | BottomRight
    /// </summary>
    [Required]
    [MaxLength(20)]
    public string ClockPosition { get; set; } = "TopRight";

    public bool ShowProgressBar { get; set; } = true;

    public bool ShowBoardTitleOnSlides { get; set; } = true;

    public bool ShowTicker { get; set; } = false;

    [MaxLength(1000)]
    public string? TickerText { get; set; }

    public int PollIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// When true, /display, /api/board, and /signage-uploads also require the client IP to match
    /// the allowed IP/subnet list. When false, access relies on the 48-char secret TV device token.
    /// </summary>
    public bool RequireIpRestriction { get; set; } = true;

    /// <summary>
    /// Optional comma- or newline-separated IP/CIDR allowlist overriding appsettings.json.
    /// </summary>
    [MaxLength(1000)]
    public string? AllowedSubnetsOverride { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
