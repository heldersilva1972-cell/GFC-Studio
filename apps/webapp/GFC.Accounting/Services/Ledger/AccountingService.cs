using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Ledger;

public interface IAccountingService
{
    Task<AccountingDashboardKpis> GetDashboardKpisAsync();
    Task<List<AccountBalanceSummary>> GetChartOfAccountsAsync(bool includeInactive = false);
    Task<Account> CreateAccountAsync(Account account);
    Task<Account> UpdateAccountAsync(Account account);
    Task ToggleAccountActiveAsync(int accountId, bool isActive);

    Task<List<JournalEntry>> GetJournalEntriesAsync(DateTime? fromDate = null, DateTime? toDate = null, string? search = null, int take = 100);
    Task<JournalEntry> CreateAndPostJournalEntryAsync(JournalEntry entry, bool postImmediately = true);
    Task VoidJournalEntryAsync(long journalEntryId, string reason);
    Task<bool> IsPeriodLockedAsync(DateTime date);
}

/// <summary>
/// Core General Ledger service for Chart of Accounts, Double-Entry Journal Entries,
/// period lock checks, and Dashboard KPIs. Every method enforces <c>/accounting</c> access.
/// </summary>
public class AccountingService : IAccountingService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;

    public AccountingService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard,
        IAccountingAuditService auditService)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
        _auditService = auditService;
    }

    public async Task<AccountingDashboardKpis> GetDashboardKpisAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewDashboard");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var accounts = await db.Accounts.AsNoTracking().ToListAsync();
        var postedSums = await db.JournalEntryLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted)
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                Debits = g.Sum(x => x.Debit),
                Credits = g.Sum(x => x.Credit)
            })
            .ToDictionaryAsync(x => x.AccountId);

        var ytdStart = new DateTime(DateTime.Today.Year, 1, 1);
        var ytdSums = await db.JournalEntryLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted && l.JournalEntry.EntryDate >= ytdStart)
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                Debits = g.Sum(x => x.Debit),
                Credits = g.Sum(x => x.Credit)
            })
            .ToDictionaryAsync(x => x.AccountId);

        decimal totalCash = 0m;
        decimal totalAssets = 0m;
        decimal totalLiabilities = 0m;
        decimal ytdRevenue = 0m;
        decimal ytdExpenses = 0m;

        foreach (var acct in accounts)
        {
            postedSums.TryGetValue(acct.AccountId, out var total);
            var debit = total?.Debits ?? 0m;
            var credit = total?.Credits ?? 0m;
            var balance = ComputeNaturalBalance(acct.AccountType, debit, credit);

            if (acct.AccountType == AccountType.Asset)
            {
                totalAssets += balance;
                if (acct.SubType.Contains("Cash", StringComparison.OrdinalIgnoreCase) ||
                    acct.SubType.Contains("Bank", StringComparison.OrdinalIgnoreCase) ||
                    acct.SubType.Contains("Checking", StringComparison.OrdinalIgnoreCase))
                {
                    totalCash += balance;
                }
            }
            else if (acct.AccountType == AccountType.Liability)
            {
                totalLiabilities += balance;
            }

            if (ytdSums.TryGetValue(acct.AccountId, out var ytd))
            {
                if (acct.AccountType == AccountType.Revenue)
                    ytdRevenue += ytd.Credits - ytd.Debits;
                else if (acct.AccountType == AccountType.Expense)
                    ytdExpenses += ytd.Debits - ytd.Credits;
            }
        }

        var postedCount = await db.JournalEntries.CountAsync(e => e.Status == JournalEntryStatus.Posted);
        var unreconciledCount = await db.BankTransactions.CountAsync(t => !t.IsReconciled && t.MatchStatus != BankTransactionMatchStatus.Excluded);
        var unpaidBillsCount = await db.Bills.CountAsync(b => b.Status == BillStatus.Open || b.Status == BillStatus.PartiallyPaid);
        var openInvoicesCount = await db.Invoices.CountAsync(i => i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.PartiallyPaid);

        return new AccountingDashboardKpis
        {
            TotalCashBalance = totalCash,
            TotalAssets = totalAssets,
            TotalLiabilities = totalLiabilities,
            NetIncomeYtd = ytdRevenue - ytdExpenses,
            ActiveAccountCount = accounts.Count(a => a.IsActive),
            PostedEntryCount = postedCount,
            NextPayrollDue = GetNextBiweeklyFriday(DateTime.Today),
            UpcomingMaTaxDeadline = GetNextQuarterlyTaxDeadline(DateTime.Today),
            UnreconciledBankItems = unreconciledCount,
            UnpaidBillsCount = unpaidBillsCount,
            OpenInvoicesCount = openInvoicesCount
        };
    }

    public async Task<List<AccountBalanceSummary>> GetChartOfAccountsAsync(bool includeInactive = false)
    {
        await _permissionGuard.EnsureAccessAsync("ViewChartOfAccounts");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.Accounts.AsNoTracking();
        if (!includeInactive)
            query = query.Where(a => a.IsActive);

        var accounts = await query.OrderBy(a => a.AccountNumber).ToListAsync();
        var sums = await db.JournalEntryLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted)
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                Debits = g.Sum(x => x.Debit),
                Credits = g.Sum(x => x.Credit)
            })
            .ToDictionaryAsync(x => x.AccountId);

        return accounts.Select(a =>
        {
            sums.TryGetValue(a.AccountId, out var s);
            var balance = ComputeNaturalBalance(a.AccountType, s?.Debits ?? 0m, s?.Credits ?? 0m);
            return new AccountBalanceSummary(
                a.AccountId,
                a.AccountNumber,
                a.Name,
                a.AccountType,
                a.SubType,
                a.IsSystemAccount,
                a.IsActive,
                balance);
        }).ToList();
    }

    public async Task<Account> CreateAccountAsync(Account account)
    {
        await _permissionGuard.EnsureAccessAsync("CreateAccount");

        if (string.IsNullOrWhiteSpace(account.AccountNumber))
            throw new InvalidOperationException("Account number is required.");
        if (string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidOperationException("Account name is required.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var exists = await db.Accounts.AnyAsync(a => a.AccountNumber == account.AccountNumber.Trim());
        if (exists)
            throw new InvalidOperationException($"Account number '{account.AccountNumber}' already exists.");

        account.AccountNumber = account.AccountNumber.Trim();
        account.Name = account.Name.Trim();
        account.SubType = account.SubType?.Trim() ?? string.Empty;
        account.CreatedUtc = DateTime.UtcNow;

        db.Accounts.Add(account);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("CREATE_ACCOUNT", "Account", account.AccountId.ToString(),
            $"Created account {account.AccountNumber} - {account.Name} ({account.AccountType})");

        return account;
    }

    public async Task<Account> UpdateAccountAsync(Account account)
    {
        await _permissionGuard.EnsureAccessAsync("UpdateAccount");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var existing = await db.Accounts.FindAsync(account.AccountId)
                       ?? throw new InvalidOperationException("Account not found.");

        existing.Name = account.Name.Trim();
        existing.SubType = account.SubType?.Trim() ?? string.Empty;
        existing.Description = account.Description;
        existing.ParentAccountId = account.ParentAccountId;
        existing.UpdatedUtc = DateTime.UtcNow;

        if (!existing.IsSystemAccount)
        {
            existing.AccountNumber = account.AccountNumber.Trim();
            existing.AccountType = account.AccountType;
        }

        await db.SaveChangesAsync();
        await _auditService.LogAsync("UPDATE_ACCOUNT", "Account", existing.AccountId.ToString(),
            $"Updated account {existing.AccountNumber} - {existing.Name}");

        return existing;
    }

    public async Task ToggleAccountActiveAsync(int accountId, bool isActive)
    {
        await _permissionGuard.EnsureAccessAsync("ToggleAccountActive");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var existing = await db.Accounts.FindAsync(accountId)
                       ?? throw new InvalidOperationException("Account not found.");

        if (existing.IsSystemAccount && !isActive)
            throw new InvalidOperationException("System accounts cannot be deactivated.");

        existing.IsActive = isActive;
        existing.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await _auditService.LogAsync(isActive ? "ACTIVATE_ACCOUNT" : "DEACTIVATE_ACCOUNT",
            "Account", existing.AccountId.ToString(), $"{existing.AccountNumber} - {existing.Name}");
    }

    public async Task<List<JournalEntry>> GetJournalEntriesAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? search = null,
        int take = 100)
    {
        await _permissionGuard.EnsureAccessAsync("ViewJournalEntries");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.JournalEntries
            .AsNoTracking()
            .Include(e => e.Lines)
                .ThenInclude(l => l.Account)
            .AsQueryable();

        if (fromDate.HasValue)
            query = query.Where(e => e.EntryDate >= fromDate.Value.Date);
        if (toDate.HasValue)
            query = query.Where(e => e.EntryDate <= toDate.Value.Date);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(e =>
                e.EntryNumber.Contains(term) ||
                e.Memo.Contains(term) ||
                (e.SourceReference != null && e.SourceReference.Contains(term)));
        }

        return await query
            .OrderByDescending(e => e.EntryDate)
            .ThenByDescending(e => e.JournalEntryId)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync();
    }

    public async Task<JournalEntry> CreateAndPostJournalEntryAsync(JournalEntry entry, bool postImmediately = true)
    {
        var user = await _permissionGuard.EnsureAccessAsync("CreateJournalEntry");

        if (entry.Lines == null || entry.Lines.Count < 2)
            throw new InvalidOperationException("A double-entry journal entry requires at least two lines.");

        if (entry.Lines.Any(l => l.Debit < 0 || l.Credit < 0))
            throw new InvalidOperationException("Debit and Credit amounts must be non-negative.");

        if (entry.Lines.Any(l => l.Debit > 0 && l.Credit > 0))
            throw new InvalidOperationException("A single journal line cannot have both a Debit and a Credit.");

        var activeLines = entry.Lines.Where(l => l.Debit > 0 || l.Credit > 0).ToList();
        if (activeLines.Count < 2)
            throw new InvalidOperationException("At least two lines must contain a non-zero amount.");

        var totalDebits = activeLines.Sum(l => l.Debit);
        var totalCredits = activeLines.Sum(l => l.Credit);
        if (totalDebits != totalCredits)
            throw new InvalidOperationException($"Journal entry is out of balance. Debits ({totalDebits:C}) must equal Credits ({totalCredits:C}).");

        if (postImmediately && await IsPeriodLockedAsync(entry.EntryDate))
            throw new InvalidOperationException($"Accounting period {entry.EntryDate:yyyy-MM} is locked.");

        await using var db = await _dbFactory.CreateDbContextAsync();

        var nextSeq = await db.JournalEntries.CountAsync() + 1;
        entry.EntryNumber = string.IsNullOrWhiteSpace(entry.EntryNumber)
            ? $"JE-{entry.EntryDate:yyyyMM}-{nextSeq:D4}"
            : entry.EntryNumber.Trim();
        entry.EntryDate = entry.EntryDate.Date;
        entry.Memo = entry.Memo.Trim();
        entry.Lines = activeLines;
        entry.CreatedByUserId = user.UserId;
        entry.CreatedByUsername = user.Username;
        entry.CreatedUtc = DateTime.UtcNow;

        if (postImmediately)
        {
            entry.Status = JournalEntryStatus.Posted;
            entry.PostedByUserId = user.UserId;
            entry.PostedUtc = DateTime.UtcNow;
        }
        else
        {
            entry.Status = JournalEntryStatus.Draft;
        }

        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync();

        await _auditService.LogAsync(
            postImmediately ? "POST_JOURNAL_ENTRY" : "CREATE_JOURNAL_DRAFT",
            "JournalEntry",
            entry.JournalEntryId.ToString(),
            $"{entry.EntryNumber}: {entry.Memo} ({totalDebits:C})");

        return entry;
    }

    public async Task VoidJournalEntryAsync(long journalEntryId, string reason)
    {
        await _permissionGuard.EnsureAccessAsync("VoidJournalEntry");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var entry = await db.JournalEntries.FindAsync(journalEntryId)
                    ?? throw new InvalidOperationException("Journal entry not found.");

        if (await IsPeriodLockedAsync(entry.EntryDate))
            throw new InvalidOperationException($"Accounting period {entry.EntryDate:yyyy-MM} is locked and entries cannot be voided.");

        entry.Status = JournalEntryStatus.Voided;
        await db.SaveChangesAsync();

        await _auditService.LogAsync("VOID_JOURNAL_ENTRY", "JournalEntry", entry.JournalEntryId.ToString(),
            $"Voided {entry.EntryNumber}. Reason: {reason}");
    }

    public async Task<bool> IsPeriodLockedAsync(DateTime date)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.AccountingPeriods
            .AsNoTracking()
            .AnyAsync(p => p.Year == date.Year && p.Month == date.Month && p.IsLocked);
    }

    private static decimal ComputeNaturalBalance(AccountType type, decimal debits, decimal credits)
        => type is AccountType.Asset or AccountType.Expense
            ? debits - credits
            : credits - debits;

    private static DateTime GetNextBiweeklyFriday(DateTime from)
    {
        var daysUntilFriday = ((int)DayOfWeek.Friday - (int)from.DayOfWeek + 7) % 7;
        return from.Date.AddDays(daysUntilFriday == 0 ? 14 : daysUntilFriday);
    }

    private static string GetNextQuarterlyTaxDeadline(DateTime today)
    {
        var year = today.Year;
        var deadlines = new[]
        {
            (new DateTime(year, 1, 31), "Q4 941 / 940 / M-941 / PFML"),
            (new DateTime(year, 4, 30), "Q1 941 / M-941 / PFML / DUA"),
            (new DateTime(year, 7, 31), "Q2 941 / M-941 / PFML / DUA"),
            (new DateTime(year, 10, 31), "Q3 941 / M-941 / PFML / DUA"),
            (new DateTime(year + 1, 1, 31), "Q4 941 / 940 / M-941 / PFML")
        };

        var next = deadlines.FirstOrDefault(d => d.Item1 >= today.Date);
        return $"{next.Item2} — due {next.Item1:MMM d, yyyy}";
    }
}
