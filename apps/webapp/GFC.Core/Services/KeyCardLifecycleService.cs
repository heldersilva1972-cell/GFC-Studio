using GFC.Core.Interfaces;
using GFC.Core.Models;
using Microsoft.Extensions.Logging;

namespace GFC.Core.Services;

/// <summary>
/// Manages automatic activation/deactivation of cards based on eligibility
/// </summary>
public class KeyCardLifecycleService
{
    private readonly IKeyCardRepository _keyCardRepository;
    private readonly IMemberRepository _memberRepository;
    private readonly IImmediateSyncDispatcher _syncDispatcher;
    private readonly ICardDeactivationLogRepository _deactivationLogRepository;
    private readonly IDuesRepository _duesRepository;
    private readonly IDuesYearSettingsRepository _settingsRepository;
    private readonly IBoardRepository _boardRepository;
    private readonly ILogger<KeyCardLifecycleService> _logger;
    private readonly KeyCardService _keyCardService;
    private readonly IAuditLogger _auditLogger;

    public KeyCardLifecycleService(
        IKeyCardRepository keyCardRepository,
        IMemberRepository memberRepository,
        IImmediateSyncDispatcher syncDispatcher,
        ICardDeactivationLogRepository deactivationLogRepository,
        IDuesRepository duesRepository,
        IDuesYearSettingsRepository settingsRepository,
        IBoardRepository boardRepository,
        ILogger<KeyCardLifecycleService> logger,
        KeyCardService keyCardService,
        IAuditLogger auditLogger)
    {
        _keyCardRepository = keyCardRepository;
        _memberRepository = memberRepository;
        _syncDispatcher = syncDispatcher;
        _deactivationLogRepository = deactivationLogRepository;
        _duesRepository = duesRepository;
        _settingsRepository = settingsRepository;
        _boardRepository = boardRepository;
        _logger = logger;
        _keyCardService = keyCardService;
        _auditLogger = auditLogger;
    }

    /// <summary>
    /// Process a single member's card eligibility (called after dues payment)
    /// </summary>
    public async Task ProcessMemberAsync(int memberId, int year, CancellationToken ct = default)
    {
        try
        {
            var member = _memberRepository.GetMemberById(memberId);
            if (member == null)
            {
                _logger.LogWarning("Member {MemberId} not found", memberId);
                return;
            }

            var eligibility = _keyCardService.GetKeyCardEligibility(memberId, year);
            var activeCard = _keyCardRepository.GetActiveMemberCard(memberId);

            if (eligibility.Eligible && activeCard != null && !activeCard.IsActive)
            {
                // Member is now eligible and has an inactive card - reactivate it
                await ReactivateCardAsync(activeCard.KeyCardId, "Dues paid/Status Satisfied/Auto-Reactivation", "System", ct);
                _logger.LogInformation("Reactivated card {CardId} for member {MemberId}", activeCard.KeyCardId, memberId);
            }
            else if (!eligibility.Eligible && activeCard != null && activeCard.IsActive)
            {
                // Member is no longer eligible - deactivate card
                string reason = !eligibility.StatusAllowed ? "MemberStatusChanged" : 
                               (eligibility.GracePeriodDefined && !eligibility.GracePeriodActive ? "GracePeriodExpired" : "DuesUnpaid");
                
                string notes = reason switch {
                    "MemberStatusChanged" => $"Automatic deactivation: Status is {member.Status}",
                    "GracePeriodExpired" => "Automatic deactivation: Grace period expired",
                    _ => "Automatic deactivation: Dues not satisfied"
                };

                await DeactivateCardAsync(activeCard.KeyCardId, reason, notes, "System", ct);
                _logger.LogInformation("Deactivated card {CardId} for member {MemberId} (Reason: {Reason})", activeCard.KeyCardId, memberId, reason);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing member {MemberId} card eligibility", memberId);
        }
    }

    /// <summary>
    /// Deactivate a card with a specific reason
    /// </summary>
    private void AppendMemberNote(int memberId, string noteLine)
    {
        try
        {
            var m = _memberRepository.GetMemberById(memberId);
            if (m != null)
            {
                m.Notes = string.IsNullOrWhiteSpace(m.Notes) ? noteLine : $"{m.Notes.TrimEnd()}\n{noteLine}";
                _memberRepository.UpdateMember(m);
            }
        }
        catch { }
    }

    public async Task DeactivateCardAsync(int keyCardId, string reason, string notes, string? performedBy = null, CancellationToken ct = default)
    {
        try
        {
            var card = _keyCardRepository.GetById(keyCardId);
            if (card == null)
            {
                _logger.LogWarning("Card {CardId} not found", keyCardId);
                return;
            }

            // Update card status in database
            card.IsActive = false;
            card.IsControllerSynced = false;
            _keyCardRepository.Update(card);
            AppendMemberNote(card.MemberId, $"[{DateTime.Now:yyyy-MM-dd h:mm tt}] Key Card #{card.CardNumber} updated by System");

            // Queue sync to controller
            await SyncCardToControllerAsync(keyCardId, false, ct);
            
            // Log deactivation
            await _deactivationLogRepository.AddAsync(new CardDeactivationLog
            {
                KeyCardId = keyCardId,
                MemberId = card.MemberId,
                DeactivatedDate = DateTime.Now,
                Reason = reason,
                Notes = notes,
                PerformedBy = performedBy,
                ControllerSynced = false // Will be updated when sync logs success
            });

            _auditLogger.Log(
                "KeyCardDeactivated",
                null, // performer ID not readily available as int here without lookup
                null,
                $"Card #{card.CardNumber} deactivated for member {card.MemberId}. Reason: {reason} ({notes}). Performed by: {performedBy ?? "System"}",
                targetMemberId: card.MemberId
            );

            _logger.LogInformation("Deactivated card {CardId} - Reason: {Reason}", keyCardId, reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deactivating card {CardId}", keyCardId);
            throw;
        }
    }

    /// <summary>
    /// Reactivate a card (dues-related deactivation only)
    /// </summary>
    public async Task ReactivateCardAsync(int keyCardId, string notes, string? performedBy = null, CancellationToken ct = default)
    {
        try
        {
            var card = _keyCardRepository.GetById(keyCardId);
            if (card == null)
            {
                _logger.LogWarning("Card {CardId} not found", keyCardId);
                return;
            }

            var member = _memberRepository.GetMemberById(card.MemberId);
            if (member != null && string.Equals(member.Status, "DECEASED", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Attempted to reactivate card {CardId} for deceased member {MemberId}. Action blocked.", keyCardId, card.MemberId);
                return;
            }

            // Update card status in database
            card.IsActive = true;
            card.IsControllerSynced = false;
            _keyCardRepository.Update(card);
            AppendMemberNote(card.MemberId, $"[{DateTime.Now:yyyy-MM-dd h:mm tt}] Key Card #{card.CardNumber} updated by System");

            // Queue sync to controller
            await SyncCardToControllerAsync(keyCardId, true, ct);

            // Log reactivation
            await _deactivationLogRepository.AddAsync(new CardDeactivationLog
            {
                KeyCardId = keyCardId,
                MemberId = card.MemberId,
                DeactivatedDate = DateTime.Now,
                Reason = "Activated",
                Notes = notes,
                PerformedBy = performedBy,
                ControllerSynced = false
            });

            _auditLogger.Log(
                "KeyCardActivated",
                null,
                null,
                $"Card #{card.CardNumber} activated for member {card.MemberId}. Notes: {notes}. Performed by: {performedBy ?? "System"}",
                targetMemberId: card.MemberId
            );

            _logger.LogInformation("Reactivated card {CardId}", keyCardId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reactivating card {CardId}", keyCardId);
            throw;
        }
    }

    /// <summary>
    /// Sync card status to physical controller (with queue fallback)
    /// </summary>
    public async Task SyncCardToControllerAsync(int keyCardId, bool activate, CancellationToken ct = default)
    {
        var card = _keyCardRepository.GetById(keyCardId);
        if (card == null)
        {
            _logger.LogWarning("Card {CardId} not found for sync", keyCardId);
            return;
        }

        try
        {
            // Mark as out of sync since we are about to trigger a change
            if (card.IsControllerSynced)
            {
                card.IsControllerSynced = false;
                _keyCardRepository.Update(card);
            AppendMemberNote(card.MemberId, $"[{DateTime.Now:yyyy-MM-dd h:mm tt}] Key Card #{card.CardNumber} updated by System");
            }

            // Dispatch immediate sync (internally handles queuing)
            await _syncDispatcher.DispatchSyncAsync(keyCardId, activate, ct);
            
            _logger.LogInformation("Dispatched sync for card {CardNumber} ({Action})", 
                card.CardNumber, activate ? "ACTIVATE" : "DEACTIVATE");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispatch card {CardNumber} for sync", card.CardNumber);
        }
    }

    private Task QueueSyncAsync(int keyCardId, string cardNumber, bool activate, string? error)
    {
        // Redirecting historically queued calls to dispatcher too if any exist
        return _syncDispatcher.DispatchSyncAsync(keyCardId, activate);
    }

    /// <summary>
    /// Evaluates all active cards and deactivates those that are no longer eligible.
    /// This handles transitions where grace periods expire or members become delinquent.
    /// </summary>
    public async Task ProcessAllMembersAsync(int year, CancellationToken ct = default)
    {
        _logger.LogInformation("Starting full card lifecycle evaluation for year {Year}", year);
        
        var activeCards = (await Task.Run(() => _keyCardRepository.GetAll(), ct))
                         .Where(c => c.IsActive)
                         .ToList();

        int deactivations = 0;
        foreach (var card in activeCards)
        {
            var member = _memberRepository.GetMemberById(card.MemberId);
            if (member == null) continue;

            var eligibility = _keyCardService.GetKeyCardEligibility(member.MemberID, year);
            if (!eligibility.Eligible)
            {
                string reason = !eligibility.StatusAllowed ? "MemberStatusChanged" : 
                               (eligibility.GracePeriodDefined && !eligibility.GracePeriodActive ? "GracePeriodExpired" : "Delinquent");
                
                string notes = eligibility.Reason ?? reason switch {
                    "GracePeriodExpired" => "Automatic deactivation: Grace period for dues collection has ended.",
                    "Delinquent" => "Automatic deactivation: No dues payment found for current or previous year.",
                    _ => "Automatic deactivation: Member no longer satisfies access requirements."
                };

                // Prefix manual-like reason to make it clear it was automatic
                if (!string.IsNullOrEmpty(eligibility.Reason))
                {
                    notes = $"Automatic: {eligibility.Reason}";
                }

                await DeactivateCardAsync(card.KeyCardId, reason, notes, "System", ct);
                deactivations++;
            }
        }

        _logger.LogInformation("Card lifecycle evaluation complete. Deactivated {Count} cards.", deactivations);
    }

    /// <summary>
    /// Get members at risk (unpaid, within grace period)
    /// </summary>
    public async Task<List<MemberAtRiskDto>> GetMembersAtRiskAsync(int year, CancellationToken ct = default)
    {
        // Get settings for grace period logic
        var settings = _settingsRepository.GetSettingsForYear(year);
        if (settings == null) return new List<MemberAtRiskDto>();

        // 1. Bulk load data to avoid N+1
        var allCards = await Task.Run(() => _keyCardRepository.GetAll(), ct);
        var activeCards = allCards.Where(c => c.IsActive).ToList();
        if (!activeCards.Any()) return new List<MemberAtRiskDto>();

        var members = (await Task.Run(() => _memberRepository.GetAllMembers(), ct)).ToDictionary(m => m.MemberID);
        var duesCurrent = (await Task.Run(() => _duesRepository.GetDuesForYear(year), ct)).ToDictionary(d => d.MemberID);
        var duesPrev = (await Task.Run(() => _duesRepository.GetDuesForYear(year - 1), ct)).ToDictionary(d => d.MemberID);
        var boardCurrent = _boardRepository.GetAssignmentsByYear(year).Select(a => a.MemberID).ToHashSet();
        var boardPrev = _boardRepository.GetAssignmentsByYear(year - 1).Select(a => a.MemberID).ToHashSet();

        var riskList = new List<MemberAtRiskDto>();
        foreach (var card in activeCards)
        {
            if (!members.TryGetValue(card.MemberId, out var member)) continue;
            if (member.Status == "LIFE") continue;

            // Check if member actually has unpaid dues (otherwise not at risk)
            if (!duesCurrent.TryGetValue(card.MemberId, out var d) || (d.PaidDate == null && (d.Amount ?? 0) > 0))
            {
                // Evaluate eligibility using pre-loaded data
                bool currentSatisfied = boardCurrent.Contains(card.MemberId) || (duesCurrent.TryGetValue(card.MemberId, out var dc) && KeyCardService.IsDuesSatisfied(dc.PaymentType, dc.PaidDate));
                bool prevSatisfied = boardPrev.Contains(card.MemberId) || (duesPrev.TryGetValue(card.MemberId, out var dp) && KeyCardService.IsDuesSatisfied(dp.PaymentType, dp.PaidDate));

                var eligibility = _keyCardService.GetEligibilityBulk(member, year, settings, currentSatisfied, prevSatisfied);

                // Only add to risk list if NOT fully satisfied for the current year
                if (!eligibility.CurrentYearSatisfied)
                {
                    riskList.Add(new MemberAtRiskDto
                    {
                        MemberId = card.MemberId,
                        CardId = card.KeyCardId,
                        FullName = BuildFullName(member.FirstName, member.MiddleName, member.LastName),
                        CardNumber = card.CardNumber,
                        GraceEndDate = settings.GraceEndDate,
                        DaysRemaining = settings.GraceEndDate.HasValue ? (settings.GraceEndDate.Value - DateTime.Today).Days : 0,
                        IsDelinquent = !eligibility.Eligible && !eligibility.GracePeriodActive,
                        InGracePeriod = eligibility.GracePeriodActive && eligibility.PreviousYearSatisfied && !eligibility.CurrentYearSatisfied
                    });
                }
            }
        }
        
        return riskList;
    }

    private static string BuildFullName(string? first, string? middle, string? last)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(first)) parts.Add(first.Trim());
        if (!string.IsNullOrWhiteSpace(middle)) parts.Add(middle.Trim());
        if (!string.IsNullOrWhiteSpace(last)) parts.Add(last.Trim());
        return string.Join(" ", parts);
    }
}

/// <summary>
/// DTO for members at risk of losing card access
/// </summary>
public class MemberAtRiskDto
{
    public int MemberId { get; set; }
    public int CardId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string CardNumber { get; set; } = string.Empty;
    public DateTime? GraceEndDate { get; set; }
    public int DaysRemaining { get; set; }
    public bool IsDelinquent { get; set; }
    public bool InGracePeriod { get; set; }
}
