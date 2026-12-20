using GFC.Core.Interfaces;
using GFC.Core.DTOs;
using GFC.Core.Models;
using GFC.BlazorServer.Data.Entities;
using GFC.Data;
using GFC.BlazorServer.Data;
using GFC.BlazorServer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace GFC.BlazorServer.Services.Operations;

public class MobileReportingService : IMobileReportingService
{
    private readonly IDbContextFactory<GfcDbContext> _dbFactory;
    private readonly ILotteryShiftService _lottoService;
    private readonly ILotteryRateRepository _rateRepo;
    private readonly IAuditLogger _auditLogger;
    private readonly IVersionService _versionService;
    private readonly IFirebaseNotificationService _notificationService;

    public MobileReportingService(
        IDbContextFactory<GfcDbContext> dbFactory,
        ILotteryShiftService lottoService,
        ILotteryRateRepository rateRepo,
        IAuditLogger auditLogger,
        IVersionService versionService,
        IFirebaseNotificationService notificationService)
    {
        _dbFactory = dbFactory;
        _lottoService = lottoService;
        _rateRepo = rateRepo;
        _auditLogger = auditLogger;
        _versionService = versionService;
        _notificationService = notificationService;
    }

    public int PendingCount => 0;
    public DateTime? LastSyncTime => null;
    public string? LastSyncStatus => null;
    public Task<int> GetPendingCountAsync() => Task.FromResult(0);
    public event Action? OutboxChanged;

    public async Task<MobileShiftData> GetShiftReportDataAsync(DateTime date, string shiftType, bool isRental)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        var barEntry = await db.BarSaleEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == date.Date && e.Shift == shiftType && e.IsRentalHall == isRental);
            
        var lottoShifts = await Task.Run(() => _lottoService.GetShiftsByDateRange(date, date));
        var lottoEntry = lottoShifts.FirstOrDefault(s => s.ShiftType == shiftType);

        var data = new MobileShiftData
        {
            Date = date,
            ShiftType = shiftType,
            IsRentalHall = isRental,
            ExistingEntryFound = (barEntry != null || lottoEntry != null),
            BarSales = barEntry?.TotalSales,
            TotalHours = barEntry?.TotalHours,
            Notes = barEntry?.Notes ?? lottoEntry?.Notes,
            Status = lottoEntry?.Status ?? (barEntry?.Status ?? "Draft"),
            ModifiedBy = lottoEntry?.ModifiedBy ?? barEntry?.ModifiedBy
        };

        // [POS PARITY] Initialize carryover and baselines
        if (lottoEntry != null)
        {
            data.LottoOpeningCash = lottoEntry.StartingCash;
            data.LottoSales = lottoEntry.TotalSales;
            data.LottoCashes = lottoEntry.TotalPayouts;
            data.LottoInstantTickets = lottoEntry.TotalCancels;
            data.LottoNetDue = lottoEntry.NetDue;
            data.LottoBackupBag = lottoEntry.BackupBagAmount;
            data.LottoCashCounted = lottoEntry.EndingCash;
            data.BagRefillAmount = lottoEntry.BagRefillAmount;
            data.EnvelopeAmount = lottoEntry.EnvelopeAmount;
            data.Status = lottoEntry.Status;
        }
        else
        {
            var carryover = await GetCarryoverCashAsync(date, shiftType);
            data.LottoOpeningCash = carryover > 0 ? carryover : null;
        }

        if (shiftType == "Night")
        {
            var dayShift = lottoShifts.FirstOrDefault(s => s.ShiftType == "Day");
            if (dayShift != null)
            {
                data.PrevDaySales = dayShift.TotalSales;
                data.PrevDayCashes = dayShift.TotalPayouts;
                data.PrevDayTickets = dayShift.TotalCancels;
                data.PrevDayNetDue = dayShift.NetDue;
            }
        }
        else if (shiftType == "Day")
        {
            // [FIX]: Machine resets every night. Day shift baseline is ALWAYS zero.
            data.PrevDaySales = 0;
            data.PrevDayCashes = 0;
            data.PrevDayTickets = 0;
            data.PrevDayNetDue = 0;
        }

        if (lottoEntry == null && barEntry != null)
        {
            // For standard bar/lottery shifts, if lottery entry is missing, status must remain Draft until lottery data is saved
            data.Status = isRental ? barEntry.Status : "Draft";
        }


        if (data.ExistingEntryFound)
        {
            var owner = lottoEntry?.ModifiedBy ?? barEntry?.EmployeeUsername ?? barEntry?.ModifiedBy ?? lottoEntry?.CreatedBy ?? barEntry?.CreatedBy;
            data.LockOwner = owner;
        }

        return data;
    }

    public async Task<bool> IsShiftSubmittedAsync(DateTime date, string shiftType, bool isRental)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var isSubmitted = await db.BarSaleEntries.AsNoTracking()
            .AnyAsync(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == date.Date && e.Shift == shiftType && e.IsRentalHall == isRental && e.Status == "Submitted");
            
        if (!isSubmitted)
        {
            var lottoShifts = await Task.Run(() => _lottoService.GetShiftsByDateRange(date, date));
            isSubmitted = lottoShifts.Any(s => s.ShiftType == shiftType && s.Status == "Submitted");
        }
        
        return isSubmitted;
    }

    public async Task<decimal> GetCarryoverCashAsync(DateTime date, string shiftType)
    {
        var rate = await GetLotteryRateAsync(date.Year);
        var target = rate?.TargetDrawerAmount ?? 1200;

        using var db = await _dbFactory.CreateDbContextAsync();
        if (shiftType == "Night")
        {
            var day = await db.LotteryShifts.AsNoTracking().FirstOrDefaultAsync(s => s.ShiftDate.Date == date.Date && s.ShiftType == "Day");
            // Never guess or fall back to $1,200 / ExpectedCash for Night shift.
            // If Day shift is missing or hasn't entered Ending Cash, return 0 so Night must physically count.
            if (day == null || day.EndingCash <= 0) return 0m;
            var carryover = day.EndingCash - day.EnvelopeAmount - day.BagRefillAmount;
            return carryover > 0 ? carryover : 0m;
        }

        else
        {
            var yesterday = await db.LotteryShifts.AsNoTracking()
                .Where(s => s.ShiftDate.Date < date.Date)
                .OrderByDescending(s => s.ShiftDate).ThenByDescending(s => s.ShiftType)
                .FirstOrDefaultAsync();
            
            // [CARRYOVER RESILIENCE]: If yesterday's record is missing, return target (1200) instead of 0
            if (yesterday == null || yesterday.EndingCash <= 0) return target;
            
            var actualCash = yesterday.EndingCash - yesterday.EnvelopeAmount - yesterday.BagRefillAmount;
            return actualCash > 0 ? actualCash : target;
        }
    }

    public async Task<decimal> GetCumulativeBagDebtAsync(DateTime date, string? shiftType = null)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var day = date.Date;
        var query = db.LotteryShifts.AsNoTracking()
            .Where(s => s.Status == "Submitted" || s.Status == "Draft");

        if (string.Equals(shiftType, "Night", StringComparison.OrdinalIgnoreCase))
        {
            // [BAG DEBT FIX] Exclude the Night shift being worked on so its own auto-saved draft
            // (refill/bag-out) can't cancel itself out. Include all prior days + today's Day shift.
            query = query.Where(s => s.ShiftDate.Date < day || (s.ShiftDate.Date == day && s.ShiftType == "Day"));
        }
        else if (string.Equals(shiftType, "Day", StringComparison.OrdinalIgnoreCase))
        {
            // Day shift: only debt carried in from prior days.
            query = query.Where(s => s.ShiftDate.Date < day);
        }
        else
        {
            // Legacy behavior for older tablets that don't send a shift type.
            query = query.Where(s => s.ShiftDate.Date <= day);
        }

        return await query.SumAsync(s => s.BackupBagAmount - s.BagRefillAmount);
    }

    public async Task<(bool NeedsReminder, string? Message)> GetPreviousShiftReminderAsync(DateTime date, string shiftType)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        if (shiftType == "Night")
        {
            var day = await db.LotteryShifts.AsNoTracking()
                .FirstOrDefaultAsync(s => s.ShiftDate.Date == date.Date && s.ShiftType == "Day");
            if (day == null || day.Status != "Submitted" || day.EndingCash <= 0)
            {
                return (true, "Reminder: The Day shift has not been submitted yet. Please remind the Day shift bartender to enter their numbers and submit.");
            }
            return (false, null);
        }
        else
        {
            var prevDate = date.Date.AddDays(-1);
            var lastNight = await db.LotteryShifts.AsNoTracking()
                .FirstOrDefaultAsync(s => s.ShiftDate.Date == prevDate && s.ShiftType == "Night");
            if (lastNight == null || lastNight.Status != "Submitted" || lastNight.EndingCash <= 0)
            {
                return (true, "Reminder: Last night's Night shift has not been submitted yet. Please let a manager or the Night shift bartender know.");
            }
            return (false, null);
        }
    }

    public async Task<bool> SaveShiftReportAsync(MobileShiftData data, string username)
    {
        // Implementation of SilentSave logic migrated from Razor
        using var db = await _dbFactory.CreateDbContextAsync();
        
        var targetDate = data.Date.Date;
        
        // [PAYROLL PROTECTION]: If the save is coming from the background outbox,
        // we must preserve the original author's identity for payroll mapping.
        string effectiveUsername = username;
        if ((username == "System.Outbox" || username == "Final.Submit") && !string.IsNullOrEmpty(data.ModifiedBy))
        {
            effectiveUsername = data.ModifiedBy;
        }

        var barEntries = await db.BarSaleEntries
            .Where(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == targetDate && e.Shift == data.ShiftType && e.IsRentalHall == data.IsRentalHall)
            .ToListAsync();

        // [DE-DUPE] If multiple records exist for the same shift, use the first one and delete others
        var existingBar = barEntries.FirstOrDefault();
        if (barEntries.Count > 1) {
            var extras = barEntries.Skip(1).ToList();
            db.BarSaleEntries.RemoveRange(extras);
            Console.WriteLine($"[CLEANUP] Removed {extras.Count} duplicate BarSaleEntries for {targetDate:yyyy-MM-dd} {data.ShiftType}");
        }

        bool hasAnyRealData = (data.TotalHours.HasValue && data.TotalHours.Value > 0) ||
                              (data.BarSales.HasValue && data.BarSales.Value > 0) ||
                              (data.LottoSales.HasValue && data.LottoSales.Value > 0) ||
                              (data.LottoCashes.HasValue && data.LottoCashes.Value > 0) ||
                              (data.LottoInstantTickets.HasValue && data.LottoInstantTickets.Value > 0) ||
                              (data.LottoCashCounted.HasValue && data.LottoCashCounted.Value > 0) ||
                              !string.IsNullOrWhiteSpace(data.Notes);

        if (existingBar == null)
        {
            // If it's a draft with NO entered data and not a submitted report, do not create a blank database row!
            if (!hasAnyRealData && data.Status != "Submitted" && !data.IsFullDayShift)
            {
                return true;
            }

            existingBar = new BarSaleEntry
            {
                SaleDate = data.Date,
                AdjustedSaleDate = data.Date,
                Shift = data.ShiftType,
                IsRentalHall = data.IsRentalHall,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = effectiveUsername
            };
            db.BarSaleEntries.Add(existingBar);
        }

        // [SAFE-SYNC] If the database already has a 'Submitted' record, and the tablet is sending a 'Draft',
        // we PROTECT the existing values to prevent an offline accident from wiping out a final report.
        bool protectExistingValues = (existingBar.Status == "Submitted" && data.Status == "Draft");

        // [Z-REPORT AUTHORITY] If a POS Z-report already recorded hours for this shift, the bartender and
        // hours from that closeout win. The mobile report must not reassign the shift or replace the hours.
        string? zReportOwner = data.IsRentalHall ? null
            : await GFC.BlazorServer.Services.EmployeeIdentityHelper.GetZReportOwnerAsync(db, data.Date, data.ShiftType);

        if (!protectExistingValues)
        {
            // [SAFE BAR SALES]: Only update TotalSales if data.BarSales is explicitly provided and > 0,
            // OR if existingBar.TotalSales is currently 0. Never overwrite POS-recorded sales with 0/null!
            if (data.BarSales.HasValue && data.BarSales.Value > 0)
            {
                existingBar.TotalSales = data.BarSales.Value;
            }
            else if (existingBar.TotalSales == 0 && data.BarSales.HasValue)
            {
                existingBar.TotalSales = data.BarSales.Value;
            }

            if (data.TotalHours.HasValue && zReportOwner == null)
            {
                existingBar.TotalHours = data.TotalHours;
            }
            
            // [NOTES MERGE] Don't overwrite notes if they already contain data the tablet might not have seen
            if (!string.IsNullOrEmpty(existingBar.Notes) && existingBar.Notes != data.Notes && !string.IsNullOrEmpty(data.Notes))
            {
                if (!data.Notes.Contains(existingBar.Notes))
                {
                    existingBar.Notes = existingBar.Notes + "\n---\n" + data.Notes;
                }
                else
                {
                    existingBar.Notes = data.Notes;
                }
            }
            else
            {
                existingBar.Notes = data.Notes;
            }

            existingBar.ModifiedAt = DateTime.UtcNow;
            existingBar.ModifiedBy = effectiveUsername;
            
            if (data.Status == "Submitted")
            {
                existingBar.Status = "Submitted";
            }
            else if (existingBar.Status != "Submitted")
            {
                existingBar.Status = data.Status;
            }

            existingBar.EmployeeUsername = zReportOwner ?? effectiveUsername;
        }


        try
        {
            await db.SaveChangesAsync();

            if (!data.IsRentalHall && data.ShiftType != "Janitor" && data.ShiftType != "Bar Manager")
            {
                // [FIX] Ensure ShiftType is never empty to prevent DB rejections
                if (string.IsNullOrEmpty(data.ShiftType)) {
                    data.ShiftType = data.IsRentalHall ? "Hall" : "Day";
                }

                var lottoShifts = await Task.Run(() => _lottoService.GetShiftsByDateRange(data.Date, data.Date));
                
                // [DE-DUPE] If multiple lottery records exist for the same shift type, keep the first and delete others
                var targetLottoShifts = lottoShifts.Where(s => s.ShiftType == data.ShiftType).ToList();
                var lottoDto = targetLottoShifts.FirstOrDefault();
                
                if (targetLottoShifts.Count > 1) {
                    var extras = targetLottoShifts.Skip(1).ToList();
                    foreach (var extra in extras) {
                        await Task.Run(() => _lottoService.DeleteShift(extra.ShiftId));
                    }
                    Console.WriteLine($"[CLEANUP] Removed {extras.Count} duplicate LotteryShifts for {data.Date:yyyy-MM-dd} {data.ShiftType}");
                }
                
                if (lottoDto == null && !hasAnyRealData && data.Status != "Submitted" && !data.IsFullDayShift)
                {
                    return true;
                }

                LotteryShift lotto;
                if (lottoDto == null)
                {
                    lotto = new LotteryShift
                    {
                        ShiftDate = data.Date,
                        ShiftType = data.ShiftType,
                        CreatedDate = DateTime.UtcNow,
                        CreatedBy = effectiveUsername
                    };
                }
                else
                {
                    lotto = await Task.Run(() => _lottoService.GetShift(lottoDto.ShiftId)) ?? new LotteryShift { ShiftDate = data.Date, ShiftType = data.ShiftType };
                }

                // [FIX] Baseline Extraction for Activity Math
                decimal baselineSales = 0, baselinePayouts = 0, baselineCancels = 0;
                if (data.ShiftType == "Night" && !data.IsFullDayShift)
                {
                    var dayShift = lottoShifts.FirstOrDefault(s => s.ShiftType == "Day");
                    if (dayShift != null && (dayShift.Notes == null || !dayShift.Notes.Contains("Included in Full Day Closeout")))
                    {
                        baselineSales = dayShift.TotalSales;
                        baselinePayouts = dayShift.TotalPayouts;
                        baselineCancels = dayShift.TotalCancels;
                    }
                }
                else if (data.ShiftType == "Day" || data.IsFullDayShift)
                {
                    // [FIX]: Machine resets every night or full day operator. Baseline is zero.
                    baselineSales = 0;
                    baselinePayouts = 0;
                    baselineCancels = 0;
                }

                // Check if shift was already submitted prior to this save
                bool wasAlreadySubmitted = string.Equals(lotto.Status, "Submitted", StringComparison.OrdinalIgnoreCase);

                // [SAFE-SYNC] Apply values only if we aren't protecting a previously submitted report
                if (!protectExistingValues)
                {
                    lotto.StartingCash = data.LottoOpeningCash ?? 0;
                    lotto.TotalSales = data.LottoSales ?? 0;
                    lotto.TotalPayouts = data.LottoCashes ?? 0;
                    lotto.TotalCancels = data.LottoInstantTickets ?? 0;
                    lotto.NetDue = data.LottoNetDue ?? 0;
                    lotto.BackupBagAmount = data.LottoBackupBag ?? 0;
                    lotto.EndingCash = data.LottoCashCounted ?? 0;
                    
                    // [BUSINESS RULE] Drops and refills only happen at NIGHT. 
                    // Force to zero for Day shifts to prevent UI carryover contamination.
                    if (data.ShiftType == "Day")
                    {
                        lotto.EnvelopeAmount = 0;
                        lotto.BagRefillAmount = 0;
                    }
                    else
                    {
                        lotto.EnvelopeAmount = data.EnvelopeAmount ?? 0;
                        lotto.BagRefillAmount = data.BagRefillAmount ?? 0;
                    }
                    
                    // Note merging for lotto
                    var shiftNotes = data.Notes;
                    if (data.IsFullDayShift && (shiftNotes == null || !shiftNotes.Contains("[Full Day Shift]")))
                    {
                        shiftNotes = string.IsNullOrEmpty(shiftNotes) ? "[Full Day Shift]" : $"[Full Day Shift] {shiftNotes}";
                    }

                    if (!string.IsNullOrEmpty(lotto.Notes) && lotto.Notes != shiftNotes && !string.IsNullOrEmpty(shiftNotes))
                    {
                        if (!shiftNotes.Contains(lotto.Notes))
                            lotto.Notes = lotto.Notes + "\n---\n" + shiftNotes;
                        else
                            lotto.Notes = shiftNotes;
                    }
                    else
                    {
                        lotto.Notes = shiftNotes;
                    }

                    // Preserve 'Submitted' status
                    if (!wasAlreadySubmitted)
                    {
                        lotto.Status = data.Status ?? "Draft";
                    }
                }

                lotto.ModifiedDate = DateTime.UtcNow;
                lotto.ModifiedBy = effectiveUsername;
                lotto.EmployeeName = effectiveUsername;

                // [MATH] Activity calculation: Subtract baseline (Day shift) from current cumulative readings
                lotto.ShiftSalesActivity = lotto.TotalSales - baselineSales;
                lotto.ShiftPayoutsActivity = lotto.TotalPayouts - baselinePayouts;
                lotto.ShiftCancelsActivity = lotto.TotalCancels - baselineCancels;

                if (lotto.ShiftId == 0) lotto.ShiftId = await Task.Run(() => _lottoService.CreateShift(lotto, effectiveUsername));
                else await Task.Run(() => _lottoService.UpdateShift(lotto, effectiveUsername));

                // [VARIANCE ALERT DISPATCH] Dispatch lottery variance alert to Connect App ONLY on initial transition to Submitted
                if (!wasAlreadySubmitted && string.Equals(data.Status, "Submitted", StringComparison.OrdinalIgnoreCase) && Math.Abs(lotto.Variance) > 0.00m)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var sign = lotto.Variance < 0 ? $"-${Math.Abs(lotto.Variance):N2} Short" : $"+${lotto.Variance:N2} Over";
                            var title = $"⚠️ Lottery Variance Alert: {sign}";
                            var body = $"{lotto.EmployeeName} ({lotto.ShiftType ?? "Shift"}): Cash variance of {sign} on {lotto.ShiftDate:MMM dd, yyyy}.";
                            var dict = new Dictionary<string, string>
                            {
                                { "category", "lottery" },
                                { "variance", lotto.Variance.ToString("0.00") },
                                { "shiftId", lotto.ShiftId.ToString() },
                                { "employeeName", lotto.EmployeeName ?? "" },
                                { "shiftDate", lotto.ShiftDate.ToString("yyyy-MM-dd") }
                            };
                            await _notificationService.BroadcastAsync(title, body, dict);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[FCM] Error dispatching lottery variance alert: {ex.Message}");
                        }
                    });
                }

                // [FULL DAY AUTO-FULFILLMENT] Satisfy Day Shift across Bar and Lottery
                if (data.IsFullDayShift && data.ShiftType == "Night")
                {
                    // 1. Day Bar Entry
                    var dayBar = await db.BarSaleEntries.FirstOrDefaultAsync(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == targetDate && e.Shift == "Day" && !e.IsRentalHall);
                    if (dayBar == null)
                    {
                        dayBar = new BarSaleEntry
                        {
                            SaleDate = targetDate,
                            AdjustedSaleDate = targetDate,
                            Shift = "Day",
                            IsRentalHall = false,
                            CreatedAt = DateTime.UtcNow,
                            CreatedBy = effectiveUsername,
                            EmployeeUsername = effectiveUsername,
                            TotalSales = 0,
                            TotalHours = 0,
                            Notes = "[Included in Full Day Closeout]",
                            Status = data.Status == "Submitted" ? "Submitted" : "Draft"
                        };
                        db.BarSaleEntries.Add(dayBar);
                        await db.SaveChangesAsync();
                    }
                    else if (dayBar.TotalSales == 0)
                    {
                        dayBar.Notes = "[Included in Full Day Closeout]";
                        // [Z-REPORT AUTHORITY] Don't reassign the Day shift if a POS Z-report recorded it.
                        var dayZOwner = await GFC.BlazorServer.Services.EmployeeIdentityHelper.GetZReportOwnerAsync(db, targetDate, "Day");
                        dayBar.EmployeeUsername = dayZOwner ?? effectiveUsername;
                        if (data.Status == "Submitted") dayBar.Status = "Submitted";
                        await db.SaveChangesAsync();
                    }

                    // 2. Day Lottery Shift
                    var dayLottoDto = lottoShifts.FirstOrDefault(s => s.ShiftType == "Day");
                    if (dayLottoDto == null)
                    {
                        var newDayLotto = new LotteryShift
                        {
                            ShiftDate = data.Date,
                            ShiftType = "Day",
                            CreatedDate = DateTime.UtcNow,
                            CreatedBy = effectiveUsername,
                            EmployeeName = $"{effectiveUsername} (Full Day)",
                            StartingCash = 300,
                            EndingCash = 300,
                            TotalSales = 0,
                            TotalPayouts = 0,
                            TotalCancels = 0,
                            NetDue = 0,
                            EnvelopeAmount = 0,
                            BagRefillAmount = 0,
                            ShiftSalesActivity = 0,
                            ShiftPayoutsActivity = 0,
                            ShiftCancelsActivity = 0,
                            Variance = 0,
                            Status = data.Status == "Submitted" ? "Submitted" : "Draft",
                            IsReconciled = true,
                            Notes = "Included in Full Day Closeout"
                        };
                        await Task.Run(() => _lottoService.CreateShift(newDayLotto, effectiveUsername));
                    }
                    else if (dayLottoDto.Notes != null && dayLottoDto.Notes.Contains("Included in Full Day Closeout"))
                    {
                        var existingDayLotto = await Task.Run(() => _lottoService.GetShift(dayLottoDto.ShiftId));
                        if (existingDayLotto != null)
                        {
                            existingDayLotto.EmployeeName = $"{effectiveUsername} (Full Day)";
                            existingDayLotto.Status = data.Status == "Submitted" ? "Submitted" : existingDayLotto.Status;
                            existingDayLotto.IsReconciled = true;
                            await Task.Run(() => _lottoService.UpdateShift(existingDayLotto, effectiveUsername));
                        }
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            // Log the failure but don't crash the controller
            Console.WriteLine($"[Sync Error] Failed to save shift report: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> SubmitFinalReportAsync(MobileShiftData data, string username)
    {
        // Finalize and set status to 'Submitted'
        data.Status = "Submitted";
        return await SaveShiftReportAsync(data, username);
    }

    public async Task<DailyShiftSummary> GetDailySummaryAsync(DateTime date)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var summary = new DailyShiftSummary();

        // Get all bar entries for the day
        var targetDate = date.Date;
        var barEntries = await db.BarSaleEntries.AsNoTracking()
            .Where(e => (e.AdjustedSaleDate ?? e.SaleDate).Date == targetDate)
            .ToListAsync();

        // Get all lottery shifts for the day (Offload sync DB call)
        var lottoShifts = await Task.Run(() => _lottoService.GetShiftsByDateRange(date, date));

        var shifts = new[] { "Day", "Night", "Hall" };
        foreach (var shift in shifts)
        {
            bool isRental = shift == "Hall";
            // [FIX] For Hall shift, the Mobile App saves with ShiftType = "Hall".
            // Legacy system might have used "Night", but we must check "Hall" if that's what's saved.

            // [FIX] Prioritize 'Submitted' records if duplicates exist
            var bar = barEntries
                .Where(e => e.Shift == shift)
                .OrderByDescending(e => e.Status == "Submitted")
                .ThenByDescending(e => e.ModifiedAt)
                .FirstOrDefault();

            var lotto = lottoShifts
                .Where(s => s.ShiftType == shift)
                .OrderByDescending(s => s.Status == "Submitted")
                .ThenByDescending(s => s.ModifiedDate)
                .FirstOrDefault();

            var status = shift switch
            {
                "Day" => summary.Day,
                "Night" => summary.Night,
                "Hall" => summary.Hall,
                _ => null
            };

            if (status != null)
            {
                if (isRental)
                {
                    status.Submitted = (bar != null && string.Equals(bar.Status, "Submitted", StringComparison.OrdinalIgnoreCase));
                    status.HasData = bar != null && (bar.TotalSales > 0 || (bar.TotalHours ?? 0) > 0 || !string.IsNullOrWhiteSpace(bar.Notes));
                }
                else
                {
                    status.Submitted = (lotto != null && string.Equals(lotto.Status, "Submitted", StringComparison.OrdinalIgnoreCase));
                    bool barHasData = bar != null && (bar.TotalSales > 0 || (bar.TotalHours ?? 0) > 0 || !string.IsNullOrWhiteSpace(bar.Notes));
                    bool lottoHasData = lotto != null && (lotto.TotalSales > 0 || lotto.TotalPayouts > 0 || lotto.TotalCancels > 0 || (lotto.EndingCash > 0 && lotto.EndingCash != 300) || !string.IsNullOrWhiteSpace(lotto.Notes));
                    status.HasData = barHasData || lottoHasData;
                }
                status.Closer = lotto?.ModifiedBy ?? bar?.EmployeeUsername ?? bar?.ModifiedBy ?? lotto?.CreatedBy ?? bar?.CreatedBy;
                status.Modified = lotto?.ModifiedDate != null || bar?.ModifiedAt != null;
            }
        }

        return summary;
    }

    public Task<string> GetServerVersionAsync()
    {
        return Task.FromResult(_versionService.GetMobileVersion());
    }

    public async Task<LotteryCommissionRate> GetLotteryRateAsync(int year)
    {
        return await Task.Run(() => _rateRepo.GetApplicableRate(year)) ?? new LotteryCommissionRate { Year = year };
    }

    // [INTERFACE SATISFACTION] The server-side service is the destination and does not need a local outbox.
    public Task FlushOutboxAsync() => Task.CompletedTask;
    public Task PurgeOutboxAsync() => Task.CompletedTask;

    // BINGO
    public async Task<List<BingoSheetDefinition>> GetBingoProgramAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.BingoSheetDefinitions
            .Include(s => s.Games)
            .Where(s => s.IsActive && !s.IsDeleted)
            .OrderBy(s => s.DisplayOrder)
            .ToListAsync();
    }

    public async Task<List<BingoAdmissionDefinition>> GetBingoAdmissionsAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.BingoAdmissionDefinitions
            .Where(a => a.IsActive && !a.IsDeleted)
            .OrderBy(a => a.DisplayOrder)
            .ToListAsync();
    }

    public async Task<bool> SubmitBingoSessionAsync(BingoSession session, string username)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        
        session.CreatedAt = DateTime.UtcNow;
        session.CreatedBy = username;
        if (string.IsNullOrEmpty(session.Status) || session.Status == "Draft")
        {
            session.Status = "Submitted";
        }

        // Enforce session-level totals calculated directly from the actual game-level entries
        if (session.GameEntries != null && session.GameEntries.Any())
        {
            session.TotalPrizesPaid = session.GameEntries.Sum(e => e.PrizePaid);
            session.TotalClubTake = session.TotalGrossReceipts - session.TotalPrizesPaid - session.TotalLotteryTake - session.RoundingAdjustment;
        }

        foreach (var entry in session.GameEntries)
        {
            entry.CreatedAt = DateTime.UtcNow;
            entry.CreatedBy = username;
        }

        if (session.AdmissionEntries != null)
        {
            foreach (var entry in session.AdmissionEntries)
            {
                entry.CreatedAt = DateTime.UtcNow;
                entry.CreatedBy = username;
            }
        }

        if (session.PullTabEntries != null)
        {
            foreach (var entry in session.PullTabEntries)
            {
                entry.CreatedAt = DateTime.UtcNow;
                entry.CreatedBy = username;
            }
        }

        // [DE-DUPE] Check if a session already exists for this date.
        var existing = await db.BingoSessions
            .Include(s => s.GameEntries)
            .Include(s => s.AdmissionEntries)
            .Include(s => s.PullTabEntries)
            .FirstOrDefaultAsync(s => s.SessionDate.Date == session.SessionDate.Date);

        if (existing != null)
        {
            db.BingoSessions.Remove(existing);
            await db.SaveChangesAsync();
        }

        db.BingoSessions.Add(session);
        await db.SaveChangesAsync();

        // Create Financial Transactions
        var transactions = new List<BingoLotteryTransaction>
        {
            new BingoLotteryTransaction
            {
                Date = session.SessionDate,
                Type = "Income",
                Amount = session.TotalGrossReceipts,
                Description = $"Gross receipts from session on {session.SessionDate:MM/dd/yyyy}",
                SessionId = session.Id
            },
            new BingoLotteryTransaction
            {
                Date = session.SessionDate,
                Type = "Prize",
                Amount = -session.TotalPrizesPaid,
                Description = $"Prizes paid for session on {session.SessionDate:MM/dd/yyyy}",
                SessionId = session.Id
            },
            new BingoLotteryTransaction
            {
                Date = session.SessionDate,
                Type = "LotteryFee",
                Amount = -session.TotalLotteryTake,
                Description = $"Lottery tax for session on {session.SessionDate:MM/dd/yyyy}",
                SessionId = session.Id
            }
        };

        if (session.RoundingAdjustment != 0)
        {
            transactions.Add(new BingoLotteryTransaction
            {
                Date = session.SessionDate,
                Type = "Rounding",
                Amount = -session.RoundingAdjustment,
                Description = $"Rounding adjustment for session on {session.SessionDate:MM/dd/yyyy}",
                SessionId = session.Id
            });
        }

        db.BingoLotteryTransactions.AddRange(transactions);
        await db.SaveChangesAsync();

        return true;
    }
    public async Task<BingoSettingsDto> GetBingoSettingsAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var settings = await db.SystemSettings.FirstOrDefaultAsync();
        var tiers = await db.BingoPayoutTiers
            .Where(t => !t.IsDeleted)
            .OrderBy(t => t.MinAdmissions)
            .Select(t => new BingoPayoutTierDto 
            { 
                MinAdmissions = t.MinAdmissions, 
                PayoutPercentage = t.PayoutPercentage 
            })
            .ToListAsync();

        return new BingoSettingsDto
        {
            BasePrice = settings?.BingoBaseAdmissionPrice ?? 15.00m,
            CardPrice = settings?.BingoAdditionalCardPrice ?? 3.00m,
            PayoutTiers = tiers
        };
    }

    public async Task<BingoSession?> GetBingoSessionByDateAsync(DateTime date)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.BingoSessions
            .Include(s => s.GameEntries)
            .Include(s => s.AdmissionEntries)
            .Include(s => s.PullTabEntries)
                .ThenInclude(p => p.GameDefinition)
            .Include(s => s.PullTabEntries)
                .ThenInclude(p => p.SelectedPrizeOption)
            .FirstOrDefaultAsync(s => s.SessionDate.Date == date.Date && !s.IsDeleted);
    }

    public async Task<List<PullTabGameDefinition>> GetPullTabGamesAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.PullTabGameDefinitions
            .Include(g => g.PrizeOptions)
            .Where(g => g.IsActive && !g.IsDeleted)
            .ToListAsync();
    }

    public async Task<List<BingoSession>> GetBingoSessionHistoryAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.BingoSessions
            .Include(s => s.GameEntries)
            .Where(s => !s.IsDeleted)
            .OrderByDescending(s => s.SessionDate)
            .Take(20)
            .ToListAsync();
    }
}
