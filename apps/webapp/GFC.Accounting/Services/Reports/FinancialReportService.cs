using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Reports;

public interface IFinancialReportService
{
    Task<ProfitAndLossReport> GetProfitAndLossAsync(DateTime fromDate, DateTime toDate);
    Task<BalanceSheetReport> GetBalanceSheetAsync(DateTime asOfDate);
}

public class FinancialReportService : IFinancialReportService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;

    public FinancialReportService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
    }

    public async Task<ProfitAndLossReport> GetProfitAndLossAsync(DateTime fromDate, DateTime toDate)
    {
        await _permissionGuard.EnsureAccessAsync("ViewProfitAndLoss");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var accounts = await db.Accounts.AsNoTracking()
            .Where(a => a.AccountType == AccountType.Revenue || a.AccountType == AccountType.Expense)
            .OrderBy(a => a.AccountNumber)
            .ToListAsync();

        var sums = await db.JournalEntryLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                        && l.JournalEntry.EntryDate >= fromDate.Date
                        && l.JournalEntry.EntryDate <= toDate.Date)
            .GroupBy(l => l.AccountId)
            .Select(g => new { AccountId = g.Key, Debits = g.Sum(x => x.Debit), Credits = g.Sum(x => x.Credit) })
            .ToDictionaryAsync(x => x.AccountId);

        var report = new ProfitAndLossReport { FromDate = fromDate.Date, ToDate = toDate.Date };
        foreach (var acct in accounts)
        {
            if (!sums.TryGetValue(acct.AccountId, out var s)) continue;
            var amt = acct.AccountType == AccountType.Revenue ? s.Credits - s.Debits : s.Debits - s.Credits;
            if (amt == 0) continue;
            var line = new ReportLine(acct.AccountNumber, acct.Name, acct.AccountType, amt);
            if (acct.AccountType == AccountType.Revenue) report.RevenueLines.Add(line);
            else report.ExpenseLines.Add(line);
        }

        return report;
    }

    public async Task<BalanceSheetReport> GetBalanceSheetAsync(DateTime asOfDate)
    {
        await _permissionGuard.EnsureAccessAsync("ViewBalanceSheet");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.AccountNumber).ToListAsync();
        var sums = await db.JournalEntryLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                        && l.JournalEntry.EntryDate <= asOfDate.Date)
            .GroupBy(l => l.AccountId)
            .Select(g => new { AccountId = g.Key, Debits = g.Sum(x => x.Debit), Credits = g.Sum(x => x.Credit) })
            .ToDictionaryAsync(x => x.AccountId);

        var report = new BalanceSheetReport { AsOfDate = asOfDate.Date };
        var ytdStart = new DateTime(asOfDate.Year, 1, 1);

        foreach (var acct in accounts)
        {
            if (!sums.TryGetValue(acct.AccountId, out var s)) continue;
            var natural = acct.AccountType is AccountType.Asset or AccountType.Expense
                ? s.Debits - s.Credits
                : s.Credits - s.Debits;
            if (natural == 0) continue;

            if (acct.AccountType == AccountType.Asset)
                report.AssetLines.Add(new ReportLine(acct.AccountNumber, acct.Name, acct.AccountType, natural));
            else if (acct.AccountType == AccountType.Liability)
                report.LiabilityLines.Add(new ReportLine(acct.AccountNumber, acct.Name, acct.AccountType, natural));
            else if (acct.AccountType == AccountType.Equity)
                report.EquityLines.Add(new ReportLine(acct.AccountNumber, acct.Name, acct.AccountType, natural));
        }

        var ytdPnl = await GetProfitAndLossAsync(ytdStart, asOfDate.Date);
        report.NetIncomeYtd = ytdPnl.NetIncome;
        return report;
    }
}
