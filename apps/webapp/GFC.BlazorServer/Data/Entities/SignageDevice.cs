using System;
using System.ComponentModel.DataAnnotations;

namespace GFC.BlazorServer.Data.Entities;

public class SignageDevice
{
    public int Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string DeviceName { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? LocationNote { get; set; }

    /// <summary>
    /// Salted SHA-256 hash in the format "{base64Salt}:{base64Hash}". Plaintext tokens are never stored.
    /// </summary>
    [Required]
    [MaxLength(256)]
    public string AccessTokenHash { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    public DateTime? LastSeenAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
