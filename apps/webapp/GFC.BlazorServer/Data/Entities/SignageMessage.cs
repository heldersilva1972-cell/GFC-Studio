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
    /// Default | Gold | Midnight | Emerald | Crimson
    /// </summary>
    [Required]
    [MaxLength(30)]
    public string Theme { get; set; } = "Default";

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
    public int SlideDurationSeconds { get; set; } = 5;

    public int DisplayOrder { get; set; } = 0;

    public int DurationSeconds { get; set; } = 12;

    public DateTime? StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    public bool IsActive { get; set; } = true;

    [MaxLength(100)]
    public string? CreatedBy { get; set; }

    [MaxLength(100)]
    public string? UpdatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
