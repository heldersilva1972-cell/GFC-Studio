using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using GFC.BlazorServer.Services.Signage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GFC.BlazorServer.Middleware;

/// <summary>
/// Restricts /display, /api/board, and /signage-uploads to configured IP/CIDR ranges.
/// Runs BEFORE UseForwardedHeaders() and UseStaticFiles() so it can inspect the raw
/// connection and proxy headers directly.
///
/// - When Signage:TrustCloudflareHeaders == false (WireGuard VPN / LAN-only mode),
///   any request containing proxy/tunnel headers is immediately rejected with 403.
/// - When Signage:TrustCloudflareHeaders == true (offsite Smart TV via Cloudflare Tunnel),
///   CF-Connecting-IP (when present) is validated against the allowed building IP/CIDR list.
/// </summary>
public sealed class SignageNetworkGuardMiddleware
{
    private static readonly string[] ProtectedPrefixes =
    {
        "/display",
        "/api/board",
        "/signage-uploads"
    };

    private static readonly string[] ProxyHeaders =
    {
        "CF-Connecting-IP",
        "CF-Ray",
        "X-Forwarded-For",
        "X-Forwarded-Host",
        "X-Forwarded-Proto",
        "Forwarded"
    };

    private readonly RequestDelegate _next;
    private readonly ILogger<SignageNetworkGuardMiddleware> _logger;

    public SignageNetworkGuardMiddleware(RequestDelegate next, ILogger<SignageNetworkGuardMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ISignageService signageService,
        IOptionsMonitor<SignageOptions> optionsMonitor)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!IsProtectedPath(path))
        {
            await _next(context);
            return;
        }

        var options = optionsMonitor.CurrentValue;
        IPAddress? clientIp = context.Connection.RemoteIpAddress;

        if (!options.TrustCloudflareHeaders)
        {
            // Strict LAN / WireGuard mode: reject any proxied or tunneled request.
            foreach (var header in ProxyHeaders)
            {
                if (context.Request.Headers.ContainsKey(header))
                {
                    _logger.LogWarning("Blocked proxied signage request to {Path} (header {Header} present).", path, header);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
        }
        else
        {
            // Cloudflare Tunnel mode: prefer Cloudflare's CF-Connecting-IP header.
            if (context.Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIpValues))
            {
                var cfIpStr = cfIpValues.ToString().Split(',').FirstOrDefault()?.Trim();
                if (!IPAddress.TryParse(cfIpStr, out clientIp))
                {
                    _logger.LogWarning("Blocked signage request to {Path}: invalid CF-Connecting-IP '{HeaderValue}'.", path, cfIpStr);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            else if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffValues))
            {
                var xffIpStr = xffValues.ToString().Split(',').FirstOrDefault()?.Trim();
                if (!IPAddress.TryParse(xffIpStr, out clientIp))
                {
                    _logger.LogWarning("Blocked signage request to {Path}: invalid X-Forwarded-For '{HeaderValue}'.", path, xffIpStr);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
        }

        if (clientIp is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (clientIp.IsIPv4MappedToIPv6)
            clientIp = clientIp.MapToIPv4();

        // Logged-in admins/staff previewing uploaded images inside /admin/signage can view
        // /signage-uploads only when authenticated or from an allowed IP; /display and /api/board
        // ALWAYS require an allowed IP regardless of login cookie.
        // If the admin disabled IP checking (relying on the 48-char secret TV token instead),
        // let the request pass through to token authentication.
        if (options.TrustCloudflareHeaders && !await signageService.IsIpRestrictionRequiredAsync(context.RequestAborted))
        {
            await _next(context);
            return;
        }

        var allowedSubnets = await signageService.GetEffectiveAllowedSubnetsAsync(context.RequestAborted);
        if (!IsIpAllowed(clientIp, allowedSubnets))
        {
            _logger.LogWarning("Blocked signage request to {Path} from disallowed IP {ClientIp}.", path, clientIp);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await _next(context);
    }

    private static bool IsProtectedPath(string path)
    {
        foreach (var prefix in ProtectedPrefixes)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsIpAllowed(IPAddress clientIp, IEnumerable<string> cidrs)
    {
        foreach (var raw in cidrs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = raw.Trim();

            if (IPNetwork.TryParse(entry, out var network))
            {
                if (network.Contains(clientIp))
                    return true;
            }
            else if (IPAddress.TryParse(entry, out var singleIp))
            {
                if (singleIp.IsIPv4MappedToIPv6)
                    singleIp = singleIp.MapToIPv4();

                if (singleIp.AddressFamily == clientIp.AddressFamily && singleIp.Equals(clientIp))
                    return true;
            }
        }
        return false;
    }
}
