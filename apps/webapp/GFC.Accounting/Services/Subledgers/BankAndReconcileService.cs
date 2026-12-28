using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Subledgers;

public interface IBankAndReconcileService
{
    Task<List<BankAccount>> GetBankAccountsAsync();
    Task<List<BankTransaction>> GetTransactionsAsync(int bankAccountId, BankTransactionMatchStatus? statusFilter = null);
    Task<int> ImportCsvAsync(int bankAccountId, string csvContent);
    Task CategorizeAndPostAsync(long bankTransactionId, int offsetAccountId, string? memo = null);
    Task SetExcludedAsync(long bankTransactionId, bool excluded);

    Task<List<BankTransaction>> GetReconcileCandidatesAsync(int bankAccountId, DateTime statementEndDate);
    Task<BankReconciliation> FinalizeReconciliationAsync(
        int bankAccountId,
        DateTime statementEndDate,
        decimal statementEndingBalance,
        List<long> clearedTransactionIds,
        bool lockPeriod);
    Task<List<BankReconciliation>> GetReconciliationHistoryAsync(int bankAccountId);
}

public class BankAndReconcileService : IBankAndReconcileService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly IAccountingService _accountingService;

    public BankAndReconcileService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard,
        IAccountingAuditService auditService,
        IAccountingService accountingService)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
        _auditService = auditService;
        _accountingService = accountingService;
    }

    public async Task<List<BankAccount>> GetBankAccountsAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewBankAccounts");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.BankAccounts.AsNoTracking()
            .Include(b => b.GlAccount)
            .Where(b => b.IsActive)
            .OrderBy(b => b.Name)
            .ToListAsync();
    }

    public async Task<List<BankTransaction>> GetTransactionsAsync(int bankAccountId, BankTransactionMatchStatus? statusFilter = null)
    {
        await _permissionGuard.EnsureAccessAsync("ViewBankTransactions");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.BankTransactions.AsNoTracking()
            .Include(t => t.CategorizedAccount)
            .Where(t => t.BankAccountId == bankAccountId);

        if (statusFilter.HasValue)
            query = query.Where(t => t.MatchStatus == statusFilter.Value);

        return await query
            .OrderByDescending(t => t.TransactionDate)
            .ThenByDescending(t => t.BankTransactionId)
            .Take(500)
            .ToListAsync();
    }

    public async Task<int> ImportCsvAsync(int bankAccountId, string csvContent)
    {
        await _permissionGuard.EnsureAccessAsync("ImportBankCsv");
        if (string.IsNullOrWhiteSpace(csvContent))
            return 0;

        await using var db = await _dbFactory.CreateDbContextAsync();
        var existingHashes = (await db.BankTransactions
            .AsNoTracking()
            .Where(t => t.BankAccountId == bankAccountId && t.ImportHash != null)
            .Select(t => t.ImportHash!)
            .ToListAsync())
            .ToHashSet();

        var lines = csvContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var added = 0;

        foreach (var rawLine in lines)
        {
            var cols = SplitCsvLine(rawLine);
            if (cols.Count < 3) continue;

            // Skip header row
            if (!DateTime.TryParse(cols[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                continue;

            var description = cols[1].Trim();
            var amtRaw = cols[2].Trim().Replace("$", "").Replace(",", "");
            if (!decimal.TryParse(amtRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out var amount))
                continue;

            var reference = cols.Count > 3 ? cols[3].Trim() : null;
            var hash = ComputeHash($"{bankAccountId}|{txDate:yyyy-MM-dd}|{description}|{amount:F2}|{reference}");
            if (!existingHashes.Add(hash))
                continue;

            db.BankTransactions.Add(new BankTransaction
            {
                BankAccountId = bankAccountId,
                TransactionDate = txDate.Date,
                Description = description.Length > 300 ? description[..300] : description,
                Amount = amount,
                Reference = reference,
                ImportHash = hash,
                MatchStatus = BankTransactionMatchStatus.Unmatched,
                ImportedUtc = DateTime.UtcNow
            });
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync();
            await _auditService.LogAsync("IMPORT_BANK_CSV", "BankAccount", bankAccountId.ToString(),
                $"Imported {added} new bank transaction(s).");
        }

        return added;
    }

    public async Task CategorizeAndPostAsync(long bankTransactionId, int offsetAccountId, string? memo = null)
    {
        await _permissionGuard.EnsureAccessAsync("CategorizeBankTransaction");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var tx = await db.BankTransactions
            .Include(t => t.BankAccount)
            .FirstOrDefaultAsync(t => t.BankTransactionId == bankTransactionId)
            ?? throw new InvalidOperationException("Bank transaction not found.");

        if (tx.Amount == 0)
            throw new InvalidOperationException("Cannot post a zero-dollar transaction.");

        var absAmount = Math.Abs(tx.Amount);
        var entry = new JournalEntry
        {
            EntryDate = tx.TransactionDate,
            Memo = string.IsNullOrWhiteSpace(memo) ? tx.Description : memo.Trim(),
            SourceType = "BankFeed",
            SourceReference = tx.Reference ?? $"BT-{tx.BankTransactionId}",
            Lines = tx.Amount > 0
                ? new List<JournalEntryLine>
                {
                    new() { AccountId = tx.BankAccount.GlAccountId, Debit = absAmount, LineDescription = tx.Description },
                    new() { AccountId = offsetAccountId, Credit = absAmount, LineDescription = tx.Description }
                }
                : new List<JournalEntryLine>
                {
                    new() { AccountId = offsetAccountId, Debit = absAmount, LineDescription = tx.Description },
                    new() { AccountId = tx.BankAccount.GlAccountId, Credit = absAmount, LineDescription = tx.Description }
                }
        };

        var posted = await _accountingService.CreateAndPostJournalEntryAsync(entry, postImmediately: true);

        tx.CategorizedAccountId = offsetAccountId;
        tx.LinkedJournalEntryId = posted.JournalEntryId;
        tx.MatchStatus = BankTransactionMatchStatus.Categorized;
        await db.SaveChangesAsync();
    }

    public async Task SetExcludedAsync(long bankTransactionId, bool excluded)
    {
        await _permissionGuard.EnsureAccessAsync("ExcludeBankTransaction");
        await using var db = await _dbFactory.CreateDbContextAsync();
        var tx = await db.BankTransactions.FindAsync(bankTransactionId)
                 ?? throw new InvalidOperationException("Bank transaction not found.");

        if (tx.IsReconciled)
            throw new InvalidOperationException("Reconciled transactions cannot be modified.");

        tx.MatchStatus = excluded ? BankTransactionMatchStatus.Excluded : BankTransactionMatchStatus.Unmatched;
        await db.SaveChangesAsync();
    }

    public async Task<List<BankTransaction>> GetReconcileCandidatesAsync(int bankAccountId, DateTime statementEndDate)
    {
        await _permissionGuard.EnsureAccessAsync("ViewReconciliation");
        await using var db = await _dbFactory.CreateDbContextAsync();

        return await db.BankTransactions
            .AsNoTracking()
            .Where(t => t.BankAccountId == bankAccountId
                        && !t.IsReconciled
                        && t.MatchStatus != BankTransactionMatchStatus.Excluded
                        && t.TransactionDate <= statementEndDate.Date)
            .OrderBy(t => t.TransactionDate)
            .ThenBy(t => t.BankTransactionId)
            .ToListAsync();
    }

    public async Task<BankReconciliation> FinalizeReconciliationAsync(
        int bankAccountId,
        DateTime statementEndDate,
        decimal statementEndingBalance,
        List<long> clearedTransactionIds,
        bool lockPeriod)
    {
        var user = await _permissionGuard.EnsureAccessAsync("FinalizeReconciliation");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var bank = await db.BankAccounts.FindAsync(bankAccountId)
                   ?? throw new InvalidOperationException("Bank account not found.");

        var cleared = await db.BankTransactions
            .Where(t => t.BankAccountId == bankAccountId
                        && !t.IsReconciled
                        && clearedTransactionIds.Contains(t.BankTransactionId))
            .ToListAsync();

        var clearedBalance = bank.LastReconciledBalance + cleared.Sum(t => t.Amount);
        var difference = statementEndingBalance - clearedBalance;

        if (difference != 0m)
            throw new InvalidOperationException($"Reconciliation difference must be $0.00 before finishing. Current difference: {difference:C}.");

        var period = await db.AccountingPeriods
            .FirstOrDefaultAsync(p => p.Year == statementEndDate.Year && p.Month == statementEndDate.Month);

        if (period == null)
        {
            period = new AccountingPeriod { Year = statementEndDate.Year, Month = statementEndDate.Month };
            db.AccountingPeriods.Add(period);
            await db.SaveChangesAsync();
        }

        if (lockPeriod)
        {
            period.IsLocked = true;
            period.LockedByUserId = user.UserId;
            period.LockedUtc = DateTime.UtcNow;
            period.Notes = $"Locked by bank reconciliation ({bank.Name}, ending {statementEndDate:yyyy-MM-dd})";
        }

        var rec = new BankReconciliation
        {
            BankAccountId = bankAccountId,
            StatementEndDate = statementEndDate.Date,
            BeginningBalance = bank.LastReconciledBalance,
            StatementEndingBalance = statementEndingBalance,
            ClearedBalance = clearedBalance,
            Difference = 0m,
            IsFinalized = true,
            FinalizedByUserId = user.UserId,
            FinalizedUtc = DateTime.UtcNow,
            PeriodId = period.PeriodId,
            Items = cleared.Select(t => new BankReconciliationItem
            {
                BankTransactionId = t.BankTransactionId,
                Amount = t.Amount
            }).ToList()
        };

        foreach (var tx in cleared)
        {
            tx.IsCleared = true;
            tx.IsReconciled = true;
        }

        bank.LastReconciledBalance = statementEndingBalance;
        bank.LastReconciledDate = statementEndDate.Date;

        db.BankReconciliations.Add(rec);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("FINALIZE_RECONCILIATION", "BankReconciliation", rec.BankReconciliationId.ToString(),
            $"Reconciled {bank.Name} through {statementEndDate:yyyy-MM-dd} at {statementEndingBalance:C}. Period locked: {lockPeriod}.");

        return rec;
    }

    public async Task<List<BankReconciliation>> GetReconciliationHistoryAsync(int bankAccountId)
    {
        await _permissionGuard.EnsureAccessAsync("ViewReconciliation");
        await using var db = await _dbFactory.CreateDbContextAsync();

        return await db.BankReconciliations
            .AsNoTracking()
            .Where(r => r.BankAccountId == bankAccountId)
            .OrderByDescending(r => r.StatementEndDate)
            .Take(24)
            .ToListAsync();
    }

    private static List<string> SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in line)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (ch == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        result.Add(current.ToString());
        return result;
    }

    private static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes);
    }
}
