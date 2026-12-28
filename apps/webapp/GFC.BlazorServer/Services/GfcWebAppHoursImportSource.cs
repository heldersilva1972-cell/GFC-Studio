using GFC.Accounting.Models;
using GFC.Accounting.Services.Time;

namespace GFC.BlazorServer.Services;

/// <summary>
/// One-way read-only bridge pulling employee hours from <see cref="IFinancialAnalyticsService"/>
/// into <c>GFC.Accounting</c> without modifying any existing <c>dbo.*</c> tables.
/// </summary>
public class GfcWebAppHoursImportSource : IHoursImportSource
{
    private readonly IFinancialAnalyticsService _financialAnalyticsService;

    public GfcWebAppHoursImportSource(IFinancialAnalyticsService financialAnalyticsService)
    {
        _financialAnalyticsService = financialAnalyticsService;
    }

    public async Task<List<TimesheetApproval>> FetchHoursAsync(DateTime periodStart, DateTime periodEnd)
    {
        var rows = await _financialAnalyticsService.GetEmployeeHoursAsync(
            periodStart.Date,
            periodEnd.Date,
            username: null,
            location: "All");

        return rows
            .Where(r => r.TotalHours > 0)
            .Select(r => new TimesheetApproval
            {
                ExternalEmployeeRef = r.Username,
                EmployeeName = string.IsNullOrWhiteSpace(r.MemberName) ? r.Username : r.MemberName!,
                PeriodStart = periodStart.Date,
                PeriodEnd = periodEnd.Date,
                RegularHours = r.TotalHours,
                OvertimeHours = 0m,
                PtoHours = 0m,
                ReportedTips = 0m,
                Notes = r.Notes ?? $"Synced from GFC Employee Hours ({r.EntryCount} shift(s))",
                SourceType = "GFC_APP",
                ExternalId = $"GFC:Hours:{r.Username}:{periodStart:yyyyMMdd}:{periodEnd:yyyyMMdd}"
            })
            .ToList();
    }
}
