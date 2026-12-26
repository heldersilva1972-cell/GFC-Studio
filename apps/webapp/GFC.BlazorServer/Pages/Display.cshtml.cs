using System.Threading;
using System.Threading.Tasks;
using GFC.BlazorServer.Services.Signage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace GFC.BlazorServer.Pages;

[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class DisplayModel : PageModel
{
    private readonly ISignageService _signageService;

    public string DeviceToken { get; private set; } = string.Empty;
    public int PollIntervalSeconds { get; private set; } = 30;
    public string BoardTitle { get; private set; } = "Gloucester Fraternity Club";
    public string StandbySubtitle { get; private set; } = "Welcome — Announcements will appear here shortly";
    public string? StandbyLogoUrl { get; private set; }
    public bool ShowBoardTitleOnSlides { get; private set; } = true;
    public string ClientVersion { get; private set; } = SignageService.ClientVersion;

    public DisplayModel(ISignageService signageService)
    {
        _signageService = signageService;
    }

    public async Task<IActionResult> OnGetAsync([FromQuery] string? token, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        var device = await _signageService.ValidateDeviceTokenAsync(token, ct);
        if (device is null)
        {
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        await _signageService.RecordDeviceSeenAsync(device.Id, ct);

        var settings = await _signageService.GetSettingsAsync(ct);
        DeviceToken = token!.Trim();
        PollIntervalSeconds = settings.PollIntervalSeconds < 10 ? 30 : settings.PollIntervalSeconds;
        BoardTitle = settings.BoardTitle;
        StandbySubtitle = settings.StandbySubtitle;
        StandbyLogoUrl = _signageService.SanitizeImageUrl(settings.StandbyLogoUrl);
        ShowBoardTitleOnSlides = settings.ShowBoardTitleOnSlides;
        ClientVersion = SignageService.ClientVersion;

        return Page();
    }
}
