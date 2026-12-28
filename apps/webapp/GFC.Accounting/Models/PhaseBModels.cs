using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GFC.Accounting.Models;

// ============================================================================
// #13 & #14 — Bank Accounts, Transactions CSV Import & Reconciliation
// ============================================================================

public enum BankTransactionMatchStatus
{
    Unmatched = 0,
    Matched = 1,
    Categorized = 2,
    Excluded = 3
}

[Table("BankAccounts", Schema = AccountingModule.SchemaName)]
public class BankAccount
{
    [Key]
    public int BankAccountId { get; set; }

    [Required]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    [StringLength(120)]
    public string InstitutionName { get; set; } = string.Empty;

    [StringLength(20)]
    public string AccountNumberLast4 { get; set; } = string.Empty;

    public int GlAccountId { get; set; }

    [ForeignKey(nameof(GlAccountId))]
    public Account GlAccount { get; set; } = null!;

    [Column(TypeName = "decimal(18,2)")]
    public decimal LastReconciledBalance { get; set; }

    public DateTime? LastReconciledDate { get; set; }
    public bool IsActive { get; set; } = true;
}

[Table("BankTransactions", Schema = AccountingModule.SchemaName)]
public class BankTransaction
{
    [Key]
    public long BankTransactionId { get; set; }

    public int BankAccountId { get; set; }

    [ForeignKey(nameof(BankAccountId))]
    public BankAccount BankAccount { get; set; } = null!;

    public DateTime TransactionDate { get; set; }

    [Required]
    [StringLength(300)]
    public string Description { get; set; } = string.Empty;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; } // Positive = deposit, Negative = withdrawal/expense

    [StringLength(100)]
    public string? Reference { get; set; }

    [StringLength(128)]
    public string? ImportHash { get; set; }

    public BankTransactionMatchStatus MatchStatus { get; set; } = BankTransactionMatchStatus.Unmatched;

    public int? CategorizedAccountId { get; set; }

    [ForeignKey(nameof(CategorizedAccountId))]
    public Account? CategorizedAccount { get; set; }

    public long? LinkedJournalEntryId { get; set; }

    public bool IsCleared { get; set; }
    public bool IsReconciled { get; set; }
    public DateTime ImportedUtc { get; set; } = DateTime.UtcNow;
}

[Table("BankReconciliations", Schema = AccountingModule.SchemaName)]
public class BankReconciliation
{
    [Key]
    public long BankReconciliationId { get; set; }

    public int BankAccountId { get; set; }

    [ForeignKey(nameof(BankAccountId))]
    public BankAccount BankAccount { get; set; } = null!;

    public DateTime StatementEndDate { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal BeginningBalance { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal StatementEndingBalance { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal ClearedBalance { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal Difference { get; set; }

    public bool IsFinalized { get; set; }
    public int FinalizedByUserId { get; set; }
    public DateTime FinalizedUtc { get; set; } = DateTime.UtcNow;
    public int PeriodId { get; set; }

    public ICollection<BankReconciliationItem> Items { get; set; } = new List<BankReconciliationItem>();
}

[Table("BankReconciliationItems", Schema = AccountingModule.SchemaName)]
public class BankReconciliationItem
{
    [Key]
    public long BankReconciliationItemId { get; set; }

    public long BankReconciliationId { get; set; }

    [ForeignKey(nameof(BankReconciliationId))]
    public BankReconciliation Reconciliation { get; set; } = null!;

    public long BankTransactionId { get; set; }

    [ForeignKey(nameof(BankTransactionId))]
    public BankTransaction BankTransaction { get; set; } = null!;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }
}

// ============================================================================
// #15 — Vendors, Bills & Accounts Payable (A/P)
// ============================================================================

public enum BillStatus
{
    Open = 0,
    PartiallyPaid = 1,
    Paid = 2,
    Voided = 3
}

[Table("Vendors", Schema = AccountingModule.SchemaName)]
public class Vendor
{
    [Key]
    public int VendorId { get; set; }

    [Required]
    [StringLength(150)]
    public string Name { get; set; } = string.Empty;

    [StringLength(150)]
    public string? ContactName { get; set; }

    [StringLength(150)]
    public string? Email { get; set; }

    [StringLength(40)]
    public string? Phone { get; set; }

    [StringLength(300)]
    public string? Address { get; set; }

    public int? DefaultExpenseAccountId { get; set; }

    [ForeignKey(nameof(DefaultExpenseAccountId))]
    public Account? DefaultExpenseAccount { get; set; }

    public bool Is1099Eligible { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

[Table("Bills", Schema = AccountingModule.SchemaName)]
public class Bill
{
    [Key]
    public long BillId { get; set; }

    public int VendorId { get; set; }

    [ForeignKey(nameof(VendorId))]
    public Vendor Vendor { get; set; } = null!;

    [StringLength(60)]
    public string BillNumber { get; set; } = string.Empty;

    public DateTime BillDate { get; set; } = DateTime.Today;
    public DateTime DueDate { get; set; } = DateTime.Today.AddDays(30);

    public int ExpenseAccountId { get; set; }

    [ForeignKey(nameof(ExpenseAccountId))]
    public Account ExpenseAccount { get; set; } = null!;

    [StringLength(300)]
    public string Memo { get; set; } = string.Empty;

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalAmount { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal PaidAmount { get; set; }

    public BillStatus Status { get; set; } = BillStatus.Open;
    public long? JournalEntryId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<BillPayment> Payments { get; set; } = new List<BillPayment>();

    [NotMapped]
    public decimal BalanceDue => Math.Max(0m, TotalAmount - PaidAmount);
}

[Table("BillPayments", Schema = AccountingModule.SchemaName)]
public class BillPayment
{
    [Key]
    public long BillPaymentId { get; set; }

    public long BillId { get; set; }

    [ForeignKey(nameof(BillId))]
    public Bill Bill { get; set; } = null!;

    public DateTime PaymentDate { get; set; } = DateTime.Today;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }

    [StringLength(40)]
    public string PaymentMethod { get; set; } = "Check";

    [StringLength(60)]
    public string? ReferenceNumber { get; set; }

    public int BankGlAccountId { get; set; }
    public long? JournalEntryId { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

// ============================================================================
// #16 — Customers, Invoices & Accounts Receivable (A/R)
// ============================================================================

public enum InvoiceStatus
{
    Open = 0,
    PartiallyPaid = 1,
    Paid = 2,
    Voided = 3
}

[Table("Customers", Schema = AccountingModule.SchemaName)]
public class Customer
{
    [Key]
    public int CustomerId { get; set; }

    [Required]
    [StringLength(150)]
    public string Name { get; set; } = string.Empty;

    [StringLength(150)]
    public string? Email { get; set; }

    [StringLength(40)]
    public string? Phone { get; set; }

    [StringLength(300)]
    public string? BillingAddress { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

[Table("Invoices", Schema = AccountingModule.SchemaName)]
public class Invoice
{
    [Key]
    public long InvoiceId { get; set; }

    public int CustomerId { get; set; }

    [ForeignKey(nameof(CustomerId))]
    public Customer Customer { get; set; } = null!;

    [Required]
    [StringLength(40)]
    public string InvoiceNumber { get; set; } = string.Empty;

    public DateTime InvoiceDate { get; set; } = DateTime.Today;
    public DateTime DueDate { get; set; } = DateTime.Today.AddDays(30);

    [StringLength(300)]
    public string? Memo { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalAmount { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal PaidAmount { get; set; }

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Open;
    public long? JournalEntryId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<InvoiceLineItem> LineItems { get; set; } = new List<InvoiceLineItem>();
    public ICollection<InvoicePayment> Payments { get; set; } = new List<InvoicePayment>();

    [NotMapped]
    public decimal BalanceDue => Math.Max(0m, TotalAmount - PaidAmount);
}

[Table("InvoiceLineItems", Schema = AccountingModule.SchemaName)]
public class InvoiceLineItem
{
    [Key]
    public long InvoiceLineItemId { get; set; }

    public long InvoiceId { get; set; }

    [ForeignKey(nameof(InvoiceId))]
    public Invoice Invoice { get; set; } = null!;

    [Required]
    [StringLength(250)]
    public string Description { get; set; } = string.Empty;

    public int RevenueAccountId { get; set; }

    [ForeignKey(nameof(RevenueAccountId))]
    public Account RevenueAccount { get; set; } = null!;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Quantity { get; set; } = 1m;

    [Column(TypeName = "decimal(18,2)")]
    public decimal UnitPrice { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal LineTotal { get; set; }
}

[Table("InvoicePayments", Schema = AccountingModule.SchemaName)]
public class InvoicePayment
{
    [Key]
    public long InvoicePaymentId { get; set; }

    public long InvoiceId { get; set; }

    [ForeignKey(nameof(InvoiceId))]
    public Invoice Invoice { get; set; } = null!;

    public DateTime PaymentDate { get; set; } = DateTime.Today;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }

    [StringLength(40)]
    public string PaymentMethod { get; set; } = "Check";

    [StringLength(60)]
    public string? ReferenceNumber { get; set; }

    public int DepositGlAccountId { get; set; }
    public long? JournalEntryId { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

// ============================================================================
// #17 — Financial Reports DTOs
// ============================================================================

public record AgingBucketRow(
    string EntityName,
    decimal Current,
    decimal Days1To30,
    decimal Days31To60,
    decimal Days61To90,
    decimal Over90)
{
    public decimal Total => Current + Days1To30 + Days31To60 + Days61To90 + Over90;
}

public record ReportLine(string AccountNumber, string AccountName, AccountType Type, decimal Amount);

public class ProfitAndLossReport
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public List<ReportLine> RevenueLines { get; set; } = new();
    public List<ReportLine> ExpenseLines { get; set; } = new();
    public decimal TotalRevenue => RevenueLines.Sum(x => x.Amount);
    public decimal TotalExpenses => ExpenseLines.Sum(x => x.Amount);
    public decimal NetIncome => TotalRevenue - TotalExpenses;
}

public class BalanceSheetReport
{
    public DateTime AsOfDate { get; set; }
    public List<ReportLine> AssetLines { get; set; } = new();
    public List<ReportLine> LiabilityLines { get; set; } = new();
    public List<ReportLine> EquityLines { get; set; } = new();
    public decimal NetIncomeYtd { get; set; }
    public decimal TotalAssets => AssetLines.Sum(x => x.Amount);
    public decimal TotalLiabilities => LiabilityLines.Sum(x => x.Amount);
    public decimal TotalEquity => EquityLines.Sum(x => x.Amount) + NetIncomeYtd;
}
