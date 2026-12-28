using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GFC.Accounting.Models;

public enum AccountType
{
    Asset = 1,
    Liability = 2,
    Equity = 3,
    Revenue = 4,
    Expense = 5
}

public enum JournalEntryStatus
{
    Draft = 0,
    Posted = 1,
    Voided = 2
}

/// <summary>
/// Chart of Accounts entry stored in <c>accounting.Accounts</c>.
/// </summary>
[Table("Accounts", Schema = AccountingModule.SchemaName)]
public class Account
{
    [Key]
    public int AccountId { get; set; }

    [Required]
    [StringLength(20)]
    public string AccountNumber { get; set; } = string.Empty;

    [Required]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    public AccountType AccountType { get; set; }

    [StringLength(60)]
    public string SubType { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Description { get; set; }

    public int? ParentAccountId { get; set; }

    [ForeignKey(nameof(ParentAccountId))]
    public Account? ParentAccount { get; set; }

    public bool IsSystemAccount { get; set; }
    public bool IsActive { get; set; } = true;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedUtc { get; set; }

    public ICollection<JournalEntryLine> JournalLines { get; set; } = new List<JournalEntryLine>();
}

/// <summary>
/// Double-entry journal header stored in <c>accounting.JournalEntries</c>.
/// </summary>
[Table("JournalEntries", Schema = AccountingModule.SchemaName)]
public class JournalEntry
{
    [Key]
    public long JournalEntryId { get; set; }

    [Required]
    [StringLength(30)]
    public string EntryNumber { get; set; } = string.Empty;

    public DateTime EntryDate { get; set; } = DateTime.Today;

    [Required]
    [StringLength(300)]
    public string Memo { get; set; } = string.Empty;

    [StringLength(60)]
    public string SourceType { get; set; } = "Manual";

    [StringLength(60)]
    public string? SourceReference { get; set; }

    public JournalEntryStatus Status { get; set; } = JournalEntryStatus.Draft;

    public int CreatedByUserId { get; set; }

    [StringLength(100)]
    public string CreatedByUsername { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public int? PostedByUserId { get; set; }
    public DateTime? PostedUtc { get; set; }

    public ICollection<JournalEntryLine> Lines { get; set; } = new List<JournalEntryLine>();
}

/// <summary>
/// Single debit or credit line belonging to a <see cref="JournalEntry"/>.
/// </summary>
[Table("JournalEntryLines", Schema = AccountingModule.SchemaName)]
public class JournalEntryLine
{
    [Key]
    public long JournalEntryLineId { get; set; }

    public long JournalEntryId { get; set; }

    [ForeignKey(nameof(JournalEntryId))]
    public JournalEntry JournalEntry { get; set; } = null!;

    public int AccountId { get; set; }

    [ForeignKey(nameof(AccountId))]
    public Account Account { get; set; } = null!;

    [StringLength(250)]
    public string? LineDescription { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal Debit { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal Credit { get; set; }

    [StringLength(120)]
    public string? NameReference { get; set; }
}

/// <summary>
/// Monthly period lock record stored in <c>accounting.AccountingPeriods</c>.
/// </summary>
[Table("AccountingPeriods", Schema = AccountingModule.SchemaName)]
public class AccountingPeriod
{
    [Key]
    public int PeriodId { get; set; }

    public int Year { get; set; }
    public int Month { get; set; }

    public bool IsLocked { get; set; }
    public int? LockedByUserId { get; set; }
    public DateTime? LockedUtc { get; set; }

    [StringLength(300)]
    public string? Notes { get; set; }
}

/// <summary>
/// Security and compliance audit log stored in <c>accounting.AccountingAuditLog</c>.
/// </summary>
[Table("AccountingAuditLog", Schema = AccountingModule.SchemaName)]
public class AccountingAuditLog
{
    [Key]
    public long AuditLogId { get; set; }

    public int UserId { get; set; }

    [StringLength(100)]
    public string Username { get; set; } = string.Empty;

    [Required]
    [StringLength(80)]
    public string Action { get; set; } = string.Empty;

    [StringLength(60)]
    public string EntityType { get; set; } = string.Empty;

    [StringLength(80)]
    public string EntityId { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? Details { get; set; }

    [StringLength(64)]
    public string? IpAddress { get; set; }

    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Club-relevant KPI summary shown on the /accounting Dashboard.
/// </summary>
public class AccountingDashboardKpis
{
    public decimal TotalCashBalance { get; set; }
    public decimal TotalAssets { get; set; }
    public decimal TotalLiabilities { get; set; }
    public decimal NetIncomeYtd { get; set; }
    public int ActiveAccountCount { get; set; }
    public int PostedEntryCount { get; set; }

    // Club-relevant operational KPIs (populated by Phases B & C)
    public DateTime? NextPayrollDue { get; set; }
    public string UpcomingMaTaxDeadline { get; set; } = "941 / M-941 / PFML Quarterly";
    public int UnreconciledBankItems { get; set; }
    public int UnpaidBillsCount { get; set; }
    public int OpenInvoicesCount { get; set; }
}

/// <summary>
/// Lightweight projection of an account with its computed posted balance.
/// </summary>
public record AccountBalanceSummary(
    int AccountId,
    string AccountNumber,
    string Name,
    AccountType AccountType,
    string SubType,
    bool IsSystemAccount,
    bool IsActive,
    decimal Balance);
