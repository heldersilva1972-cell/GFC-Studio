using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Subledgers;

public interface IContractorService
{
    Task<List<ContractorYtdSummary>> GetContractorsYtdAsync(int taxYear);
    Task<Contractor> SaveContractorAsync(Contractor contractor, string? plainTin, string? plainRouting, string? plainAccount);
    Task<ContractorPayment> RecordPaymentAsync(ContractorPayment payment, int bankGlAccountId);
}

public class ContractorService : IContractorService
{
    private const decimal Threshold1099 = 600.00m;

    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly ISensitiveDataProtector _protector;
    private readonly IAccountingService _accountingService;

    public ContractorService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard,
        IAccountingAuditService auditService,
        ISensitiveDataProtector protector,
        IAccountingService accountingService)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
        _auditService = auditService;
        _protector = protector;
        _accountingService = accountingService;
    }

    public async Task<List<ContractorYtdSummary>> GetContractorsYtdAsync(int taxYear)
    {
        await _permissionGuard.EnsureAccessAsync("ViewContractors");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var contractors = await db.Contractors.AsNoTracking()
            .Include(c => c.Payments)
            .Where(c => c.IsActive)
            .OrderBy(c => c.Name)
            .ToListAsync();

        return contractors.Select(c =>
        {
            var ytd = c.Payments.Where(p => p.PaymentDate.Year == taxYear).Sum(p => p.Amount);
            return new ContractorYtdSummary(c.ContractorId, c.Name, c.BusinessName, c.Email, c.EncryptedTin, ytd, ytd >= Threshold1099);
        }).ToList();
    }

    public async Task<Contractor> SaveContractorAsync(Contractor contractor, string? plainTin, string? plainRouting, string? plainAccount)
    {
        await _permissionGuard.EnsureAccessAsync("SaveContractor");
        if (string.IsNullOrWhiteSpace(contractor.Name))
            throw new InvalidOperationException("Contractor name is required.");

        if (!string.IsNullOrWhiteSpace(plainTin))
            contractor.EncryptedTin = _protector.Protect(plainTin.Trim());
        if (!string.IsNullOrWhiteSpace(plainRouting))
            contractor.EncryptedRoutingNumber = _protector.Protect(plainRouting.Trim());
        if (!string.IsNullOrWhiteSpace(plainAccount))
            contractor.EncryptedAccountNumber = _protector.Protect(plainAccount.Trim());

        await using var db = await _dbFactory.CreateDbContextAsync();
        if (contractor.ContractorId == 0)
        {
            contractor.CreatedUtc = DateTime.UtcNow;
            db.Contractors.Add(contractor);
        }
        else
        {
            db.Contractors.Update(contractor);
        }

        await db.SaveChangesAsync();
        await _auditService.LogAsync("SAVE_CONTRACTOR", "Contractor", contractor.ContractorId.ToString(), contractor.Name);
        return contractor;
    }

    public async Task<ContractorPayment> RecordPaymentAsync(ContractorPayment payment, int bankGlAccountId)
    {
        await _permissionGuard.EnsureAccessAsync("RecordContractorPayment");
        if (payment.Amount <= 0)
            throw new InvalidOperationException("Payment amount must be greater than zero.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var contractor = await db.Contractors.AsNoTracking().FirstOrDefaultAsync(c => c.ContractorId == payment.ContractorId)
                         ?? throw new InvalidOperationException("Contractor not found.");
        var expAcct = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.AccountNumber == "5400")
                      ?? throw new InvalidOperationException("Contractor Expense (5400) account not found.");

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = payment.PaymentDate,
            Memo = $"1099 Payment — {contractor.Name}: {payment.Description}".Trim(),
            SourceType = "ContractorPayment",
            SourceReference = payment.ReferenceNumber,
            Lines = new List<JournalEntryLine>
            {
                new() { AccountId = expAcct.AccountId, Debit = payment.Amount, NameReference = contractor.Name },
                new() { AccountId = bankGlAccountId, Credit = payment.Amount, NameReference = contractor.Name }
            }
        });

        payment.JournalEntryId = je.JournalEntryId;
        payment.CreatedUtc = DateTime.UtcNow;
        db.ContractorPayments.Add(payment);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("PAY_CONTRACTOR", "Contractor", contractor.ContractorId.ToString(),
            $"Paid {payment.Amount:C} to {contractor.Name}");

        return payment;
    }
}
