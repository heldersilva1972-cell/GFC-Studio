using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GFC.Accounting.Models;

// ============================================================================
// #6 — Versioned TaxRates Table (Federal + Massachusetts)
// ============================================================================

[Table("TaxRates", Schema = AccountingModule.SchemaName)]
public class TaxRate
{
    [Key]
    public int TaxRateId { get; set; }

    [Required]
    [StringLength(40)]
    public string Jurisdiction { get; set; } = string.Empty; // Federal, MA, Club

    [Required]
    [StringLength(60)]
    public string TaxCode { get; set; } = string.Empty; // FICA_SS_EE, FICA_MED_EE, FUTA, MA_INCOME, MA_PFML_EE, MA_PFML_ER, MA_SUI

    [StringLength(150)]
    public string DisplayName { get; set; } = string.Empty;

    [Column(TypeName = "decimal(9,6)")]
    public decimal Rate { get; set; } // e.g., 0.062000 for 6.2%

    [Column(TypeName = "decimal(18,2)")]
    public decimal? AnnualWageCap { get; set; } // e.g., 176100 for SS, 7000 for FUTA, 15000 for MA SUI

    public DateTime EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public bool IsEmployerTax { get; set; }
    public bool IsActive { get; set; } = true;
}

// ============================================================================
// #5, #7, #8 — Payroll Runs & Lines (Option A: Runtime Overrides, no #4 tables)
// ============================================================================

public enum PayrollRunStatus
{
    Draft = 0,
    Posted = 1,
    Voided = 2
}

[Table("PayrollRuns", Schema = AccountingModule.SchemaName)]
public class PayrollRun
{
    [Key]
    public long PayrollRunId { get; set; }

    [Required]
    [StringLength(30)]
    public string RunNumber { get; set; } = string.Empty;

    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public DateTime PayDate { get; set; }

    public PayrollRunStatus Status { get; set; } = PayrollRunStatus.Draft;

    [Column(TypeName = "decimal(18,2)")] public decimal TotalGross { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalFederalWithholding { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalFicaEmployee { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalMaWithholding { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalPfmlEmployee { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalNetPay { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal TotalEmployerTaxes { get; set; }

    public long? JournalEntryId { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<PayrollRunLine> Lines { get; set; } = new List<PayrollRunLine>();
}

[Table("PayrollRunLines", Schema = AccountingModule.SchemaName)]
public class PayrollRunLine
{
    [Key]
    public long PayrollRunLineId { get; set; }

    public long PayrollRunId { get; set; }

    [ForeignKey(nameof(PayrollRunId))]
    public PayrollRun PayrollRun { get; set; } = null!;

    [StringLength(60)]
    public string ExternalEmployeeRef { get; set; } = string.Empty; // Read-only reference from existing club app (Option A)

    [Required]
    [StringLength(150)]
    public string EmployeeName { get; set; } = string.Empty;

    [StringLength(150)]
    public string? EmployeeEmail { get; set; }

    [Column(TypeName = "decimal(10,2)")] public decimal RegularHours { get; set; }
    [Column(TypeName = "decimal(10,2)")] public decimal OvertimeHours { get; set; }
    [Column(TypeName = "decimal(10,2)")] public decimal HourlyRate { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal Tips { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal GrossPay { get; set; }

    [Column(TypeName = "decimal(18,2)")] public decimal FederalWithholding { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal SocialSecurityEmployee { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MedicareEmployee { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MaWithholding { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MaPfmlEmployee { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal NetPay { get; set; }

    [Column(TypeName = "decimal(18,2)")] public decimal SocialSecurityEmployer { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MedicareEmployer { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal FutaEmployer { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MaPfmlEmployer { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal MaSuiEmployer { get; set; }

    // Runtime-only overrides (not persisted raw) for Option A NACHA generation
    [NotMapped] public string? RoutingNumberOverride { get; set; }
    [NotMapped] public string? AccountNumberOverride { get; set; }
    [NotMapped] public decimal FederalWithholdingOverridePercent { get; set; } = 0.10m;
}

// ============================================================================
// #11 — Playwright Prep Hooks & Filing Status Tracking
// ============================================================================

public enum TaxFilingStatusState
{
    NotStarted = 0,
    PreFilled = 1,
    Filed = 2
}

[Table("TaxFilingStatuses", Schema = AccountingModule.SchemaName)]
public class TaxFilingStatus
{
    [Key]
    public int TaxFilingStatusId { get; set; }

    [Required]
    [StringLength(30)]
    public string Portal { get; set; } = string.Empty; // EFTPS, MassTaxConnect, DUA

    [Required]
    [StringLength(30)]
    public string FormCode { get; set; } = string.Empty; // 941, 940, M-941, PFML, SUI

    public int TaxYear { get; set; }
    public int Quarter { get; set; } // 1–4, or 0 for annual (940)

    public TaxFilingStatusState Status { get; set; } = TaxFilingStatusState.NotStarted;

    [Column(TypeName = "decimal(18,2)")]
    public decimal LiabilityAmount { get; set; }

    [StringLength(80)]
    public string? ConfirmationNumber { get; set; }

    public DateTime? UpdatedUtc { get; set; }
    public int UpdatedByUserId { get; set; }
}

// ============================================================================
// #12 — 1099 Contractors & YTD Payments (Encrypted TIN / Bank Fields)
// ============================================================================

[Table("Contractors", Schema = AccountingModule.SchemaName)]
public class Contractor
{
    [Key]
    public int ContractorId { get; set; }

    [Required]
    [StringLength(150)]
    public string Name { get; set; } = string.Empty;

    [StringLength(150)]
    public string? BusinessName { get; set; }

    [StringLength(150)]
    public string? Email { get; set; }

    [StringLength(300)]
    public string? Address { get; set; }

    // AES-GCM encrypted values (v1:...) stored in SQL Server
    [StringLength(500)]
    public string? EncryptedTin { get; set; }

    [StringLength(500)]
    public string? EncryptedRoutingNumber { get; set; }

    [StringLength(500)]
    public string? EncryptedAccountNumber { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<ContractorPayment> Payments { get; set; } = new List<ContractorPayment>();
}

[Table("ContractorPayments", Schema = AccountingModule.SchemaName)]
public class ContractorPayment
{
    [Key]
    public long ContractorPaymentId { get; set; }

    public int ContractorId { get; set; }

    [ForeignKey(nameof(ContractorId))]
    public Contractor Contractor { get; set; } = null!;

    public DateTime PaymentDate { get; set; } = DateTime.Today;

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }

    [StringLength(40)]
    public string PaymentMethod { get; set; } = "Check";

    [StringLength(60)]
    public string? ReferenceNumber { get; set; }

    [StringLength(250)]
    public string? Description { get; set; }

    public long? JournalEntryId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

// ============================================================================
// #18 — Time Tracking Approvals & PTO Policies / Balances
// ============================================================================

public enum TimesheetApprovalStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2
}

[Table("PtoPolicies", Schema = AccountingModule.SchemaName)]
public class PtoPolicy
{
    [Key]
    public int PtoPolicyId { get; set; }

    [Required]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    [Column(TypeName = "decimal(8,4)")]
    public decimal AccrualRatePerHour { get; set; } // e.g., 0.0333 (MA Earned Sick Time = 1 hr per 30 hrs)

    [Column(TypeName = "decimal(8,2)")]
    public decimal MaxAnnualHours { get; set; } = 40m;

    public bool CarryoverAllowed { get; set; } = true;
    public bool IsActive { get; set; } = true;
}

[Table("PtoBalances", Schema = AccountingModule.SchemaName)]
public class PtoBalance
{
    [Key]
    public int PtoBalanceId { get; set; }

    [Required]
    [StringLength(60)]
    public string ExternalEmployeeRef { get; set; } = string.Empty;

    [Required]
    [StringLength(150)]
    public string EmployeeName { get; set; } = string.Empty;

    public int PtoPolicyId { get; set; }

    [ForeignKey(nameof(PtoPolicyId))]
    public PtoPolicy PtoPolicy { get; set; } = null!;

    [Column(TypeName = "decimal(10,2)")] public decimal AccruedHours { get; set; }
    [Column(TypeName = "decimal(10,2)")] public decimal UsedHours { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [NotMapped] public decimal AvailableHours => Math.Max(0m, AccruedHours - UsedHours);
}

[Table("TimesheetApprovals", Schema = AccountingModule.SchemaName)]
public class TimesheetApproval
{
    [Key]
    public long TimesheetApprovalId { get; set; }

    [Required]
    [StringLength(60)]
    public string ExternalEmployeeRef { get; set; } = string.Empty;

    [Required]
    [StringLength(150)]
    public string EmployeeName { get; set; } = string.Empty;

    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }

    [Column(TypeName = "decimal(10,2)")] public decimal RegularHours { get; set; }
    [Column(TypeName = "decimal(10,2)")] public decimal OvertimeHours { get; set; }
    [Column(TypeName = "decimal(10,2)")] public decimal PtoHours { get; set; }
    [Column(TypeName = "decimal(18,2)")] public decimal ReportedTips { get; set; }

    public TimesheetApprovalStatus Status { get; set; } = TimesheetApprovalStatus.Pending;
    public int? ApprovedByUserId { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    [StringLength(300)] public string? Notes { get; set; }

    // Source tracking to clearly distinguish GFC App imports from manual entries
    [StringLength(30)] public string SourceType { get; set; } = "MANUAL"; // MANUAL, GFC_APP
    [StringLength(150)] public string? ExternalId { get; set; }
}

// ============================================================================
// #9 & #11 — Tax Summary & Playwright Prep DTOs
// ============================================================================

public class QuarterlyTaxSummary
{
    public int TaxYear { get; set; }
    public int Quarter { get; set; }
    public int RunCount { get; set; }
    public decimal GrossWages { get; set; }
    public decimal FederalWithholding941 { get; set; }
    public decimal SocialSecurity941 { get; set; }
    public decimal Medicare941 { get; set; }
    public decimal Total941Liability => FederalWithholding941 + SocialSecurity941 + Medicare941;
    public decimal Futa940Liability { get; set; }
    public decimal MaWithholdingM941 { get; set; }
    public decimal MaPfmlEmployee { get; set; }
    public decimal MaPfmlEmployer { get; set; }
    public decimal TotalMaPfml => MaPfmlEmployee + MaPfmlEmployer;
    public decimal MaDuaSuiLiability { get; set; }
}

public record PlaywrightTaxPrepDto(
    string Portal,
    string FormCode,
    int TaxYear,
    int Quarter,
    decimal TaxableWages,
    decimal TaxLiabilityAmount,
    DateTime GeneratedUtc,
    Dictionary<string, string> FormFields);

public record ContractorYtdSummary(
    int ContractorId,
    string Name,
    string? BusinessName,
    string? Email,
    string? EncryptedTin,
    decimal YtdPayments,
    bool Meets1099Threshold);
