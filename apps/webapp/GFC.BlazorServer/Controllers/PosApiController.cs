using GFC.Core.Interfaces;
using GFC.Core.Models;
using GFC.Core.DTOs;
using GFC.BlazorServer.Data;
using GFC.BlazorServer.Data.Entities;
using GFC.BlazorServer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace GFC.BlazorServer.Controllers;

[ApiController]
[Route("api/pos")]
[Microsoft.AspNetCore.Authorization.AllowAnonymous] // Login coming in the future
public class PosApiController : ControllerBase
{
    private readonly IDbContextFactory<GfcDbContext> _dbFactory;
    private readonly ILiquorService _liquorService;
    private readonly ILogger<PosApiController> _logger;
    private readonly IPagePermissionRepository _pagePermissionRepo;
    private readonly PosSyncLogService _syncLog;
    private readonly PosTelemetryStateService _telemetryService;

    [HttpGet("debug-pages")]
    public async Task<IActionResult> DebugPages()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var pages = await db.AppPages.ToListAsync();
        var perms = await db.UserPagePermissions
            .Include(p => p.User)
            .Include(p => p.Page)
            .Take(100)
            .Select(p => new { p.PageId, p.UserId, p.User.Username, p.Page.PageRoute, p.CanAccess })
            .ToListAsync();
            
        return Ok(new { Pages = pages, RecentPermissions = perms });
    }

    [HttpGet("debug-menu")]
    public async Task<IActionResult> DebugMenu([FromQuery] string? terminalName = null)
    {
        var steps = new List<string>();
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            steps.Add("DB context created");

            steps.Add("Loading PosTerminal...");
            if (!string.IsNullOrWhiteSpace(terminalName))
            {
                var t = await db.PosTerminals.Include(x => x.MenuProfile).FirstOrDefaultAsync(x => x.TerminalName == terminalName);
                steps.Add($"Terminal: {(t == null ? "not found" : t.TerminalName)}");
            }

            steps.Add("Loading PosCategories (active, non-modifier)...");
            var cats = await db.PosCategories.Where(c => c.IsActive && !c.IsModifierCategory).ToListAsync();
            steps.Add($"PosCategories OK: {cats.Count}");

            steps.Add("Loading modifier categories...");
            var modCats = await db.PosCategories.Where(c => c.IsActive && c.IsModifierCategory).ToListAsync();
            steps.Add($"Modifier categories OK: {modCats.Count}");

            steps.Add("Loading LiquorItems...");
            var liquorItems = await db.LiquorItems.AsNoTracking().ToListAsync();
            steps.Add($"LiquorItems OK: {liquorItems.Count}");

            steps.Add("Loading PosMenuOverrides...");
            var overrides = await db.PosMenuOverrides.AsNoTracking().ToListAsync();
            steps.Add($"PosMenuOverrides OK: {overrides.Count}");

            steps.Add("Building override map...");
            var overrideMap = overrides.GroupBy(o => o.LiquorItemId).ToDictionary(g => g.Key, g => g.First());
            steps.Add($"Override map OK: {overrideMap.Count} entries");

            steps.Add("Loading PosTokens...");
            var tokens = await db.PosTokens.AsNoTracking().Where(t => t.IsActive).ToListAsync();
            steps.Add($"PosTokens OK: {tokens.Count}");

            steps.Add("Loading ActiveEvents (ALL statuses)...");
            var allEvents = await db.ActiveEvents.AsNoTracking().ToListAsync();
            steps.Add($"Total ActiveEvents in DB: {allEvents.Count}");
            foreach (var ev in allEvents)
                steps.Add($"  Event '{ev.Name}' | Status={ev.Status} | IsDeleted={ev.IsDeleted} | Id={ev.Id}");

            steps.Add("Loading ActiveEvents (Open + not deleted)...");
            var activeEvents = await db.ActiveEvents.AsNoTracking()
                .Where(e => e.Status == GFC.Core.Enums.EventTabStatus.Open && !e.IsDeleted)
                .ToListAsync();
            steps.Add($"ActiveEvents OK: {activeEvents.Count}");

            steps.Add("Loading EventTemplates...");
            var templates = await db.EventTemplates.AsNoTracking().Where(t => !t.IsDeleted).ToListAsync();
            steps.Add($"EventTemplates OK: {templates.Count}");

            steps.Add("Loading SystemSettings...");
            var settings = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync();
            steps.Add($"SystemSettings OK: {(settings != null ? "found" : "null")}");

            steps.Add("Building PosMenuDto...");
            var dto = new GFC.Core.DTOs.PosMenuDto
            {
                Categories = cats.Select(c => c.Name).ToList(),
                Items = new(),
                Tokens = tokens,
                ActiveEvents = activeEvents,
                EventTemplates = templates,
                PayoutCategories = new List<string> { "FOOD" },
                ProfileName = "Debug"
            };
            steps.Add("PosMenuDto built OK");

            steps.Add("Serializing to JSON...");
            var json = System.Text.Json.JsonSerializer.Serialize(dto, new System.Text.Json.JsonSerializerOptions
            {
                ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
            steps.Add($"Serialization OK: {json.Length} chars");

            return Ok(new { Success = true, Steps = steps });
        }
        catch (Exception ex)
        {
            steps.Add($"FAILED: {ex.Message}");
            if (ex.InnerException != null) steps.Add($"Inner: {ex.InnerException.Message}");
            return StatusCode(500, new { Success = false, Steps = steps, Error = ex.Message, InnerError = ex.InnerException?.Message });
        }
    }

    [HttpGet("debug-create-event")]
    public async Task<IActionResult> DebugCreateEvent()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        // Create a test event with Open status
        var testEvent = new GFC.Core.Models.ActiveEvent
        {
            Name = "DEBUG_TEST_EVENT",
            Type = GFC.Core.Enums.EventTabType.RunningTab,
            Status = GFC.Core.Enums.EventTabStatus.Open,
            InitialAmount = 0,
            CurrentBalance = 0,
            CreatedAt = DateTime.UtcNow
        };
        db.ActiveEvents.Add(testEvent);
        await db.SaveChangesAsync();

        // Read it back from a fresh context
        using var db2 = await _dbFactory.CreateDbContextAsync();
        var saved = await db2.ActiveEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == testEvent.Id);

        // Clean up
        using var db3 = await _dbFactory.CreateDbContextAsync();
        var toDelete = await db3.ActiveEvents.FindAsync(testEvent.Id);
        if (toDelete != null) { db3.ActiveEvents.Remove(toDelete); await db3.SaveChangesAsync(); }

        return Ok(new
        {
            CreatedWithStatus = testEvent.Status.ToString(),
            CreatedWithStatusInt = (int)testEvent.Status,
            SavedInDbStatus = saved?.Status.ToString() ?? "NOT FOUND",
            SavedInDbStatusInt = saved != null ? (int)saved.Status : -1,
            Match = saved?.Status == GFC.Core.Enums.EventTabStatus.Open
        });
    }

    public PosApiController(
        IDbContextFactory<GfcDbContext> dbFactory,
        ILiquorService liquorService,
        ILogger<PosApiController> logger,
        IPagePermissionRepository pagePermissionRepo,
        PosSyncLogService syncLog,
        PosTelemetryStateService telemetryService)
    {
        _dbFactory = dbFactory;
        _liquorService = liquorService;
        _logger = logger;
        _pagePermissionRepo = pagePermissionRepo;
        _syncLog = syncLog;
        _telemetryService = telemetryService;
    }

    [HttpPost("telemetry")]
    public async Task<IActionResult> RecordTelemetry([FromBody] PosTelemetryDto? telemetry)
    {
        if (telemetry == null || string.IsNullOrWhiteSpace(telemetry.TerminalName))
        {
            return Ok(new PosTelemetryResponseDto());
        }

        var termName = telemetry.TerminalName.Trim();
        _telemetryService.UpdateTelemetry(telemetry);
        TouchTerminalLastSeen(termName, telemetry.AppVersion);

        var resetCmd = _telemetryService.ConsumeResetRetries(termName);
        var forceSyncCmd = _telemetryService.ConsumeForceSync(termName);

        return Ok(new PosTelemetryResponseDto
        {
            Success = true,
            ReceivedAt = DateTime.UtcNow,
            ResetRetriesRequested = resetCmd,
            ForceSyncRequested = forceSyncCmd
        });
    }

    private void TouchTerminalLastSeen(string? terminalName, string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(terminalName)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var db = await _dbFactory.CreateDbContextAsync();
                var searchName = terminalName.Trim();
                var terminal = await db.PosTerminals
                    .FirstOrDefaultAsync(t => !t.IsDeleted && (t.TerminalName == searchName || t.TerminalName.ToLower() == searchName.ToLower()));

                if (terminal != null)
                {
                    terminal.LastSeenAt = DateTime.UtcNow;
                    if (!string.IsNullOrWhiteSpace(appVersion))
                    {
                        if (terminal.AppVersion != appVersion)
                        {
                            terminal.AppVersion = appVersion;
                            terminal.LastUpdatedAt = DateTime.UtcNow;
                        }
                    }
                    await db.SaveChangesAsync();
                }
            }
            catch
            {
                // Ignore background last-seen collision
            }
        });
    }

    [HttpGet("menu")]
    public async Task<IActionResult> GetMenu([FromQuery] string? terminalName = null)
    {
        try 
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            
            int? profileId = null;
            string profileName = "Default Retail (No Profile)";
            if (!string.IsNullOrWhiteSpace(terminalName))
            {
                try
                {
                    var searchName = terminalName.Trim();
                    var terminal = await db.PosTerminals
                        .Include(t => t.MenuProfile)
                        .FirstOrDefaultAsync(t => t.TerminalName.Trim() == searchName);
                    
                    // Fallback to case-insensitive match if not found exactly
                    if (terminal == null)
                    {
                        terminal = await db.PosTerminals
                            .Include(t => t.MenuProfile)
                            .FirstOrDefaultAsync(t => t.TerminalName.ToLower().Trim() == searchName.ToLower());
                    }

                    if (terminal == null)
                    {
                        terminal = new PosTerminal
                        {
                            TerminalName = searchName,
                            MenuProfileId = null,
                            LastSeenAt = DateTime.UtcNow
                        };
                        db.PosTerminals.Add(terminal);
                        try
                        {
                            await db.SaveChangesAsync();
                        }
                        catch (Exception innerEx)
                        {
                            // Clean up tracking of the failed entity
                            db.Entry(terminal).State = EntityState.Detached;
                            // Retrieve the one that was inserted by the concurrent request
                            terminal = await db.PosTerminals
                                .Include(t => t.MenuProfile)
                                .FirstOrDefaultAsync(t => t.TerminalName.ToLower().Trim() == searchName.ToLower());
                            
                            _logger.LogWarning(innerEx, "Handled terminal creation conflict for {TerminalName}", searchName);
                        }
                    }
                    else
                    {
                        if (terminal.IsDeleted)
                        {
                            terminal.IsDeleted = false;
                        }
                        terminal.LastSeenAt = DateTime.UtcNow;
                        try
                        {
                            await db.SaveChangesAsync();
                        }
                        catch (Exception innerEx)
                        {
                            // Ignore concurrency/db conflicts on LastSeenAt updates
                            _logger.LogWarning(innerEx, "Handled terminal update conflict for {TerminalName}", searchName);
                        }
                    }
                    
                    if (terminal != null)
                    {
                        profileId = terminal.MenuProfileId;
                        if (terminal.MenuProfile != null)
                        {
                            profileName = terminal.MenuProfile.Name;
                        }
                    }
                }
                catch (Exception termEx)
                {
                    _logger.LogWarning(termEx, "Error during terminal registration for '{TerminalName}'. Proceeding with default menu profile.", terminalName);
                }
            }

            var categoriesQuery = db.PosCategories
                .Where(c => c.IsActive && !c.IsModifierCategory);

            if (profileId.HasValue)
            {
                categoriesQuery = categoriesQuery.Where(c => c.MenuProfileId == null || c.MenuProfileId == profileId.Value);
            }
            else
            {
                categoriesQuery = categoriesQuery.Where(c => c.MenuProfileId == null);
            }

            var categories = await categoriesQuery
                .OrderBy(c => c.DisplayOrder)
                .Select(c => c.Name)
                .ToListAsync();

            var modifierCategoriesList = await db.PosCategories
                .Where(c => c.IsActive && c.IsModifierCategory)
                .ToListAsync();

            var modifierCategories = modifierCategoriesList.Select(c => c.Name).ToList();

            var flatModifiers = new List<PosModifierDto>();
            foreach (var cat in modifierCategoriesList)
            {
                if (!string.IsNullOrWhiteSpace(cat.ModifiersJson))
                {
                    try
                    {
                        var mods = System.Text.Json.JsonSerializer.Deserialize<List<PosModifierDto>>(cat.ModifiersJson);
                        if (mods != null)
                        {
                            flatModifiers.AddRange(mods);
                        }
                    }
                    catch (Exception jsonEx)
                    {
                        _logger.LogWarning("Failed to deserialize ModifiersJson for category {Id}: {Msg}", cat.Id, jsonEx.Message);
                    }
                }
            }

            var liquorItems = await db.LiquorItems.ToListAsync();
            var overrides = profileId.HasValue 
                ? await db.PosMenuOverrides.Where(o => o.MenuProfileId == profileId.Value).ToListAsync()
                : new List<PosMenuOverride>();

            var overrideMap = overrides.GroupBy(o => o.LiquorItemId).ToDictionary(g => g.Key, g => g.First());

            // Resolve Upstairs / Event Menu Profile for secondary pricing on Downstairs terminals
            var allProfiles = await db.PosMenuProfiles.Where(p => !p.IsDeleted).ToListAsync();
            var upstairsProfile = allProfiles.FirstOrDefault(p => p.Name != null && (p.Name.Contains("Upstairs", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Event", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Hall", StringComparison.OrdinalIgnoreCase)))
                               ?? allProfiles.FirstOrDefault(p => !profileId.HasValue || p.Id != profileId.Value);

            var upstairsPriceMap = new Dictionary<int, decimal>();
            if (upstairsProfile != null && (!profileId.HasValue || upstairsProfile.Id != profileId.Value))
            {
                var upstairsOverrides = await db.PosMenuOverrides
                    .Where(o => o.MenuProfileId == upstairsProfile.Id && o.OverridePrice.HasValue)
                    .ToListAsync();
                foreach (var uo in upstairsOverrides)
                {
                    if (!upstairsPriceMap.ContainsKey(uo.LiquorItemId) && uo.OverridePrice.HasValue)
                    {
                        upstairsPriceMap[uo.LiquorItemId] = uo.OverridePrice.Value;
                    }
                }
            }

            // Also resolve Downstairs / Member Menu Profile in case the Master price (LiquorItem.RetailPrice)
            // was overwritten while editing under the Upstairs profile
            var downstairsProfile = allProfiles.FirstOrDefault(p => p.Name != null && (p.Name.Contains("Downstairs", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Member", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Main", StringComparison.OrdinalIgnoreCase)))
                                 ?? (profileId.HasValue ? allProfiles.FirstOrDefault(p => p.Id == profileId.Value) : null);

            var downstairsPriceMap = new Dictionary<int, decimal>();
            if (downstairsProfile != null && (upstairsProfile == null || downstairsProfile.Id != upstairsProfile.Id))
            {
                var downstairsOverrides = await db.PosMenuOverrides
                    .Where(o => o.MenuProfileId == downstairsProfile.Id && o.OverridePrice.HasValue)
                    .ToListAsync();
                foreach (var dno in downstairsOverrides)
                {
                    if (!downstairsPriceMap.ContainsKey(dno.LiquorItemId) && dno.OverridePrice.HasValue)
                    {
                        downstairsPriceMap[dno.LiquorItemId] = dno.OverridePrice.Value;
                    }
                }
            }
            var resolvedVisibility = new Dictionary<int, bool>();
            foreach (var i in liquorItems)
            {
                bool showInPos = i.ShowInPos && i.IsActive;
                if (overrideMap.TryGetValue(i.Id, out var o) && o.IsVisible.HasValue)
                {
                    showInPos = o.IsVisible.Value;
                }
                resolvedVisibility[i.Id] = showInPos;
            }

            var parentIdsWithChildren = liquorItems
                .Where(x => x.ParentItemId.HasValue && resolvedVisibility.TryGetValue(x.Id, out var cv) && cv && resolvedVisibility.TryGetValue(x.ParentItemId.Value, out var pv) && pv)
                .Select(x => x.ParentItemId.Value)
                .ToHashSet();

            var items = new List<PosItemDto>();

            var posCats = await db.PosCategories.Where(c => c.IsActive && !string.IsNullOrWhiteSpace(c.Name)).ToListAsync();
            var catZGroupMap = posCats
                .GroupBy(c => (c.Name ?? "MISC").Trim().ToUpper(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().ZReportGroup, StringComparer.OrdinalIgnoreCase);

            foreach (var i in liquorItems)
            {
                bool showInPos = resolvedVisibility[i.Id];
                if (i.ParentItemId.HasValue)
                {
                    // Cascade visibility: hide child if parent is hidden
                    bool parentVisible = resolvedVisibility.TryGetValue(i.ParentItemId.Value, out var pv) && pv;
                    if (!parentVisible)
                    {
                        showInPos = false;
                    }
                }

                decimal price = i.RetailPrice;
                string category = i.Category ?? "MISC";
                int displayOrder = i.DisplayOrder;

                if (overrideMap.TryGetValue(i.Id, out var o))
                {
                    if (o.OverridePrice.HasValue)
                    {
                        price = o.OverridePrice.Value;
                    }
                    if (!string.IsNullOrWhiteSpace(o.OverrideCategory))
                    {
                        category = o.OverrideCategory;
                    }
                    if (o.DisplayOrder.HasValue)
                    {
                        displayOrder = o.DisplayOrder.Value;
                    }
                }

                if (showInPos)
                {
                    string displayName = i.Name ?? "";
                    string cleanCat = (category ?? "MISC").Trim().ToUpper();
                    if (cleanCat == "WINE" && parentIdsWithChildren.Contains(i.Id))
                    {
                        displayName = displayName + " (Bottle)";
                    }

                    int effectiveZGroup = i.ZReportGroup;
                    if (effectiveZGroup == 0 && catZGroupMap.TryGetValue(cleanCat, out var catZ))
                    {
                        effectiveZGroup = catZ;
                    }

                    decimal? upstairsPrice = upstairsPriceMap.TryGetValue(i.Id, out var uPrice) ? uPrice : null;

                    // If an item's RetailPrice was saved directly while on the Upstairs profile (no override row exists yet,
                    // or the terminal has no profile assigned and Downstairs has an explicit override), ensure price & upstairsPrice are distinct:
                    if (!profileId.HasValue && downstairsPriceMap.TryGetValue(i.Id, out var dPrice))
                    {
                        if (!upstairsPrice.HasValue && i.RetailPrice > dPrice)
                        {
                            upstairsPrice = i.RetailPrice;
                        }
                        price = dPrice;
                    }
                    else if (!upstairsPrice.HasValue && i.RetailPrice > price)
                    {
                        upstairsPrice = i.RetailPrice;
                    }

                    items.Add(new PosItemDto 
                    {
                        Id = i.Id,
                        Name = displayName,
                        Price = price,
                        Category = cleanCat,
                        DisplayOrder = displayOrder,
                        ZReportGroup = effectiveZGroup,
                        UpstairsPrice = upstairsPrice
                    });
                }
            }

            var resolvedDisplayOrders = new Dictionary<int, int>();
            foreach (var i in liquorItems)
            {
                int order = i.DisplayOrder;
                if (overrideMap.TryGetValue(i.Id, out var o) && o.DisplayOrder.HasValue)
                {
                    order = o.DisplayOrder.Value;
                }
                resolvedDisplayOrders[i.Id] = order;
            }

            var parentIdLookup = liquorItems
                .Where(x => x.ParentItemId.HasValue)
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.First().ParentItemId!.Value);

            var liquorItemMap = liquorItems.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());


            items = items
                .OrderBy(x => {
                    if (parentIdLookup.TryGetValue(x.Id, out var parentId))
                    {
                        return resolvedDisplayOrders.TryGetValue(parentId, out var parentOrder) ? parentOrder : x.DisplayOrder;
                    }
                    return x.DisplayOrder;
                })
                .ThenBy(x => {
                    if (parentIdLookup.TryGetValue(x.Id, out var parentId) && liquorItemMap.TryGetValue(parentId, out var parent))
                    {
                        return parent.Name ?? "";
                    }
                    return x.Name ?? "";
                })
                .ThenBy(x => parentIdLookup.ContainsKey(x.Id) ? 1 : 0)
                .ThenBy(x => x.Name ?? "")
                .ThenBy(x => x.Id)
                .ToList();


            if (!categories.Contains("TOKENS")) categories.Add("TOKENS");

            var tokens = await db.PosTokens.Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync();
            
            var activeEvents = new List<ActiveEvent>();
            try {
                activeEvents = await db.ActiveEvents
                    .AsNoTracking()
                    .Where(e => e.Status == GFC.Core.Enums.EventTabStatus.Open && !e.IsDeleted)
                    .ToListAsync();

                // For each open event, automatically resolve and attach any unconsumed donated pool from donor events/sessions
                foreach (var ae in activeEvents)
                {
                    ae.Template = null;
                    if (string.IsNullOrEmpty(ae.DonatedItemIdsJson))
                    {
                        var (poolJson, enable100) = await ResolveDonatedPoolAsync(db, ae.Id, ae.Name, ae.TemplateId, ae.DonatedItemIdsJson);
                        if (!string.IsNullOrEmpty(poolJson))
                        {
                            ae.DonatedItemIdsJson = poolJson;
                            ae.Enable100PercentDonatedProceeds = enable100;
                        }
                    }
                }
            } catch (Exception ex) {
                _logger.LogError(ex, "Error querying ActiveEvents table in GetMenu");
            }

            var templates = new List<EventTemplate>();
            try {
                templates = await db.EventTemplates
                    .AsNoTracking()
                    .Where(t => !t.IsDeleted)
                    .ToListAsync();
            } catch (Exception ex) {
                _logger.LogError(ex, "Error querying EventTemplates table in GetMenu");
            }

            var settings = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync();

            var payoutCategories = new List<string>();
            if (settings != null && !string.IsNullOrEmpty(settings.PayoutCategories))
            {
                payoutCategories = settings.PayoutCategories
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(c => c.Trim().ToUpper())
                    .ToList();
            }
            else
            {
                payoutCategories = new List<string> { "FOOD", "SUPPLIES", "MAINTENANCE", "REBATE/REFUND", "OTHER" };
            }

            return Ok(new PosMenuDto
            {
                Categories = categories,
                Items = items,
                Tokens = tokens,
                ActiveEvents = activeEvents,
                EventTemplates = templates,
                ModifierCategories = modifierCategories,
                Modifiers = flatModifiers,
                PayoutCategories = payoutCategories,
                DartPizzaPayoutAmount = settings?.DartPizzaPayoutAmount ?? 45.00m,
                EnableDartPizzaPayout = settings?.EnableDartPizzaPayout ?? true,
                ProfileName = profileName
            });

        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching POS menu");
            return StatusCode(500, $"Internal Server Error: {ex.Message} {(ex.InnerException != null ? " | Inner: " + ex.InnerException.Message : "")}");
        }
    }

    [HttpPost("events/start")]
    public async Task<IActionResult> StartEvent([FromBody] ActiveEvent newEvent)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var existingOpen = await db.ActiveEvents.FirstOrDefaultAsync(e => e.Status == GFC.Core.Enums.EventTabStatus.Open && !e.IsDeleted);
            if (existingOpen != null)
            {
                return BadRequest($"An event is already active ('{existingOpen.Name}'). Please close the active event before starting a new one.");
            }

            newEvent.Id = 0; // Force new identity
            newEvent.Template = null; // Clear navigation property to prevent EF Core identity insert errors
            newEvent.CreatedAt = DateTime.UtcNow;

            // Carry over remaining donated beer pool from donor events (e.g. Family Picnic) or latest closed session
            if (string.IsNullOrEmpty(newEvent.DonatedItemIdsJson))
            {
                var (poolJson, enable100) = await ResolveDonatedPoolAsync(db, null, newEvent.Name, newEvent.TemplateId, newEvent.DonatedItemIdsJson);
                if (!string.IsNullOrEmpty(poolJson))
                {
                    newEvent.DonatedItemIdsJson = poolJson;
                    newEvent.Enable100PercentDonatedProceeds = enable100;
                }
            }

            if (newEvent.TemplateId.HasValue && newEvent.TemplateId.Value > 0)
            {
                var tmpl = await db.EventTemplates.FindAsync(newEvent.TemplateId.Value);
                if (tmpl != null)
                {
                    newEvent.PromptPrintSummaryOnClose = tmpl.PromptPrintSummaryOnClose;
                }
            }

            db.ActiveEvents.Add(newEvent);
            await db.SaveChangesAsync();
            return Ok(newEvent);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting active event");
            return StatusCode(500, ex.Message);
        }
    }


    [HttpPost("events/add-funds")]
    public async Task<IActionResult> AddFunds([FromBody] AddFundsRequest? request)
    {
        if (request == null) return BadRequest("Missing request body");

        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var ev = await db.ActiveEvents.FindAsync(request.Id);
            if (ev == null) return NotFound($"Event with ID {request.Id} not found");

            ev.CurrentBalance += request.Amount;
            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add funds to event {Id}", request?.Id);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("events/update-tally")]
    public async Task<IActionResult> UpdateEventTally([FromBody] UpdateEventTallyRequest? request)
    {
        if (request == null) return BadRequest("Missing request body");

        string diagMessage = string.Empty;
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var ev = await db.ActiveEvents.FindAsync(request.Id);
            if (ev == null)
            {
                if (request.CloseEvent)
                {
                    // Event was canceled or closed and already removed — return Ok so outbox clears!
                    return Ok();
                }
                return NotFound($"Event with ID {request.Id} not found");
            }

            ev.BeerTalliesJson = request.BeerTalliesJson;
            ev.InitialAmount = request.InitialAmount;
            ev.CurrentBalance = request.CurrentBalance;
            ev.DonatedBeerClaimedCount = request.DonatedBeerClaimedCount;
            ev.DonatedBeerReDonatedCount = request.DonatedBeerReDonatedCount;
            ev.DonatedBeerSoldCount = request.DonatedBeerSoldCount;
            ev.DonatedItemTalliesJson = request.DonatedItemTalliesJson;

            if (request.DonatedItemIdsJson != null)
            {
                ev.DonatedItemIdsJson = string.IsNullOrEmpty(request.DonatedItemIdsJson) ? null : request.DonatedItemIdsJson;
                ev.Enable100PercentDonatedProceeds = !string.IsNullOrEmpty(request.DonatedItemIdsJson);
            }

            if (request.IsRecurring)
            {
                ev.IsRecurring = true;
            }

            if (request.CloseEvent)
            {
                ev.Status = GFC.Core.Enums.EventTabStatus.Closed;
                ev.IsDeleted = false;
                if (!string.IsNullOrEmpty(request.BeerTalliesJson))
                {
                    ev.BeerTalliesJson = request.BeerTalliesJson;
                }
            }

            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update tally for event {Id}", request?.Id);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("events/close/{id}")]
    public async Task<IActionResult> CloseEvent(int id)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var ev = await db.ActiveEvents.FindAsync(id);
            if (ev == null)
            {
                return Ok(new { message = $"Event {id} is already closed/deleted." });
            }
            ev.Status = GFC.Core.Enums.EventTabStatus.Closed;
            ev.IsDeleted = false; // Preserved for audit review
            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close event {Id}", id);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("events/cancel/{id}")]
    public async Task<IActionResult> CancelEvent(int id)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var ev = await db.ActiveEvents.FindAsync(id);
            if (ev == null) return Ok();

            ev.Status = GFC.Core.Enums.EventTabStatus.Closed;
            ev.IsDeleted = true;
            ev.DonatedItemTalliesJson = null;
            ev.DonatedItemIdsJson = null;
            ev.BeerTalliesJson = null;
            ev.DonatedBeerClaimedCount = 0;
            ev.DonatedBeerReDonatedCount = 0;
            ev.DonatedBeerSoldCount = 0;
            ev.CurrentBalance = 0;

            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cancel event {Id}", id);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("events/close")]
    public async Task<IActionResult> CloseEventFromBody([FromBody] ActiveEvent? ev)
    {
        if (ev == null || ev.Id == 0) return Ok();
        return await CloseEvent(ev.Id);
    }

    [HttpPost("sale")]
    public async Task<IActionResult> SaveSale([FromBody] PosSaleDto saleDto)
    {
        TouchTerminalLastSeen(saleDto?.TerminalName);
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            
            int resolvedEventId = (saleDto.ActiveEventId.HasValue && saleDto.ActiveEventId.Value > 0 && 
                                   await db.ActiveEvents.AnyAsync(e => e.Id == saleDto.ActiveEventId.Value)) 
                                   ? saleDto.ActiveEventId.Value 
                                   : 0;
            int? validActiveEventId = resolvedEventId > 0 ? resolvedEventId : null;

            bool isTraining = (saleDto.TerminalName ?? "").Contains("(TRAINING)");

            // Resolve user ID dynamically using BartenderName, falling back to 1
            int userId = 1;
            if (!isTraining && !string.IsNullOrEmpty(saleDto.BartenderName))
            {
                var userObj = await db.AppUsers.FirstOrDefaultAsync(u => u.Username == saleDto.BartenderName)
                           ?? await db.AppUsers.FirstOrDefaultAsync(u => u.Username.ToLower() == saleDto.BartenderName.ToLower());
                if (userObj != null)
                {
                    userId = userObj.UserId;
                }
            }

            async Task ApplyInventoryChangeAsync(string? itemsJson, int direction, string reasonPrefix)
            {
                if (isTraining || string.IsNullOrEmpty(itemsJson)) return;

                var items = JsonSerializer.Deserialize<List<PosSaleItemDto>>(itemsJson);
                if (items == null) return;

                foreach (var parent in items)
                {
                    if (parent.Id > 0)
                    {
                        try
                        {
                            var liquorItem = await db.LiquorItems.FindAsync(parent.Id);
                            if (liquorItem != null)
                            {
                                if (liquorItem.ParentItemId.HasValue)
                                {
                                    var parentItem = await db.LiquorItems.FindAsync(liquorItem.ParentItemId.Value);
                                    if (parentItem != null)
                                    {
                                        decimal pourSize = liquorItem.PourVolumeOunces ?? 5.0m;
                                        decimal bottleVolume = parentItem.BottleVolumeOunces ?? 25.0m;

                                        parentItem.OuncesAccumulator += (direction * parent.Quantity * pourSize);

                                        int bottlesToDeduct = 0;
                                        if (bottleVolume > 0)
                                        {
                                            if (parentItem.OuncesAccumulator >= bottleVolume)
                                            {
                                                bottlesToDeduct = (int)(parentItem.OuncesAccumulator / bottleVolume);
                                                parentItem.OuncesAccumulator %= bottleVolume;
                                            }
                                            else if (parentItem.OuncesAccumulator < 0)
                                            {
                                                while (parentItem.OuncesAccumulator < 0)
                                                {
                                                    parentItem.OuncesAccumulator += bottleVolume;
                                                    bottlesToDeduct--;
                                                }
                                            }
                                        }

                                        await db.SaveChangesAsync();

                                        if (bottlesToDeduct != 0)
                                        {
                                            await _liquorService.AdjustStockAsync(parentItem.Id, userId, -bottlesToDeduct, $"{reasonPrefix}: {parent.Quantity}x {parent.Name} (Accumulated depletion)");
                                        }
                                    }
                                }
                                else
                                {
                                    await _liquorService.AdjustStockAsync(parent.Id, userId, -direction * parent.Quantity, $"{reasonPrefix}: {parent.Name}");
                                }
                            }
                        }
                        catch (Exception invEx)
                        {
                            _logger.LogWarning("Could not adjust stock for item {Id} ({Name}): {Msg}", parent.Id, parent.Name, invEx.Message);
                            foreach (var entry in db.ChangeTracker.Entries<LiquorItem>().Where(e => e.State != EntityState.Unchanged))
                                entry.State = EntityState.Unchanged;
                        }
                    }

                    if (parent.Modifiers != null)
                    {
                        foreach (var mod in parent.Modifiers.Where(m => m.Id > 0))
                        {
                            try
                            {
                                int totalModQty = parent.Quantity * mod.Quantity;
                                var liquorItem = await db.LiquorItems.FindAsync(mod.Id);
                                if (liquorItem != null)
                                {
                                    if (liquorItem.ParentItemId.HasValue)
                                    {
                                        var parentItem = await db.LiquorItems.FindAsync(liquorItem.ParentItemId.Value);
                                        if (parentItem != null)
                                        {
                                            decimal pourSize = liquorItem.PourVolumeOunces ?? 5.0m;
                                            decimal bottleVolume = parentItem.BottleVolumeOunces ?? 25.0m;

                                            parentItem.OuncesAccumulator += (direction * totalModQty * pourSize);

                                            int bottlesToDeduct = 0;
                                            if (bottleVolume > 0)
                                            {
                                                if (parentItem.OuncesAccumulator >= bottleVolume)
                                                {
                                                    bottlesToDeduct = (int)(parentItem.OuncesAccumulator / bottleVolume);
                                                    parentItem.OuncesAccumulator %= bottleVolume;
                                                }
                                                else if (parentItem.OuncesAccumulator < 0)
                                                {
                                                    while (parentItem.OuncesAccumulator < 0)
                                                    {
                                                        parentItem.OuncesAccumulator += bottleVolume;
                                                        bottlesToDeduct--;
                                                    }
                                                }
                                            }

                                            await db.SaveChangesAsync();

                                            if (bottlesToDeduct != 0)
                                            {
                                                await _liquorService.AdjustStockAsync(parentItem.Id, userId, -bottlesToDeduct, $"{reasonPrefix} (Add-on): {totalModQty}x {mod.Name} (for {parent.Name}) (Accumulated depletion)");
                                            }
                                        }
                                    }
                                    else
                                    {
                                        await _liquorService.AdjustStockAsync(mod.Id, userId, -direction * totalModQty, $"{reasonPrefix} (Add-on): {mod.Name} (for {parent.Name})");
                                    }
                                }
                            }
                            catch (Exception invEx)
                            {
                                _logger.LogWarning("Could not adjust stock for modifier item {Id} ({Name}): {Msg}", mod.Id, mod.Name, invEx.Message);
                                foreach (var entry in db.ChangeTracker.Entries<LiquorItem>().Where(e => e.State != EntityState.Unchanged))
                                    entry.State = EntityState.Unchanged;
                            }
                        }
                    }
                }
            }

            // [IDEMPOTENCY & CORRECTION/VOID UPDATE] Check if this sale already arrived
            var existingSale = await db.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
            if (existingSale != null)
            {
                bool isUnchangedDuplicate =
                    existingSale.IsVoided == saleDto.IsVoided &&
                    existingSale.IsCorrection == saleDto.IsCorrection &&
                    existingSale.TotalAmount == saleDto.TotalAmount &&
                    existingSale.ItemsJson == saleDto.ItemsJson &&
                    existingSale.PaymentType == saleDto.PaymentType;

                if (isUnchangedDuplicate)
                {
                    _logger.LogInformation("POS Sale {Id} already exists and is unchanged, skipping duplicate save.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} arrived with correction/void update (IsVoided={IsVoided}, IsCorrection={IsCorrection}, OldTotal={OldTotal}, NewTotal={NewTotal}). Updating record.",
                    saleDto.Id, saleDto.IsVoided, saleDto.IsCorrection, existingSale.TotalAmount, saleDto.TotalAmount);

                // 1. Reverse previous inventory & event tab impact if the old record was active
                if (!existingSale.IsVoided)
                {
                    await ApplyInventoryChangeAsync(existingSale.ItemsJson, -1, "POS Sale Reversal (Correction/Void)");

                    if (existingSale.PaymentType == "TAB" && existingSale.ActiveEventId.HasValue)
                    {
                        var oldEvent = await db.ActiveEvents.FindAsync(existingSale.ActiveEventId.Value);
                        if (oldEvent != null)
                        {
                            oldEvent.CurrentBalance += existingSale.TotalAmount;
                        }
                    }
                }

                // 2. Update the existing PosSale row in-place
                if (saleDto.IsCorrection && string.IsNullOrEmpty(existingSale.OriginalItemsJson))
                {
                    existingSale.OriginalItemsJson = existingSale.ItemsJson;
                }

                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && existingSale.TotalAmount > 0)
                {
                    existingSale.OriginalTotal = existingSale.TotalAmount;
                }
                else
                {
                    existingSale.OriginalTotal = saleDto.OriginalTotal;
                }

                existingSale.Timestamp = saleDto.Timestamp;
                existingSale.TerminalName = saleDto.TerminalName;
                existingSale.BartenderName = saleDto.BartenderName;
                existingSale.TotalAmount = saleDto.TotalAmount;
                existingSale.PaymentType = saleDto.PaymentType;
                existingSale.ItemsJson = saleDto.ItemsJson;
                existingSale.IsSynced = true;
                existingSale.AmountReceived = saleDto.AmountReceived;
                existingSale.ChangeDue = saleDto.ChangeDue;
                existingSale.IsVoided = saleDto.IsVoided;
                existingSale.IsCorrection = saleDto.IsCorrection;
                existingSale.OriginalSaleId = saleDto.OriginalSaleId ?? existingSale.Id;
                existingSale.AdjustmentReason = saleDto.AdjustmentReason;
                existingSale.ActiveEventId = validActiveEventId;

                // 3. Apply new inventory & event tab impact if the updated sale is not voided
                if (!saleDto.IsVoided)
                {
                    await ApplyInventoryChangeAsync(saleDto.ItemsJson, +1, "POS Sale (Corrected)");

                    if (saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                    {
                        var newEvent = await db.ActiveEvents.FindAsync(validActiveEventId.Value);
                        if (newEvent != null)
                        {
                            newEvent.CurrentBalance -= saleDto.TotalAmount;
                        }
                    }
                }

                await db.SaveChangesAsync();
                return Ok();
            }

            var sale = new PosSale
            {
                Id = saleDto.Id,
                Timestamp = saleDto.Timestamp,
                TerminalName = saleDto.TerminalName,
                BartenderName = saleDto.BartenderName,
                TotalAmount = saleDto.TotalAmount,
                PaymentType = saleDto.PaymentType,
                ItemsJson = saleDto.ItemsJson,
                IsSynced = true,
                AmountReceived = saleDto.AmountReceived,
                ChangeDue = saleDto.ChangeDue,
                OriginalTotal = saleDto.OriginalTotal,
                IsVoided = saleDto.IsVoided,
                IsCorrection = saleDto.IsCorrection,
                OriginalSaleId = saleDto.OriginalSaleId,
                AdjustmentReason = saleDto.AdjustmentReason,
                ActiveEventId = validActiveEventId
            };

            db.PosSales.Add(sale);

            if (!saleDto.IsVoided)
            {
                await ApplyInventoryChangeAsync(saleDto.ItemsJson, +1, "POS Sale");
            }

            // Handle Event Tab Deduction
            if (saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
            {
                var activeEvent = await db.ActiveEvents.FindAsync(validActiveEventId.Value);
                if (activeEvent != null)
                {
                    if (saleDto.IsVoided)
                    {
                        activeEvent.CurrentBalance += saleDto.TotalAmount;
                    }
                    else
                    {
                        activeEvent.CurrentBalance -= saleDto.TotalAmount;
                    }
                }
            }

            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException;
            while (inner?.InnerException != null) inner = inner.InnerException;
            var errDetail = inner != null ? $"{ex.Message} | Inner: {inner.Message}" : ex.Message;

            _logger.LogError(ex, "Failed to save POS sale {SaleId}: {Detail}", saleDto?.Id, errDetail);
            _syncLog.RecordError(saleDto?.TerminalName ?? "POS Terminal", "POST api/pos/sale", errDetail, $"Sale ID: {saleDto?.Id}, Total: {saleDto?.TotalAmount:C}");
            return StatusCode(500, errDetail);
        }
    }

    [HttpPost("z-report")]
    public async Task<IActionResult> SaveZReport([FromBody] PosZReportDto reportDto)
    {
        TouchTerminalLastSeen(reportDto?.TerminalName);
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            
            // [IDEMPOTENCY] Check if this report already arrived
            if (await db.PosZReports.AnyAsync(r => r.Id == reportDto.Id))
            {
                _logger.LogInformation("Z-Report {Id} already exists, skipping duplicate save.", reportDto.Id);
                return Ok();
            }

            var report = new PosZReport
            {
                Id = reportDto.Id,
                Timestamp = reportDto.Timestamp,
                TerminalName = reportDto.TerminalName,
                BartenderName = reportDto.BartenderName,
                CashTotal = reportDto.CashTotal,
                TotalGrossSales = reportDto.TotalGrossSales,
                InventoryPullsJson = reportDto.InventoryPullsJson,
                SalesSummaryJson = reportDto.SalesSummaryJson,
                ItemTotalsJson = reportDto.ItemTotalsJson,
                BanquetSummaryJson = reportDto.BanquetSummaryJson,
                TokenCredits = reportDto.TokenCredits,
                HoursWorked = reportDto.HoursWorked,
                ShiftType = reportDto.ShiftType,
                RecordSalesToBar = reportDto.RecordSalesToBar,
                PhysicalTokensJson = reportDto.PhysicalTokensJson,
                ShiftDrinkJson = reportDto.ShiftDrinkJson,
                QuarterRollsCount = reportDto.QuarterRollsCount,
                BirthdayCompsCount = reportDto.BirthdayCompsCount,
                BirthdayCompsValue = reportDto.BirthdayCompsValue,
                GeneralCompsCount = reportDto.GeneralCompsCount,
                GeneralCompsValue = reportDto.GeneralCompsValue,
                CompsSummaryJson = reportDto.CompsSummaryJson,
                IsSynced = true
            };

            db.PosZReports.Add(report);

                // Sync with BarSaleEntries if hours are provided OR record sales is enabled
                if (reportDto.HoursWorked.HasValue || reportDto.RecordSalesToBar)
                {
                    var localTime = reportDto.Timestamp;
                    var localHour = localTime.Hour;
                    DateTime targetDate = localTime.Date;
                    string targetShift = "Day";

                    if (localHour >= 0 && localHour < 5)
                    {
                        targetDate = targetDate.AddDays(-1);
                        targetShift = "Night";
                    }
                    else if (localHour >= 5 && localHour < 19)
                    {
                        targetShift = "Day";
                    }
                    else
                    {
                        targetShift = "Night";
                    }

                    var barEntry = await db.BarSaleEntries
                        .FirstOrDefaultAsync(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == targetDate && e.Shift == targetShift && e.IsRentalHall == false);

                    // Skip creating a new blank entry if this is a $0.00 quick reset Z-report with no hours worked
                    bool isZeroGrossQuickReset = reportDto.TotalGrossSales == 0 && (!reportDto.HoursWorked.HasValue || reportDto.HoursWorked.Value == 0);

                    if (barEntry == null && !isZeroGrossQuickReset)
                    {
                        barEntry = new BarSaleEntry
                        {
                            SaleDate = targetDate,
                            AdjustedSaleDate = targetDate,
                            Shift = targetShift,
                            IsRentalHall = false,
                            CreatedAt = DateTime.UtcNow,
                            CreatedBy = reportDto.BartenderName,
                            Status = reportDto.RecordSalesToBar ? "Submitted" : "Draft"
                        };
                        db.BarSaleEntries.Add(barEntry);
                    }

                    if (barEntry != null)
                    {
                        if (reportDto.HoursWorked.HasValue && (reportDto.HoursWorked.Value > 0 || barEntry.TotalHours == 0))
                        {
                            barEntry.TotalHours = reportDto.HoursWorked.Value;
                        }

                        if (reportDto.RecordSalesToBar)
                        {
                            if (reportDto.TotalGrossSales > 0)
                            {
                                if (barEntry.TotalSales > 0 && barEntry.Status == "Submitted")
                                {
                                    barEntry.TotalSales += reportDto.TotalGrossSales;
                                }
                                else
                                {
                                    barEntry.TotalSales = reportDto.TotalGrossSales;
                                }
                            }
                            barEntry.Status = "Submitted";
                        }

                        barEntry.ModifiedAt = DateTime.UtcNow;
                        barEntry.ModifiedBy = reportDto.BartenderName;
                        if (!string.IsNullOrWhiteSpace(reportDto.BartenderName) && (string.IsNullOrWhiteSpace(barEntry.EmployeeUsername) || reportDto.TotalGrossSales > 0))
                        {
                            barEntry.EmployeeUsername = await EmployeeIdentityHelper.ResolveUsernameAsync(db, reportDto.BartenderName);
                        }
                    }
                }

            // Handle Inventory Pulls
            if (!string.IsNullOrEmpty(reportDto.InventoryPullsJson))
            {
                var pulls = JsonSerializer.Deserialize<Dictionary<int, int>>(reportDto.InventoryPullsJson);
                if (pulls != null)
                {
                    // Resolve user ID dynamically using BartenderName, falling back to first available user
                    int userId = 1;
                    if (!string.IsNullOrEmpty(reportDto.BartenderName))
                    {
                        var userObj = await db.AppUsers.FirstOrDefaultAsync(u => u.Username == reportDto.BartenderName);
                        if (userObj != null)
                        {
                            userId = userObj.UserId;
                        }
                        else
                        {
                            var fallbackUser = await db.AppUsers.OrderBy(u => u.UserId).FirstOrDefaultAsync();
                            if (fallbackUser != null)
                            {
                                userId = fallbackUser.UserId;
                            }
                        }
                    }
                    else
                    {
                        var fallbackUser = await db.AppUsers.OrderBy(u => u.UserId).FirstOrDefaultAsync();
                        if (fallbackUser != null)
                        {
                            userId = fallbackUser.UserId;
                        }
                    }

                    foreach (var pull in pulls)
                    {
                        for (int i = 0; i < pull.Value; i++)
                        {
                            await _liquorService.CheckoutBottleAsync(pull.Key, userId, $"[{reportDto.TerminalName}] POS End-of-Shift Removal");
                        }
                    }
                }
            }

            try
            {
                await db.SaveChangesAsync();
                return Ok();
            }
            catch (DbUpdateException dupEx) when (
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PK_PosSales", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                (dupEx.InnerException?.Message ?? dupEx.Message).Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                using var dbRetry = await _dbFactory.CreateDbContextAsync();
                var racedSale = await dbRetry.PosSales.FirstOrDefaultAsync(s => s.Id == saleDto.Id);
                if (racedSale == null) throw;

                bool sameAsRaced =
                    racedSale.IsVoided == saleDto.IsVoided &&
                    racedSale.IsCorrection == saleDto.IsCorrection &&
                    racedSale.TotalAmount == saleDto.TotalAmount &&
                    racedSale.ItemsJson == saleDto.ItemsJson &&
                    racedSale.PaymentType == saleDto.PaymentType;

                if (sameAsRaced)
                {
                    _logger.LogInformation("POS Sale {Id} hit concurrent insert race and is already saved identically.", saleDto.Id);
                    return Ok();
                }

                _logger.LogInformation("POS Sale {Id} hit concurrent insert race; applying update on existing row.", saleDto.Id);
                if (saleDto.IsCorrection && string.IsNullOrEmpty(racedSale.OriginalItemsJson))
                    racedSale.OriginalItemsJson = racedSale.ItemsJson;
                if (saleDto.IsCorrection && saleDto.OriginalTotal == 0 && racedSale.TotalAmount > 0)
                    racedSale.OriginalTotal = racedSale.TotalAmount;
                else
                    racedSale.OriginalTotal = saleDto.OriginalTotal;

                if (!racedSale.IsVoided && racedSale.PaymentType == "TAB" && racedSale.ActiveEventId.HasValue)
                {
                    var oldEv = await dbRetry.ActiveEvents.FindAsync(racedSale.ActiveEventId.Value);
                    if (oldEv != null) oldEv.CurrentBalance += racedSale.TotalAmount;
                }

                racedSale.Timestamp = saleDto.Timestamp;
                racedSale.TerminalName = saleDto.TerminalName;
                racedSale.BartenderName = saleDto.BartenderName;
                racedSale.TotalAmount = saleDto.TotalAmount;
                racedSale.PaymentType = saleDto.PaymentType;
                racedSale.ItemsJson = saleDto.ItemsJson;
                racedSale.IsSynced = true;
                racedSale.AmountReceived = saleDto.AmountReceived;
                racedSale.ChangeDue = saleDto.ChangeDue;
                racedSale.IsVoided = saleDto.IsVoided;
                racedSale.IsCorrection = saleDto.IsCorrection;
                racedSale.OriginalSaleId = saleDto.OriginalSaleId ?? racedSale.Id;
                racedSale.AdjustmentReason = saleDto.AdjustmentReason;
                racedSale.ActiveEventId = validActiveEventId;

                if (!saleDto.IsVoided && saleDto.PaymentType == "TAB" && validActiveEventId.HasValue)
                {
                    var newEv = await dbRetry.ActiveEvents.FindAsync(validActiveEventId.Value);
                    if (newEv != null) newEv.CurrentBalance -= saleDto.TotalAmount;
                }

                await dbRetry.SaveChangesAsync();
                return Ok();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save Z-Report");
            _syncLog.RecordError(reportDto?.TerminalName ?? "POS Terminal", "POST api/pos/z-report", ex.Message, $"Report ID: {reportDto?.Id}, Gross: {reportDto?.TotalGrossSales:C}");
            return StatusCode(500, ex.Message);
        }
    }

    [HttpGet("darts-check/{terminalName}")]
    public async Task<ActionResult<PosSaleDto?>> GetDartsRoundToday(string terminalName)
    {
        TouchTerminalLastSeen(terminalName);
        using var db = await _dbFactory.CreateDbContextAsync();
        var today = DateTime.Today;
        // A Darts Round sale is marked as TOKEN/COMP and contains (DARTS) items
        var sale = await db.PosSales
            .OrderByDescending(s => s.Timestamp)
            .FirstOrDefaultAsync(s => s.TerminalName == terminalName && 
                                     s.Timestamp >= today && 
                                     s.PaymentType == "TOKEN/COMP" && 
                                     s.ItemsJson.Contains("(DARTS)"));
        
        if (sale == null) return Ok(null);

        return Ok(new PosSaleDto
        {
            Id = sale.Id,
            Timestamp = sale.Timestamp,
            TerminalName = sale.TerminalName,
            BartenderName = sale.BartenderName,
            TotalAmount = sale.TotalAmount,
            PaymentType = sale.PaymentType,
            ItemsJson = sale.ItemsJson,
            AmountReceived = sale.AmountReceived,
            ChangeDue = sale.ChangeDue,
            OriginalTotal = sale.OriginalTotal
        });
    }

    [HttpGet("darts-rounds-today/{terminalName}")]
    public async Task<ActionResult<List<PosSaleDto>>> GetDartsRoundsToday(string terminalName)
    {
        TouchTerminalLastSeen(terminalName);
        using var db = await _dbFactory.CreateDbContextAsync();
        var today = DateTime.Today;
        var sales = await db.PosSales
            .Where(s => s.TerminalName == terminalName && 
                        s.Timestamp >= today && 
                        s.PaymentType == "TOKEN/COMP" && 
                        s.ItemsJson.Contains("(DARTS"))
            .OrderByDescending(s => s.Timestamp)
            .Select(s => new PosSaleDto
            {
                Id = s.Id,
                Timestamp = s.Timestamp,
                TerminalName = s.TerminalName,
                BartenderName = s.BartenderName,
                TotalAmount = s.TotalAmount,
                PaymentType = s.PaymentType,
                ItemsJson = s.ItemsJson,
                AmountReceived = s.AmountReceived,
                ChangeDue = s.ChangeDue,
                OriginalTotal = s.OriginalTotal
            })
            .ToListAsync();
        
        return Ok(sales);
    }

    [HttpGet("z-reports/{terminalName}")]
    public async Task<ActionResult<List<PosZReportDto>>> GetZReports(string terminalName)
    {
        TouchTerminalLastSeen(terminalName);
        using var db = await _dbFactory.CreateDbContextAsync();
        var reports = await db.PosZReports
            .Where(r => r.TerminalName == terminalName)
            .OrderByDescending(r => r.Timestamp)
            .Take(100)
            .Select(r => new PosZReportDto
            {
                Id = r.Id,
                Timestamp = r.Timestamp,
                TerminalName = r.TerminalName,
                BartenderName = r.BartenderName,
                CashTotal = r.CashTotal,
                TotalGrossSales = r.TotalGrossSales,
                InventoryPullsJson = r.InventoryPullsJson,
                SalesSummaryJson = r.SalesSummaryJson,
                ItemTotalsJson = r.ItemTotalsJson ?? "{}",
                BanquetSummaryJson = r.BanquetSummaryJson ?? "[]",
                TokenCredits = r.TokenCredits ?? 0,
                HoursWorked = r.HoursWorked,
                ShiftType = r.ShiftType,
                RecordSalesToBar = r.RecordSalesToBar,
                PhysicalTokensJson = r.PhysicalTokensJson,
                ShiftDrinkJson = r.ShiftDrinkJson,
                QuarterRollsCount = r.QuarterRollsCount,
                BirthdayCompsCount = r.BirthdayCompsCount,
                BirthdayCompsValue = r.BirthdayCompsValue,
                GeneralCompsCount = r.GeneralCompsCount,
                GeneralCompsValue = r.GeneralCompsValue,
                CompsSummaryJson = r.CompsSummaryJson
            })
            .ToListAsync();
        return Ok(reports);
    }

    [HttpGet("z-report/{id}")]
    public async Task<ActionResult<PosZReportDto?>> GetZReport(Guid id)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var r = await db.PosZReports.FindAsync(id);
        if (r == null) return NotFound();
        return Ok(new PosZReportDto
        {
            Id = r.Id,
            Timestamp = r.Timestamp,
            TerminalName = r.TerminalName,
            BartenderName = r.BartenderName,
            CashTotal = r.CashTotal,
            TotalGrossSales = r.TotalGrossSales,
            InventoryPullsJson = r.InventoryPullsJson ?? "{}",
            SalesSummaryJson = r.SalesSummaryJson ?? "{}",
            ItemTotalsJson = r.ItemTotalsJson ?? "{}",
            BanquetSummaryJson = r.BanquetSummaryJson ?? "[]",
            TokenCredits = r.TokenCredits ?? 0,
            HoursWorked = r.HoursWorked,
            ShiftType = r.ShiftType,
            RecordSalesToBar = r.RecordSalesToBar,
            PhysicalTokensJson = r.PhysicalTokensJson,
            ShiftDrinkJson = r.ShiftDrinkJson,
            QuarterRollsCount = r.QuarterRollsCount,
            BirthdayCompsCount = r.BirthdayCompsCount,
            BirthdayCompsValue = r.BirthdayCompsValue,
            GeneralCompsCount = r.GeneralCompsCount,
            GeneralCompsValue = r.GeneralCompsValue,
            CompsSummaryJson = r.CompsSummaryJson
        });
    }

    [HttpGet("last-z/{terminalName}")]
    public async Task<ActionResult<DateTime>> GetLastZTime(string terminalName)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var lastZ = await db.PosZReports
            .Where(z => z.TerminalName == terminalName)
            .OrderByDescending(z => z.Timestamp)
            .Select(z => z.Timestamp)
            .FirstOrDefaultAsync();

        return Ok(lastZ == default ? DateTime.Today : lastZ);
    }

    [HttpGet("shift-audit/{terminalName}")]
    public async Task<ActionResult<ShiftAuditDto>> GetShiftAudit(string terminalName)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var lastZTime = await db.PosZReports
                .Where(z => z.TerminalName == terminalName)
                .OrderByDescending(z => z.Timestamp)
                .Select(z => (DateTime?)z.Timestamp)
                .FirstOrDefaultAsync();

            var query = db.PosSales.AsNoTracking()
                .Where(s => s.TerminalName == terminalName && !s.IsVoided);

            if (lastZTime.HasValue)
            {
                query = query.Where(s => s.Timestamp > lastZTime.Value);
            }

            var sales = await query.OrderBy(s => s.Timestamp).ToListAsync();
            var activeEvents = await db.ActiveEvents.AsNoTracking().ToListAsync();

            var audit = new ShiftAuditDto();
            var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var eventsWithExplicitInitialDeposit = new HashSet<int>();

            foreach (var sale in sales)
            {
                var saleDto = new PosSaleDto
                {
                    Id = sale.Id,
                    Timestamp = sale.Timestamp,
                    TerminalName = sale.TerminalName,
                    BartenderName = sale.BartenderName,
                    TotalAmount = sale.TotalAmount,
                    PaymentType = sale.PaymentType,
                    ItemsJson = sale.ItemsJson,
                    IsVoided = sale.IsVoided,
                    IsCorrection = sale.IsCorrection,
                    OriginalSaleId = sale.OriginalSaleId,
                    AdjustmentReason = sale.AdjustmentReason,
                    AmountReceived = sale.AmountReceived,
                    ChangeDue = sale.ChangeDue,
                    OriginalTotal = sale.OriginalTotal,
                    ActiveEventId = sale.ActiveEventId
                };

                bool isBookkeepingEntry = sale.PaymentType == "PAYOUT" ||
                                          sale.PaymentType == "NO SALE" ||
                                          (sale.PaymentType != null && sale.PaymentType.StartsWith("EVENT SETTLEMENT", StringComparison.OrdinalIgnoreCase)) ||
                                          (!string.IsNullOrEmpty(sale.ItemsJson) && (
                                              sale.ItemsJson.Contains("TAB DEPOSIT:") ||
                                              sale.ItemsJson.Contains("INITIAL DEPOSIT:") ||
                                              sale.ItemsJson.Contains("DEPOSIT CORRECTION:") ||
                                              sale.ItemsJson.Contains("RETURNED FUNDS:") ||
                                              sale.ItemsJson.Contains("NO SALE")));

                bool isClosedEventSale = sale.ActiveEventId.HasValue &&
                                         !activeEvents.Any(e => e.Id == sale.ActiveEventId.Value && e.Status == GFC.Core.Enums.EventTabStatus.Open && !e.IsDeleted);

                if (!isBookkeepingEntry && !isClosedEventSale)
                {
                    if (audit.LatestSale == null || sale.Timestamp > audit.LatestSale.Timestamp)
                    {
                        audit.LatestSale = saleDto;
                    }
                }

                List<PosSaleItemInternalDto>? salesItems = null;
                if (!string.IsNullOrEmpty(sale.ItemsJson))
                {
                    try
                    {
                        salesItems = JsonSerializer.Deserialize<List<PosSaleItemInternalDto>>(sale.ItemsJson, jsonOpts);
                    }
                    catch { }
                }

                if (sale.PaymentType == "PAYOUT")
                {
                    audit.PayoutTotal += sale.TotalAmount;
                    audit.Payouts.Add(saleDto);
                    if (salesItems != null && salesItems.Any())
                    {
                        var pItem = salesItems.First();
                        var parts = pItem.Name.Split(':');
                        var category = parts.Length > 1 ? parts[1] : "OTHER";
                        var desc = parts.Length > 2 ? parts[2] : "";
                        var cents = (int)(sale.TotalAmount * 100);
                        var summaryKey = $"PAYOUT:{category}:{desc}:{cents}";

                        if (!audit.ItemSummary.ContainsKey(summaryKey))
                            audit.ItemSummary[summaryKey] = 0;
                        audit.ItemSummary[summaryKey]++;

                        if (!audit.RegularItemTotals.ContainsKey(summaryKey))
                            audit.RegularItemTotals[summaryKey] = 0;
                        audit.RegularItemTotals[summaryKey] += sale.TotalAmount;
                    }
                    continue;
                }

                if (salesItems != null)
                {
                    bool isDeposit = sale.ItemsJson.Contains("TAB DEPOSIT:") ||
                                     sale.ItemsJson.Contains("INITIAL DEPOSIT:") ||
                                     sale.ItemsJson.Contains("DEPOSIT CORRECTION:") ||
                                     sale.ItemsJson.Contains("RETURNED FUNDS:");

                    if (!isDeposit)
                    {
                        audit.GrossTotal += salesItems.Where(i => i.Price > 0 && !i.Name.Contains("(DARTS", StringComparison.OrdinalIgnoreCase) && !string.Equals(i.Category, "DARTS ROUND", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Price * i.Quantity);
                        audit.GrossTotal += salesItems.Where(i => !i.Name.Contains("(DARTS", StringComparison.OrdinalIgnoreCase) && !string.Equals(i.Category, "DARTS ROUND", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Modifiers?.Where(m => m.Price > 0).Sum(m => m.Price * m.Quantity) ?? 0);

                        audit.TokenCredits += salesItems.Where(i => i.Price < 0).Sum(i => Math.Abs(i.Price * i.Quantity));
                    }

                    if (sale.PaymentType == "CASH" || sale.PaymentType.StartsWith("EVENT SETTLEMENT", StringComparison.OrdinalIgnoreCase))
                    {
                        audit.CashTotal += sale.TotalAmount;
                    }
                }

                // Banquet Tracking
                if (sale.ActiveEventId.HasValue)
                {
                    var banquet = audit.Banquets.FirstOrDefault(b => b.ActiveEventId == sale.ActiveEventId);
                    if (banquet == null)
                    {
                        banquet = new BanquetShiftReportDto
                        {
                            ActiveEventId = sale.ActiveEventId,
                            EventType = "RunningTab"
                        };
                        var activeEv = activeEvents.FirstOrDefault(e => e.Id == sale.ActiveEventId.Value);
                        if (activeEv != null)
                        {
                            banquet.EventType = activeEv.Type.ToString();
                            banquet.EventName = activeEv.Name;
                        }
                        audit.Banquets.Add(banquet);
                    }

                    if (salesItems != null)
                    {
                        var flatList = new List<PosSaleItemInternalDto>();
                        foreach (var i in salesItems)
                        {
                            flatList.Add(i);
                            if (i.Modifiers != null) flatList.AddRange(i.Modifiers);
                        }

                        foreach (var i in flatList)
                        {
                            if (i.Name.StartsWith("TAB DEPOSIT:") || i.Name.StartsWith("DEPOSIT CORRECTION:") || i.Name.StartsWith("INITIAL DEPOSIT:") || i.Name.StartsWith("RETURNED FUNDS:"))
                            {
                                bool isTabOrDirect = banquet.EventType == "RunningTab" || 
                                                     (banquet.EventName != null && (banquet.EventName.EndsWith(" [Direct]") || banquet.EventName.EndsWith("[Direct]")));

                                if (!isTabOrDirect)
                                {
                                    banquet.Deposits.Add(i.Price);
                                    banquet.EventType = "PrePaid";
                                    if (i.Name.StartsWith("INITIAL DEPOSIT:") && sale.ActiveEventId.HasValue)
                                    {
                                        eventsWithExplicitInitialDeposit.Add(sale.ActiveEventId.Value);
                                    }
                                }

                                if (string.IsNullOrEmpty(banquet.EventName))
                                {
                                    banquet.EventName = i.Name
                                        .Replace("TAB DEPOSIT: ", "")
                                        .Replace("DEPOSIT CORRECTION: ", "")
                                        .Replace("INITIAL DEPOSIT: ", "")
                                        .Replace("RETURNED FUNDS: ", "");
                                }
                            }
                            else if (sale.PaymentType == "TAB" || sale.PaymentType.StartsWith("EVENT SETTLEMENT", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!banquet.ItemSummary.ContainsKey(i.Name)) banquet.ItemSummary[i.Name] = 0;
                                banquet.ItemSummary[i.Name] += i.Quantity;
                                banquet.TotalSpent += (i.Price * i.Quantity);

                                if (string.IsNullOrEmpty(banquet.EventName))
                                    banquet.EventName = "Active Event";
                            }
                        }
                    }
                }

                if (salesItems != null)
                {
                    var flatList = new List<PosSaleItemInternalDto>();
                    foreach (var i in salesItems)
                    {
                        flatList.Add(i);
                        if (i.Modifiers != null) flatList.AddRange(i.Modifiers);
                    }

                    foreach (var i in flatList)
                    {
                        decimal effectivePrice = (i.Name.Contains("(DARTS", StringComparison.OrdinalIgnoreCase) || string.Equals(i.Category, "DARTS ROUND", StringComparison.OrdinalIgnoreCase)) ? 0m : i.Price;
                        if (!audit.ItemSummary.ContainsKey(i.Name)) audit.ItemSummary[i.Name] = 0;
                        if (!audit.ItemTotals.ContainsKey(i.Name)) audit.ItemTotals[i.Name] = 0;

                        audit.ItemSummary[i.Name] += i.Quantity;
                        audit.ItemTotals[i.Name] += (effectivePrice * i.Quantity);

                        var b = sale.ActiveEventId.HasValue ? audit.Banquets.FirstOrDefault(x => x.ActiveEventId == sale.ActiveEventId) : null;
                        if (b != null)
                        {
                            if (!b.ItemTotals.ContainsKey(i.Name)) b.ItemTotals[i.Name] = 0;
                            b.ItemTotals[i.Name] += (effectivePrice * i.Quantity);
                        }

                        if (!sale.ActiveEventId.HasValue || (b != null && b.EventType == "RunningTab"))
                        {
                            if (!audit.RegularItemSummary.ContainsKey(i.Name)) audit.RegularItemSummary[i.Name] = 0;
                            if (!audit.RegularItemTotals.ContainsKey(i.Name)) audit.RegularItemTotals[i.Name] = 0;

                            audit.RegularItemSummary[i.Name] += i.Quantity;
                            audit.RegularItemTotals[i.Name] += (effectivePrice * i.Quantity);
                        }
                    }
                }
            }

            // Seed deposits with initial prepaid amount if applicable
            foreach (var banquet in audit.Banquets)
            {
                if (banquet.ActiveEventId.HasValue && banquet.EventType == "PrePaid")
                {
                    if (!eventsWithExplicitInitialDeposit.Contains(banquet.ActiveEventId.Value))
                    {
                        var activeEv = activeEvents.FirstOrDefault(e => e.Id == banquet.ActiveEventId.Value);
                        if (activeEv != null && activeEv.InitialAmount > 0)
                        {
                            banquet.Deposits.Insert(0, activeEv.InitialAmount);
                        }
                    }
                }
            }

            return Ok(audit);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to compute shift audit for terminal {Terminal}", terminalName);
            return StatusCode(500, ex.Message);
        }
    }

    private class PosSaleItemInternalDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public decimal Price { get; set; }
        public int Quantity { get; set; }
        public string Category { get; set; } = "";
        public List<PosSaleItemInternalDto>? Modifiers { get; set; }
    }


    [HttpGet("users")]
    public async Task<IActionResult> GetAuthorizedUsers()
    {
        try
        {
            // The POS page permission can be identified by either "/admin/pos-terminal" or "pos"
            var posPage = _pagePermissionRepo.GetPageByRoute("/admin/pos-terminal") ?? _pagePermissionRepo.GetPageByRoute("pos");

            if (posPage == null)
            {
                _logger.LogWarning("[POS API] No page found with route '/admin/pos-terminal' or 'pos'. Ensure the page is registered in AppPages.");
                return Ok(new List<UserListItemDto>());
            }

            _logger.LogInformation($"[POS API] Fetching authorized users for page: {posPage.PageName} (ID: {posPage.PageId}, Route: {posPage.PageRoute})");

            // 2. Get active users with permission using the Repository
            var permissions = _pagePermissionRepo.GetPagePermissions(posPage.PageId);
            
            using var db = await _dbFactory.CreateDbContextAsync();
            var userIds = permissions.Select(p => p.UserId).ToList();
            
            // [HARDENED SYNC] Fetch users and cards separately to avoid EF join complexity with nullable MemberIds
            var allActiveUsers = await db.AppUsers.Where(u => u.IsActive).ToListAsync();
            var allActiveCards = await db.KeyCards
                .Where(k => k.IsActive)
                .OrderByDescending(k => k.KeyCardId)
                .ToListAsync();

            var users = allActiveUsers
                .Where(u => userIds.Contains(u.UserId) || u.IsAdmin)
                .Select(u => {
                    var kc = u.MemberId.HasValue ? allActiveCards.FirstOrDefault(k => k.MemberId == u.MemberId.Value) : null;
                    return new UserListItemDto(
                        u.UserId,
                        u.Username,
                        u.IsAdmin,
                        u.IsActive,
                        u.MemberId,
                        null, // MemberName
                        u.LastLoginDate,
                        u.Notes,
                        u.Email ?? "",
                        false, // IsDirector
                        kc?.CardNumber
                    );
                })
                .OrderBy(u => u.Username)
                .ToList();

            _logger.LogInformation($"[POS API] Found {users.Count} authorized users: {string.Join(", ", users.Select(u => u.Username))}");
            return Ok(users);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[POS API] Error in GetAuthorizedUsers");
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpGet("events/summary/{eventId}")]
    public async Task<IActionResult> GetBanquetMasterSummary(int eventId)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var activeEvent = await db.ActiveEvents.FindAsync(eventId);
            if (activeEvent == null) return NotFound("Event not found");

            var summary = new BanquetMasterSummaryDto
            {
                EventName = activeEvent.Name,
                TotalSpent = 0,
                TotalDeposited = activeEvent.InitialAmount
            };

            if (activeEvent.InitialAmount > 0)
            {
                summary.Deposits.Add(new BanquetDepositDetailDto
                {
                    Timestamp = activeEvent.CreatedAt,
                    Amount = activeEvent.InitialAmount,
                    IsInitial = true
                });
            }

            var sales = await db.PosSales
                .Where(s => s.ActiveEventId == eventId && !s.IsVoided)
                .ToListAsync();

            var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            foreach (var sale in sales)
            {
                if (string.IsNullOrEmpty(sale.ItemsJson)) continue;
                try
                {
                    var items = JsonSerializer.Deserialize<List<PosSaleItemDto>>(sale.ItemsJson, jsonOptions);
                    if (items != null)
                    {
                        foreach (var i in items)
                        {
                            if (i.Name.StartsWith("TAB DEPOSIT:") || i.Name.StartsWith("DEPOSIT CORRECTION:") || i.Name.StartsWith("REFUND:") || i.Name.StartsWith("BALANCE RETURNED:") || i.Name.StartsWith("RETURNED FUNDS:"))
                            {
                                if (i.Price >= 0)
                                {
                                    summary.TotalDeposited += i.Price;
                                }
                                summary.Deposits.Add(new BanquetDepositDetailDto
                                {
                                    Timestamp = sale.Timestamp,
                                    Amount = i.Price,
                                    IsInitial = false
                                });
                            }
                            else if (sale.PaymentType == "TAB")
                            {
                                if (!summary.ItemQuantities.ContainsKey(i.Name))
                                {
                                    summary.ItemQuantities[i.Name] = 0;
                                    summary.ItemTotals[i.Name] = 0;
                                }
                                summary.ItemQuantities[i.Name] += i.Quantity;
                                summary.ItemTotals[i.Name] += (i.Price * i.Quantity);
                                summary.TotalSpent += (i.Price * i.Quantity);
                            }

                            if (i.Modifiers != null && sale.PaymentType == "TAB")
                            {
                                foreach (var m in i.Modifiers)
                                {
                                    if (!summary.ItemQuantities.ContainsKey(m.Name))
                                    {
                                        summary.ItemQuantities[m.Name] = 0;
                                        summary.ItemTotals[m.Name] = 0;
                                    }
                                    summary.ItemQuantities[m.Name] += m.Quantity;
                                    summary.ItemTotals[m.Name] += (m.Price * m.Quantity);
                                    summary.TotalSpent += (m.Price * m.Quantity);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Failed to deserialize ItemsJson in banquet summary for sale {Id}: {Msg}", sale.Id, ex.Message);
                }
            }

            return Ok(summary);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[POS API] Error compiling banquet master summary for event {EventId}", eventId);
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpGet("members/draw-pool")]
    public async Task<IActionResult> GetMemberDrawPool()
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var members = await db.Members
                .AsNoTracking()
                .ToListAsync();

            var currentYear = DateTime.Now.Year;

            // Pre-fetch collections to do fast in-memory sets/lookups rather than N+1 queries
            var boardMemberIds = await db.BoardAssignments
                .AsNoTracking()
                .Where(ba => ba.TermYear == currentYear)
                .Select(ba => ba.MemberID)
                .ToListAsync();

            var duesPayments = await db.DuesPayments
                .AsNoTracking()
                .Where(dp => dp.Year == currentYear)
                .ToListAsync();

            var waiverPeriods = await db.DuesWaiverPeriods
                .AsNoTracking()
                .Where(dwp => dwp.StartYear <= currentYear && dwp.EndYear >= currentYear)
                .ToListAsync();

            var boardMemberSet = new HashSet<int>(boardMemberIds);
            
            // A member has their dues paid if they have a payment with a PaidDate
            var duesPaidSet = new HashSet<int>(
                duesPayments
                    .Where(dp => dp.PaidDate.HasValue)
                    .Select(dp => dp.MemberId)
            );

            // A member is explicitly waived if their payment type is "WAIVED"
            var duesExplicitWaivedSet = new HashSet<int>(
                duesPayments
                    .Where(dp => dp.PaymentType != null && dp.PaymentType.Equals("WAIVED", StringComparison.OrdinalIgnoreCase))
                    .Select(dp => dp.MemberId)
            );

            var multiYearWaiverSet = new HashSet<int>(
                waiverPeriods
                    .Select(dwp => dwp.MemberId)
            );

            var poolItems = new List<MemberDrawPoolItemDto>();
            var memberIds = new List<int>();

            foreach (var m in members)
            {
                var isActive = (m.Status == "REGULAR" || m.Status == "REGULAR-NP" || m.Status == "LIFE" || m.Status == "HONORARY LIFE" || m.Status == "GUEST")
                    && m.Status != "INACTIVE"
                    && m.Status != "DECEASED"
                    && m.Status != "REJECTED";

                var isLife = GFC.Core.BusinessRules.MemberStatusHelper.IsLifeStatus(m.Status);
                var isBoard = boardMemberSet.Contains(m.MemberID);
                var isAutoWaived = isLife || isBoard;
                var isDuesPaid = duesPaidSet.Contains(m.MemberID);
                var isExplicitWaived = duesExplicitWaivedSet.Contains(m.MemberID);
                var hasMultiYearWaiver = multiYearWaiverSet.Contains(m.MemberID);

                var isWaived = isAutoWaived || isExplicitWaived || hasMultiYearWaiver;
                var isEligible = isActive && (isDuesPaid || isWaived);

                memberIds.Add(m.MemberID);
                poolItems.Add(new MemberDrawPoolItemDto
                {
                    MemberId = m.MemberID,
                    FirstName = m.FirstName ?? string.Empty,
                    LastName = m.LastName ?? string.Empty,
                    Suffix = m.Suffix,
                    IsEligible = isEligible
                });
            }

            var maxId = memberIds.Any() ? memberIds.Max() : 0;

            return Ok(new MemberDrawPoolDto
            {
                MemberIds = memberIds,
                MaxMemberId = maxId,
                Members = poolItems
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[POS API] Error fetching member draw pool");
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpGet("members/{id}/draw-status")]
    public async Task<IActionResult> GetMemberDrawStatus(int id)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var member = await db.Members
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.MemberID == id);

            if (member == null)
            {
                return NotFound($"Member with ID {id} not found");
            }

            var currentYear = DateTime.Now.Year;

            // 1. Is the member active?
            var isActive = (member.Status == "REGULAR" || member.Status == "REGULAR-NP" || member.Status == "LIFE" || member.Status == "HONORARY LIFE" || member.Status == "GUEST")
                && member.Status != "INACTIVE"
                && member.Status != "DECEASED"
                && member.Status != "REJECTED";

            // 2. Is the member waived automatically (LIFE or Board Director)?
            var isLife = GFC.Core.BusinessRules.MemberStatusHelper.IsLifeStatus(member.Status);
            var isBoardMember = await db.BoardAssignments
                .AsNoTracking()
                .AnyAsync(ba => ba.MemberID == member.MemberID && ba.TermYear == currentYear);

            var isAutoWaived = isLife || isBoardMember;
            var waiverReason = isLife ? (member.Status.Contains("HONORARY", StringComparison.OrdinalIgnoreCase) ? "Honorary Life Member Waiver" : "Life Member Waiver") : (isBoardMember ? "Board Director Waiver" : "");

            // 3. Does the member have direct dues paid/waived record for this year?
            var dues = await db.DuesPayments
                .AsNoTracking()
                .FirstOrDefaultAsync(dp => dp.MemberId == member.MemberID && dp.Year == currentYear);

            var isDuesPaidRecord = dues != null && dues.PaidDate.HasValue;
            var isExplicitWaivedRecord = dues != null && dues.PaymentType != null && dues.PaymentType.Equals("WAIVED", StringComparison.OrdinalIgnoreCase);

            // 4. Does the member have a multi-year waiver covering the current year?
            var hasMultiYearWaiver = false;
            if (!isAutoWaived && !isExplicitWaivedRecord)
            {
                var multiWaiver = await db.DuesWaiverPeriods
                    .AsNoTracking()
                    .FirstOrDefaultAsync(dwp => dwp.MemberId == member.MemberID && dwp.StartYear <= currentYear && dwp.EndYear >= currentYear);
                
                if (multiWaiver != null)
                {
                    hasMultiYearWaiver = true;
                    waiverReason = $"Waiver Period: {multiWaiver.Reason}";
                }
            }

            var isDuesPaid = isDuesPaidRecord;
            var isWaived = isAutoWaived || isExplicitWaivedRecord || hasMultiYearWaiver;

            if (isExplicitWaivedRecord && string.IsNullOrEmpty(waiverReason))
            {
                waiverReason = dues?.Notes ?? "Explicit Dues Waiver";
            }

            var isEligible = isActive && (isDuesPaid || isWaived);

            var dto = new MemberDrawStatusDto
            {
                MemberId = member.MemberID,
                FirstName = member.FirstName,
                LastName = member.LastName,
                Suffix = member.Suffix,
                Status = member.Status,
                IsActive = isActive,
                DuesPaid = isDuesPaid,
                IsWaived = isWaived,
                WaiverReason = waiverReason,
                IsEligible = isEligible
            };

            return Ok(dto);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[POS API] Error looking up member draw status for ID {MemberId}", id);
            return StatusCode(500, "Internal Server Error");
        }
    }

    [HttpGet("employee-shifts")]
    public async Task<IActionResult> GetEmployeeShifts([FromQuery] string username, [FromQuery] int year, [FromQuery] int month)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var startDate = new DateTime(year, month, 1);
            var endDate = startDate.AddMonths(1).AddDays(-1);
            // Attribute shifts by EmployeeUsername (same rule as the web Employee Hours grid);
            // only fall back to Created/ModifiedBy for legacy rows with no employee recorded.
            var aliases = await EmployeeIdentityHelper.GetAliasesAsync(db, username);

            var entries = await db.BarSaleEntries.IgnoreQueryFilters().AsNoTracking()
                .Where(e => !e.IsDeleted &&
                       (e.AdjustedSaleDate ?? e.SaleDate).Date >= startDate.Date &&
                       (e.AdjustedSaleDate ?? e.SaleDate).Date <= endDate.Date &&
                       ((e.EmployeeUsername != null && aliases.Contains(e.EmployeeUsername.Trim())) ||
                        ((e.EmployeeUsername == null || e.EmployeeUsername.Trim() == "") && (e.CreatedBy == username || e.ModifiedBy == username))) &&
                       (e.TotalHours.HasValue && e.TotalHours.Value > 0))
                .OrderBy(e => e.AdjustedSaleDate ?? e.SaleDate)
                .ToListAsync();

            var shifts = entries.Select(e => new EmployeeShiftItemDto
            {
                Date = (e.AdjustedSaleDate ?? e.SaleDate).Date,
                DayOfWeek = (e.AdjustedSaleDate ?? e.SaleDate).Date.ToString("ddd"),
                FormattedDate = (e.AdjustedSaleDate ?? e.SaleDate).Date.ToString("MM/dd/yyyy"),
                ShiftType = e.Shift ?? "Day",
                Location = (e.IsRentalHall || e.Shift == "Hall") ? "Hall" : (e.BarLocation ?? "Main"),
                Hours = e.TotalHours ?? 0,
                Notes = e.Notes
            }).ToList();

            var user = await db.AppUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Username == username);
            Member? member = null;
            if (user?.MemberId.HasValue == true)
            {
                member = await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.MemberID == user.MemberId.Value);
            }
            string displayName = member != null ? $"{member.FirstName} {member.LastName}".Trim() : username;

            var result = new EmployeeMonthlyShiftsDto
            {
                Username = username,
                DisplayName = displayName,
                Month = month,
                Year = year,
                MonthName = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(month),
                TotalDaysWorked = shifts.Select(s => s.Date).Distinct().Count(),
                TotalShifts = shifts.Count,
                TotalHours = shifts.Sum(s => s.Hours),
                Shifts = shifts
            };

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[POS API] Error retrieving employee shifts for {Username} in {Month}/{Year}", username, month, year);
            return StatusCode(500, "Internal Server Error");
        }
    }

    /// <summary>Minimal DTO for deserializing a single BeerTallyItem entry from the client's BeerTalliesJson.</summary>
    private class TallyEntry
    {
        public int ItemId { get; set; }
        public string? Name { get; set; }
        public int QuantityTaken { get; set; }
        public int QuantityReturned { get; set; }
    }

    private class DonatedLogEntry
    {
        public object? RecordId { get; set; }
        public int ItemId { get; set; }
        public string? BeerName { get; set; }
        public int Cases { get; set; }
        private int _cans;
        public int Cans
        {
            get => _cans > 0 ? _cans : (Cases * 24);
            set => _cans = value;
        }
        public string? ActionType { get; set; }
        public string? RecipientEventName { get; set; }
        public DateTime? Timestamp { get; set; }
    }

    private static async Task<(string? Json, bool Enable100)> ResolveDonatedPoolAsync(GfcDbContext db, int? eventId, string? eventName, int? templateId, string? currentJson)
    {
        var cleanName = (eventName ?? "").Replace(" [Direct]", "").Replace("[Direct]", "").Trim();
        // Donated beer pools ONLY apply to events configured for donated beer / horsehoes / prize pools.
        // Pure cash prepaid tabs (such as generic "Prepaid Event") must NEVER inherit donated beer pools!
        if (cleanName.Equals("Prepaid Event", StringComparison.OrdinalIgnoreCase) ||
            cleanName.Equals("Running Tab", StringComparison.OrdinalIgnoreCase))
        {
            return (null, false);
        }

        var poolMap = new Dictionary<int, int>();
        if (!string.IsNullOrEmpty(currentJson))
        {
            try { poolMap = JsonSerializer.Deserialize<Dictionary<int, int>>(currentJson) ?? new(); } catch { }
        }

        var allEvents = await db.ActiveEvents
            .AsNoTracking()
            .Where(e => !e.IsDeleted && (!string.IsNullOrEmpty(e.DonatedItemIdsJson) || !string.IsNullOrEmpty(e.DonatedItemTalliesJson) || !string.IsNullOrEmpty(e.BeerTalliesJson)))
            .Select(e => new { e.Id, e.Name, e.TemplateId, e.Status, e.RecipientEventName, e.DonatedItemIdsJson, e.DonatedItemTalliesJson, e.BeerTalliesJson, e.CreatedAt })
            .OrderByDescending(e => e.Id)
            .Take(150)
            .ToListAsync();

        var allDonationRecords = new List<DonatedLogEntry>();

        // 1. Scan donor events (and the recipient event itself) that have redonated / allocated cases
        foreach (var dev in allEvents)
        {
            if (!string.IsNullOrEmpty(dev.DonatedItemTalliesJson))
            {
                try
                {
                    var recs = JsonSerializer.Deserialize<List<DonatedLogEntry>>(dev.DonatedItemTalliesJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (recs != null)
                    {
                        var matchRecs = recs.Where(r => r.ActionType == "redonate" && !string.IsNullOrWhiteSpace(r.RecipientEventName) &&
                            (r.RecipientEventName.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ||
                             cleanName.Contains(r.RecipientEventName, StringComparison.OrdinalIgnoreCase) ||
                             r.RecipientEventName.Contains(cleanName, StringComparison.OrdinalIgnoreCase) ||
                             (cleanName.ToLower().Contains("horseshoe") && r.RecipientEventName.ToLower().Contains("horseshoe"))));

                        allDonationRecords.AddRange(matchRecs);
                    }
                }
                catch { }
            }
        }

        var distinctRecords = allDonationRecords
            .Where(r => r.RecordId != null && !string.IsNullOrEmpty(r.RecordId.ToString()))
            .DistinctBy(r => r.RecordId!.ToString())
            .ToList();
        distinctRecords.AddRange(allDonationRecords.Where(r => r.RecordId == null || string.IsNullOrEmpty(r.RecordId.ToString())));

        DateTime? earliestDonationTimestamp = distinctRecords.Any(r => r.Timestamp.HasValue)
            ? distinctRecords.Where(r => r.Timestamp.HasValue).Min(r => r.Timestamp)
            : null;

        foreach (var group in distinctRecords.GroupBy(r => r.ItemId))
        {
            int totalDonatedCans = group.Sum(r => r.Cans);
            int cur = poolMap.TryGetValue(group.Key, out var c) ? c : 0;
            poolMap[group.Key] = Math.Max(cur, totalDonatedCans);
        }

        // 2. If poolMap is still empty, check latest closed/open session of this event for DonatedItemIdsJson
        if (!poolMap.Any())
        {
            var prevSession = allEvents.FirstOrDefault(e => (!eventId.HasValue || e.Id != eventId.Value) &&
                ((templateId.HasValue && templateId.Value > 0 && e.TemplateId == templateId.Value) ||
                 string.Equals(e.Name, cleanName, StringComparison.OrdinalIgnoreCase) ||
                 (e.Name != null && e.Name.StartsWith(cleanName)) ||
                 (cleanName.ToLower().Contains("horseshoe") && (e.Name ?? "").ToLower().Contains("horseshoe"))));

            if (prevSession != null && !string.IsNullOrEmpty(prevSession.DonatedItemIdsJson))
            {
                try { poolMap = JsonSerializer.Deserialize<Dictionary<int, int>>(prevSession.DonatedItemIdsJson) ?? new(); } catch { }
            }
        }

        // 3. Deduct cans consumed in prior closed sessions of this recipient event (ONLY after the donation occurred)
        if (poolMap.Any())
        {
            var priorClosedSessions = allEvents.Where(e => (!eventId.HasValue || e.Id != eventId.Value) &&
                e.Status == GFC.Core.Enums.EventTabStatus.Closed &&
                ((templateId.HasValue && templateId.Value > 0 && e.TemplateId == templateId.Value) ||
                 string.Equals(e.Name, cleanName, StringComparison.OrdinalIgnoreCase) ||
                 (e.Name != null && e.Name.StartsWith(cleanName)) ||
                 (cleanName.ToLower().Contains("horseshoe") && (e.Name ?? "").ToLower().Contains("horseshoe")))).ToList();

            // CRITICAL: Only deduct sessions that were created on or after the donation timestamp!
            if (earliestDonationTimestamp.HasValue)
            {
                priorClosedSessions = priorClosedSessions.Where(e => e.CreatedAt >= earliestDonationTimestamp.Value).ToList();
            }

            foreach (var itemId in poolMap.Keys.ToList())
            {
                int priorConsumed = 0;
                foreach (var prior in priorClosedSessions)
                {
                    if (!string.IsNullOrEmpty(prior.BeerTalliesJson))
                    {
                        try
                        {
                            var tallies = JsonSerializer.Deserialize<List<TallyEntry>>(prior.BeerTalliesJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            var m = tallies?.FirstOrDefault(t => t.ItemId == itemId);
                            if (m != null) priorConsumed += Math.Max(0, m.QuantityTaken - m.QuantityReturned);
                        }
                        catch { }
                    }
                }
                poolMap[itemId] = Math.Max(0, poolMap[itemId] - priorConsumed);
            }

            var nonZero = poolMap.Where(kvp => kvp.Value > 0).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            if (nonZero.Any())
            {
                return (JsonSerializer.Serialize(nonZero), true);
            }
        }

        return (null, false);
    }

    #region Customer Screen Announcements / Displays

    [HttpGet("customer-displays/active")]
    public async Task<IActionResult> GetActiveCustomerAnnouncements()
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var today = DateTime.Now.Date;

            var announcements = await db.PosCustomerAnnouncements
                .AsNoTracking()
                .Where(a => a.IsActive && !a.IsDeleted)
                .Where(a => (!a.StartDate.HasValue || a.StartDate.Value.Date <= today) &&
                            (!a.EndDate.HasValue || a.EndDate.Value.Date >= today))
                .OrderBy(a => a.DisplayOrder)
                .ThenBy(a => a.Id)
                .ToListAsync();

            return Ok(announcements);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching active customer announcements");
            return StatusCode(500, "Internal server error fetching customer announcements");
        }
    }

    [HttpGet("customer-displays")]
    public async Task<IActionResult> GetAllCustomerAnnouncements()
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var list = await db.PosCustomerAnnouncements
                .AsNoTracking()
                .OrderBy(a => a.DisplayOrder)
                .ThenBy(a => a.Id)
                .ToListAsync();
            return Ok(list);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching all customer announcements");
            return StatusCode(500, "Internal server error");
        }
    }

    [HttpPost("customer-displays")]
    public async Task<IActionResult> SaveCustomerAnnouncement([FromBody] PosCustomerAnnouncement announcement)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(announcement.Title) || string.IsNullOrWhiteSpace(announcement.Message))
            {
                return BadRequest("Title and Message are required.");
            }

            using var db = await _dbFactory.CreateDbContextAsync();
            if (announcement.Id == 0)
            {
                announcement.CreatedAt = DateTime.UtcNow;
                announcement.ModifiedAt = DateTime.UtcNow;
                db.PosCustomerAnnouncements.Add(announcement);
            }
            else
            {
                var existing = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == announcement.Id);
                if (existing == null) return NotFound("Announcement not found.");

                existing.Title = announcement.Title;
                existing.Message = announcement.Message;
                existing.Theme = announcement.Theme;
                existing.IconOrImageUrl = announcement.IconOrImageUrl;
                existing.BadgeText = announcement.BadgeText;
                existing.StartDate = announcement.StartDate;
                existing.EndDate = announcement.EndDate;
                existing.DisplayOrder = announcement.DisplayOrder;
                existing.IsActive = announcement.IsActive;
                existing.ModifiedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync();
            return Ok(announcement);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving customer announcement");
            return StatusCode(500, "Internal server error saving announcement");
        }
    }

    [HttpDelete("customer-displays/{id}")]
    public async Task<IActionResult> DeleteCustomerAnnouncement(int id)
    {
        try
        {
            using var db = await _dbFactory.CreateDbContextAsync();
            var existing = await db.PosCustomerAnnouncements.FirstOrDefaultAsync(a => a.Id == id);
            if (existing == null) return NotFound();

            existing.IsDeleted = true;
            existing.ModifiedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            return Ok(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting customer announcement {Id}", id);
            return StatusCode(500, "Internal server error");
        }
    }

    #endregion

}
