using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Time;

public record HoursSyncResult(int ImportedCount, int SkippedDuplicateCount);

/// <summary>
/// One-way read-only source for pulling employee hours from the existing GFC web app.
/// Implemented by the host (<c>GFC.BlazorServer</c>) to keep <c>GFC.Accounting</c> decoupled.
/// </summary>
public interface IHoursImportSource
{
    Task<List<TimesheetApproval>> FetchHoursAsync(DateTime periodStart, DateTime periodEnd);
}

public class NullHoursImportSource : IHoursImportSource
{
    public Task<List<TimesheetApproval>> FetchHoursAsync(DateTime periodStart, DateTime periodEnd)
        => Task.FromResult(new List<TimesheetApproval>());
}

public interface ITimeAndPtoService
{
    Task<List<PtoPolicy>> GetPoliciesAsync();
    Task<List<PtoBalance>> GetBalancesAsync();
    Task<PtoBalance> SaveBalanceAsync(PtoBalance balance);
    Task<List<TimesheetApproval>> GetTimesheetsAsync(string? sourceFilter = null);
    Task<TimesheetApproval> SubmitTimesheetAsync(TimesheetApproval timesheet);
    Task SetTimesheetStatusAsync(long timesheetId, TimesheetApprovalStatus status);
    Task DeleteTimesheetAsync(long timesheetId);
    Task<HoursSyncResult> SyncFromWebAppAsync(DateTime periodStart, DateTime periodEnd);
}

public class TimeAndPtoService : ITimeAndPtoService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly IHoursImportSource _hoursImportSource;

    public TimeAndPtoService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard,
        IAccountingAuditService auditService,
        IHoursImportSource hoursImportSource)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
        _auditService = auditService;
        _hoursImportSource = hoursImportSource;
    }

    public async Task<List<PtoPolicy>> GetPoliciesAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewPtoPolicies");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.PtoPolicies.AsNoTracking().Where(p => p.IsActive).ToListAsync();
    }

    public async Task<List<PtoBalance>> GetBalancesAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewPtoBalances");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.PtoBalances.AsNoTracking()
            .Include(b => b.PtoPolicy)
            .OrderBy(b => b.EmployeeName)
            .ToListAsync();
    }

    public async Task<PtoBalance> SaveBalanceAsync(PtoBalance balance)
    {
        await _permissionGuard.EnsureAccessAsync("SavePtoBalance");
        await using var db = await _dbFactory.CreateDbContextAsync();
        balance.UpdatedUtc = DateTime.UtcNow;
        if (balance.PtoBalanceId == 0) db.PtoBalances.Add(balance);
        else db.PtoBalances.Update(balance);
        await db.SaveChangesAsync();
        return balance;
    }

    public async Task<List<TimesheetApproval>> GetTimesheetsAsync(string? sourceFilter = null)
    {
        await _permissionGuard.EnsureAccessAsync("ViewTimesheets");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.TimesheetApprovals.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(sourceFilter))
            query = query.Where(t => t.SourceType == sourceFilter);

        return await query
            .OrderByDescending(t => t.PeriodEnd)
            .ThenBy(t => t.EmployeeName)
            .Take(200)
            .ToListAsync();
    }

    public async Task<TimesheetApproval> SubmitTimesheetAsync(TimesheetApproval timesheet)
    {
        await _permissionGuard.EnsureAccessAsync("SubmitTimesheet");
        await using var db = await _dbFactory.CreateDbContextAsync();
        timesheet.Status = TimesheetApprovalStatus.Pending;
        timesheet.SourceType = "MANUAL";
        timesheet.ExternalId = null;
        db.TimesheetApprovals.Add(timesheet);
        await db.SaveChangesAsync();
        return timesheet;
    }

    public async Task<HoursSyncResult> SyncFromWebAppAsync(DateTime periodStart, DateTime periodEnd)
    {
        await _permissionGuard.EnsureAccessAsync("SyncHoursFromWebApp");
        var fetched = await _hoursImportSource.FetchHoursAsync(periodStart.Date, periodEnd.Date);
        if (fetched.Count == 0)
            return new HoursSyncResult(0, 0);

        await using var db = await _dbFactory.CreateDbContextAsync();

        // Load existing active (non-rejected) GFC_APP timesheets that overlap the requested date range.
        // Rejected rows are ignored so corrected hours can be re-imported while keeping audit history.
        var existingOverlaps = await db.TimesheetApprovals.AsNoTracking()
            .Where(t => t.SourceType == "GFC_APP"
                        && t.Status != TimesheetApprovalStatus.Rejected
                        && t.PeriodStart <= periodEnd.Date
                        && t.PeriodEnd >= periodStart.Date)
            .Select(t => new { t.ExternalEmployeeRef, t.ExternalId, t.PeriodStart, t.PeriodEnd })
            .ToListAsync();

        var existingIds = existingOverlaps
            .Where(x => x.ExternalId != null)
            .Select(x => x.ExternalId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var imported = 0;
        var skipped = 0;

        foreach (var row in fetched)
        {
            var isExactDuplicate = !string.IsNullOrWhiteSpace(row.ExternalId) && existingIds.Contains(row.ExternalId);
            var hasOverlap = existingOverlaps.Any(x =>
                string.Equals(x.ExternalEmployeeRef, row.ExternalEmployeeRef, StringComparison.OrdinalIgnoreCase)
                && x.PeriodStart <= row.PeriodEnd
                && x.PeriodEnd >= row.PeriodStart);

            if (isExactDuplicate || hasOverlap)
            {
                skipped++;
                continue;
            }

            row.SourceType = "GFC_APP";
            row.Status = TimesheetApprovalStatus.Pending;
            db.TimesheetApprovals.Add(row);
            if (!string.IsNullOrWhiteSpace(row.ExternalId))
                existingIds.Add(row.ExternalId);
            existingOverlaps.Add(new { row.ExternalEmployeeRef, row.ExternalId, row.PeriodStart, row.PeriodEnd });
            imported++;
        }

        if (imported > 0)
            await db.SaveChangesAsync();

        await _auditService.LogAsync("SYNC_GFC_HOURS", "TimesheetApproval",
            $"{periodStart:yyyyMMdd}-{periodEnd:yyyyMMdd}",
            $"Imported {imported} timesheet(s) from GFC App, skipped {skipped} exact/overlapping duplicate(s).");

        return new HoursSyncResult(imported, skipped);
    }

    public async Task SetTimesheetStatusAsync(long timesheetId, TimesheetApprovalStatus status)
    {
        var user = await _permissionGuard.EnsureAccessAsync("ApproveTimesheet");
        await using var db = await _dbFactory.CreateDbContextAsync();
        var ts = await db.TimesheetApprovals.FindAsync(timesheetId)
                 ?? throw new InvalidOperationException("Timesheet not found.");
        ts.Status = status;
        ts.ApprovedByUserId = user.UserId;
        ts.ApprovedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await _auditService.LogAsync("TIMESHEET_STATUS", "TimesheetApproval", timesheetId.ToString(),
            $"{ts.EmployeeName} ({ts.PeriodStart:MMM d}-{ts.PeriodEnd:MMM d}) -> {status}");
    }

    public async Task DeleteTimesheetAsync(long timesheetId)
    {
        await _permissionGuard.EnsureAccessAsync("DeleteTimesheet");
        await using var db = await _dbFactory.CreateDbContextAsync();
        var ts = await db.TimesheetApprovals.FindAsync(timesheetId)
                 ?? throw new InvalidOperationException("Timesheet not found.");

        if (ts.Status == TimesheetApprovalStatus.Approved)
            throw new InvalidOperationException("Approved timesheets cannot be deleted.");

        db.TimesheetApprovals.Remove(ts);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("DELETE_TIMESHEET", "TimesheetApproval", timesheetId.ToString(),
            $"Deleted {ts.Status} timesheet for {ts.EmployeeName} ({ts.PeriodStart:MMM d}-{ts.PeriodEnd:MMM d})");
    }
}
