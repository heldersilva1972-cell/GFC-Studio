using System.Threading;
using System.Threading.Tasks;
using GFC.BlazorServer.Services.Signage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GFC.BlazorServer.Controllers;

/// <summary>
/// Read-only digital signage feed polled by /display TV screens.
/// Network access is enforced by SignageNetworkGuardMiddleware (403 Forbidden).
/// Device token authentication is enforced here via the X-Display-Token header (401 Unauthorized).
/// </summary>
[ApiController]
[Route("api/board")]
[AllowAnonymous]
public sealed class SignageBoardController : ControllerBase
{
    public const string TokenHeaderName = "X-Display-Token";
    private readonly ISignageService _signageService;
    private readonly SignageDisplayStateService _displayState;

    public SignageBoardController(ISignageService signageService, SignageDisplayStateService displayState)
    {
        _signageService = signageService;
        _displayState = displayState;
    }

    [HttpGet]
    public async Task<IActionResult> GetBoard(
        [FromQuery] string? vis = null,
        [FromQuery] string? wl = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        if (!Request.Headers.TryGetValue(TokenHeaderName, out var tokenValues))
            return StatusCode(StatusCodes.Status401Unauthorized);

        var rawToken = tokenValues.ToString();
        var device = await _signageService.ValidateDeviceTokenAsync(rawToken, ct);
        if (device is null)
            return StatusCode(StatusCodes.Status401Unauthorized);

        bool? wakeLockActive = wl switch
        {
            "1" => true,
            "0" => false,
            _ => null
        };

        await _signageService.RecordDeviceSeenAsync(device.Id, ct);
        _displayState.RecordPoll(device.Id, vis, wakeLockActive);

        var board = await _signageService.GetActiveBoardAsync(ct);
        return Ok(board);
    }
}
