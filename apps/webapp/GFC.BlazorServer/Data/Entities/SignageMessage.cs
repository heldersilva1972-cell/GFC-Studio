using System;
using System.ComponentModel.DataAnnotations;

namespace GFC.BlazorServer.Data.Entities;

public class SignageMessage
{
    public int Id { get; set; }

    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    public string? Body { get; set; }

    [MaxLength(500)]
    public string? ImageUrl { get; set; }

    /// <summary>
    /// Message | ImageWithText | FullPhoto | PhotoSlideshow
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string SlideType { get; set; } = "Message";

    /// <summary>
    /// Default | Gold | Midnight | Emerald | Crimson | AlertRed | SpotlightGold | CleanLight | RoyalEvent
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string Theme { get; set; } = "Default";

    /// <summary>
    /// None | BorderGlow | AccentBar | AmbientGlow
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string PulseStyle { get; set; } = "None";

    /// <summary>
    /// Hex color for pulsing border/glow effects (e.g., #fbbf24).
    /// </summary>
    [Required]
    [MaxLength(20)]
    public string PulseColor { get; set; } = "#fbbf24";

    /// <summary>
    /// Slow | Medium | Alert
    /// </summary>
    [Required]
    [MaxLength(20)]
    public string PulseSpeed { get; set; } = "Medium";

    /// <summary>
    /// None | PopIn | SlideUp | Shimmer
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string EntranceAnimation { get; set; } = "None";

    /// <summary>
    /// Dark | Open | Colored | Poster
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string CardStyle { get; set; } = "Dark";

    /// <summary>
    /// Optional hex color override for the message card background (e.g., #fde047).
    /// When null/empty, uses the selected Theme and CardStyle default.
    /// </summary>
    [MaxLength(20)]
    public string? CardColor { get; set; }

    /// <summary>
    /// Normal | Large | ExtraLarge | Huge
    /// </summary>
    [Required]
    [MaxLength(20)]
    public string TextSize { get; set; } = "Normal";

    /// <summary>
    /// Split | Overlay (applies to ImageWithText)
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string ImageLayout { get; set; } = "Split";

    /// <summary>
    /// JSON array of image URLs used when SlideType == "PhotoSlideshow".
    /// </summary>
    public string? GalleryJson { get; set; }

    /// <summary>
    /// Seconds each photo displays inside a PhotoSlideshow slide.
    /// </summary>
    public int SlideDurationSeconds { get; set; } = 10;

    public int DisplayOrder { get; set; } = 0;

    public int DurationSeconds { get; set; } = 10;

    public DateTime? StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>
    /// When true, this slide is also included in GET /api/pos/customer-displays/active.
    /// </summary>
    public bool ShowOnCustomerDisplay { get; set; } = false;

    /// <summary>
    /// Optional shorter title override used only on the POS Customer Facing Display.
    /// When null/empty, Title is reused.
    /// </summary>
    [MaxLength(150)]
    public string? CustomerDisplayTitle { get; set; }

    /// <summary>
    /// Optional shorter message override used only on the POS Customer Facing Display.
    /// When null/empty, Body is reused.
    /// </summary>
    [MaxLength(500)]
    public string? CustomerDisplayMessage { get; set; }

    /// <summary>
    /// Optional POS Customer Facing Display theme override (ClubInfo, Bakery, Notice, Event, Promo, Teal, Sunset, Rose, Charcoal, Slate).
    /// When null/empty, maps from the TV slide Theme.
    /// </summary>
    [MaxLength(30)]
    public string? CustomerDisplayTheme { get; set; }

    /// <summary>
    /// Optional top pill badge tag on the POS Customer Facing Display (e.g., "ORDER NOW!", "SPECIAL").
    /// </summary>
    [MaxLength(100)]
    public string? CustomerDisplayBadge { get; set; }

    /// <summary>
    /// Optional preset icon key matching CustomerDisplay.razor (e.g., "dues", "bingo", "beer", "calendar").
    /// </summary>
    [MaxLength(100)]
    public string? CustomerDisplayIcon { get; set; }

    [MaxLength(100)]
    public string? CreatedBy { get; set; }

    [MaxLength(100)]
    public string? UpdatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
