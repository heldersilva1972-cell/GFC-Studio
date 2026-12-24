using System.Collections.Generic;

namespace GFC.BlazorServer.Services.Signage;

public class SignageOptions
{
    public const string SectionName = "Signage";

    /// <summary>
    /// Allowed IP addresses or CIDR ranges (e.g. "203.0.113.10/32" for the TV building's public IP,
    /// or "10.8.0.0/24" when using WireGuard VPN). Loopback is included for local admin testing.
    /// Can be overridden without restart from the /admin/signage Settings tab.
    /// </summary>
    public List<string> AllowedSubnets { get; set; } = new() { "127.0.0.1/32", "::1/128" };

    /// <summary>
    /// Base URL used when generating the one-time secret TV bookmark URL.
    /// For offsite TVs over Cloudflare Tunnel use "https://gfc.lovanow.com".
    /// For local LAN / WireGuard VPN use your internal address (e.g. "http://10.8.0.1").
    /// </summary>
    public string DisplayBaseUrl { get; set; } = "https://gfc.lovanow.com";

    /// <summary>
    /// When true (default for offsite TVs via Cloudflare Tunnel), uses CF-Connecting-IP header
    /// to identify the TV building's public IP.
    /// Set to false when switching to WireGuard VPN / LAN-only mode to strictly reject proxy headers.
    /// </summary>
    public bool TrustCloudflareHeaders { get; set; } = true;

    /// <summary>
    /// Default polling interval in seconds for /display.
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 30;
}
