using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Subledgers;

public interface IVendorApService
{
    Task<List<Vendor>> GetVendorsAsync();
    Task<Vendor> SaveVendorAsync(Vendor vendor);
    Task<List<Bill>> GetBillsAsync(bool includePaid = true);
    Task<Bill> CreateBillAsync(Bill bill);
    Task RecordBillPaymentAsync(long billId, decimal amount, DateTime paymentDate, int bankGlAccountId, string method, string? reference);
    Task<List<AgingBucketRow>> GetApAgingAsync(DateTime? asOfDate = null);
}

public class VendorApService : IVendorApService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly IAccountingService _accountingService;

    public VendorApService(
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

    public async Task<List<Vendor>> GetVendorsAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewVendors");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.Vendors.AsNoTracking()
            .Include(v => v.DefaultExpenseAccount)
            .Where(v => v.IsActive)
            .OrderBy(v => v.Name)
            .ToListAsync();
    }

    public async Task<Vendor> SaveVendorAsync(Vendor vendor)
    {
        await _permissionGuard.EnsureAccessAsync("SaveVendor");
        if (string.IsNullOrWhiteSpace(vendor.Name))
            throw new InvalidOperationException("Vendor name is required.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        if (vendor.VendorId == 0)
        {
            vendor.Name = vendor.Name.Trim();
            vendor.CreatedUtc = DateTime.UtcNow;
            db.Vendors.Add(vendor);
        }
        else
        {
            var existing = await db.Vendors.FindAsync(vendor.VendorId)
                           ?? throw new InvalidOperationException("Vendor not found.");
            existing.Name = vendor.Name.Trim();
            existing.ContactName = vendor.ContactName;
            existing.Email = vendor.Email;
            existing.Phone = vendor.Phone;
            existing.Address = vendor.Address;
            existing.DefaultExpenseAccountId = vendor.DefaultExpenseAccountId;
            existing.Is1099Eligible = vendor.Is1099Eligible;
            existing.IsActive = vendor.IsActive;
        }

        await db.SaveChangesAsync();
        await _auditService.LogAsync("SAVE_VENDOR", "Vendor", vendor.VendorId.ToString(), vendor.Name);
        return vendor;
    }

    public async Task<List<Bill>> GetBillsAsync(bool includePaid = true)
    {
        await _permissionGuard.EnsureAccessAsync("ViewBills");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.Bills.AsNoTracking()
            .Include(b => b.Vendor)
            .Include(b => b.ExpenseAccount)
            .Include(b => b.Payments)
            .AsQueryable();

        if (!includePaid)
            query = query.Where(b => b.Status == BillStatus.Open || b.Status == BillStatus.PartiallyPaid);

        return await query.OrderBy(b => b.DueDate).ThenByDescending(b => b.BillId).ToListAsync();
    }

    public async Task<Bill> CreateBillAsync(Bill bill)
    {
        await _permissionGuard.EnsureAccessAsync("CreateBill");
        if (bill.TotalAmount <= 0)
            throw new InvalidOperationException("Bill amount must be greater than zero.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var apAccount = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountNumber == "2000")
            ?? throw new InvalidOperationException("Accounts Payable (2000) system account not found.");

        var vendor = await db.Vendors.AsNoTracking().FirstOrDefaultAsync(v => v.VendorId == bill.VendorId)
                     ?? throw new InvalidOperationException("Vendor not found.");

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = bill.BillDate,
            Memo = $"Bill {bill.BillNumber} — {vendor.Name}: {bill.Memo}".Trim(),
            SourceType = "Bill",
            SourceReference = bill.BillNumber,
            Lines = new List<JournalEntryLine>
            {
                new() { AccountId = bill.ExpenseAccountId, Debit = bill.TotalAmount, LineDescription = bill.Memo, NameReference = vendor.Name },
                new() { AccountId = apAccount.AccountId, Credit = bill.TotalAmount, LineDescription = bill.Memo, NameReference = vendor.Name }
            }
        });

        bill.JournalEntryId = je.JournalEntryId;
        bill.PaidAmount = 0m;
        bill.Status = BillStatus.Open;
        bill.CreatedUtc = DateTime.UtcNow;

        db.Bills.Add(bill);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("CREATE_BILL", "Bill", bill.BillId.ToString(),
            $"{vendor.Name} #{bill.BillNumber} ({bill.TotalAmount:C})");

        return bill;
    }

    public async Task RecordBillPaymentAsync(
        long billId,
        decimal amount,
        DateTime paymentDate,
        int bankGlAccountId,
        string method,
        string? reference)
    {
        var user = await _permissionGuard.EnsureAccessAsync("PayBill");
        if (amount <= 0)
            throw new InvalidOperationException("Payment amount must be greater than zero.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var bill = await db.Bills.Include(b => b.Vendor).FirstOrDefaultAsync(b => b.BillId == billId)
                   ?? throw new InvalidOperationException("Bill not found.");

        if (amount > bill.BalanceDue)
            throw new InvalidOperationException($"Payment ({amount:C}) exceeds remaining balance ({bill.BalanceDue:C}).");

        var apAccount = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountNumber == "2000")
            ?? throw new InvalidOperationException("Accounts Payable (2000) system account not found.");

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = paymentDate,
            Memo = $"Bill Payment — {bill.Vendor.Name} #{bill.BillNumber}",
            SourceType = "BillPayment",
            SourceReference = reference,
            Lines = new List<JournalEntryLine>
            {
                new() { AccountId = apAccount.AccountId, Debit = amount, NameReference = bill.Vendor.Name },
                new() { AccountId = bankGlAccountId, Credit = amount, NameReference = bill.Vendor.Name }
            }
        });

        bill.Payments.Add(new BillPayment
        {
            PaymentDate = paymentDate.Date,
            Amount = amount,
            PaymentMethod = string.IsNullOrWhiteSpace(method) ? "Check" : method.Trim(),
            ReferenceNumber = reference,
            BankGlAccountId = bankGlAccountId,
            JournalEntryId = je.JournalEntryId,
            CreatedByUserId = user.UserId,
            CreatedUtc = DateTime.UtcNow
        });

        bill.PaidAmount += amount;
        bill.Status = bill.PaidAmount >= bill.TotalAmount ? BillStatus.Paid : BillStatus.PartiallyPaid;
        await db.SaveChangesAsync();

        await _auditService.LogAsync("PAY_BILL", "Bill", bill.BillId.ToString(),
            $"Paid {amount:C} toward {bill.Vendor.Name} #{bill.BillNumber} ({method} {reference})");
    }

    public async Task<List<AgingBucketRow>> GetApAgingAsync(DateTime? asOfDate = null)
    {
        await _permissionGuard.EnsureAccessAsync("ViewApAging");
        var refDate = (asOfDate ?? DateTime.Today).Date;
        await using var db = await _dbFactory.CreateDbContextAsync();

        var openBills = await db.Bills.AsNoTracking()
            .Include(b => b.Vendor)
            .Where(b => b.Status == BillStatus.Open || b.Status == BillStatus.PartiallyPaid)
            .ToListAsync();

        return openBills
            .GroupBy(b => b.Vendor.Name)
            .Select(g =>
            {
                decimal current = 0, d1 = 0, d31 = 0, d61 = 0, d90 = 0;
                foreach (var b in g)
                {
                    var due = b.BalanceDue;
                    var daysPast = (refDate - b.DueDate.Date).Days;
                    if (daysPast <= 0) current += due;
                    else if (daysPast <= 30) d1 += due;
                    else if (daysPast <= 60) d31 += due;
                    else if (daysPast <= 90) d61 += due;
                    else d90 += due;
                }
                return new AgingBucketRow(g.Key, current, d1, d31, d61, d90);
            })
            .OrderByDescending(r => r.Total)
            .ToList();
    }
}
