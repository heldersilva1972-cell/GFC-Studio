using System.Text;
using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GFC.Accounting.Services.Payroll;

/// <summary>
/// Option A read-only adapter pulling employee/hours/tips from existing club tables
/// (with runtime overrides in the Run Payroll grid). No #4 tables are required.
/// </summary>
public interface IEmployeePayrollDataProvider
{
    Task<List<PayrollRunLine>> GetDraftLinesForPeriodAsync(DateTime periodStart, DateTime periodEnd);
}

public class DefaultEmployeePayrollDataProvider : IEmployeePayrollDataProvider
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;

    public DefaultEmployeePayrollDataProvider(IDbContextFactory<AccountingDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<PayrollRunLine>> GetDraftLinesForPeriodAsync(DateTime periodStart, DateTime periodEnd)
    {
        // Pulls any approved timesheets for the selected period automatically
        await using var db = await _dbFactory.CreateDbContextAsync();
        var approved = await db.TimesheetApprovals.AsNoTracking()
            .Where(t => t.Status == TimesheetApprovalStatus.Approved
                        && t.PeriodStart >= periodStart.Date
                        && t.PeriodEnd <= periodEnd.Date)
            .ToListAsync();

        return approved.Select(t => new PayrollRunLine
        {
            ExternalEmployeeRef = t.ExternalEmployeeRef,
            EmployeeName = t.EmployeeName,
            RegularHours = t.RegularHours + t.PtoHours,
            OvertimeHours = t.OvertimeHours,
            HourlyRate = 20.00m,
            Tips = t.ReportedTips
        }).ToList();
    }
}

public interface IPayrollService
{
    Task<List<TaxRate>> GetTaxRatesAsync(DateTime? effectiveDate = null);
    Task<TaxRate> SaveTaxRateAsync(TaxRate rate);
    Task<List<PayrollRun>> GetPayrollRunsAsync();
    Task RecalculateLineAsync(PayrollRunLine line, DateTime payDate);
    Task<PayrollRun> CreateAndPostPayrollRunAsync(PayrollRun run);
    Task<byte[]> GeneratePayStubPdfAsync(long payrollRunLineId);
    string GenerateNachaBatchFile(PayrollRun run, string companyName, string companyId, string originRouting, string originBankName);
}

public class PayrollService : IPayrollService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly IAccountingService _accountingService;

    public PayrollService(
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

    public async Task<List<TaxRate>> GetTaxRatesAsync(DateTime? effectiveDate = null)
    {
        await _permissionGuard.EnsureAccessAsync("ViewTaxRates");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.TaxRates.AsNoTracking().Where(r => r.IsActive);
        if (effectiveDate.HasValue)
        {
            var d = effectiveDate.Value.Date;
            query = query.Where(r => r.EffectiveFrom <= d && (r.EffectiveTo == null || r.EffectiveTo >= d));
        }

        return await query.OrderBy(r => r.Jurisdiction).ThenBy(r => r.TaxCode).ToListAsync();
    }

    public async Task<TaxRate> SaveTaxRateAsync(TaxRate rate)
    {
        await _permissionGuard.EnsureAccessAsync("SaveTaxRate");
        await using var db = await _dbFactory.CreateDbContextAsync();

        if (rate.TaxRateId == 0) db.TaxRates.Add(rate);
        else db.TaxRates.Update(rate);

        await db.SaveChangesAsync();
        await _auditService.LogAsync("SAVE_TAX_RATE", "TaxRate", rate.TaxRateId.ToString(), $"{rate.TaxCode} = {rate.Rate:P4}");
        return rate;
    }

    public async Task<List<PayrollRun>> GetPayrollRunsAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewPayrollRuns");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.PayrollRuns.AsNoTracking()
            .Include(r => r.Lines)
            .OrderByDescending(r => r.PayDate)
            .Take(50)
            .ToListAsync();
    }

    public async Task RecalculateLineAsync(PayrollRunLine line, DateTime payDate)
    {
        var rates = (await GetTaxRatesAsync(payDate))
            .GroupBy(r => r.TaxCode)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.EffectiveFrom).First().Rate);

        decimal GetRate(string code, decimal fallback) => rates.TryGetValue(code, out var r) ? r : fallback;

        var gross = Math.Round((line.RegularHours * line.HourlyRate) + (line.OvertimeHours * line.HourlyRate * 1.5m) + line.Tips, 2);
        line.GrossPay = gross;

        line.FederalWithholding = Math.Round(gross * line.FederalWithholdingOverridePercent, 2);
        line.SocialSecurityEmployee = Math.Round(gross * GetRate("FICA_SS_EE", 0.062m), 2);
        line.MedicareEmployee = Math.Round(gross * GetRate("FICA_MED_EE", 0.0145m), 2);
        line.MaWithholding = Math.Round(gross * GetRate("MA_INCOME", 0.05m), 2);
        line.MaPfmlEmployee = Math.Round(gross * GetRate("MA_PFML_EE", 0.0046m), 2);

        var totalEmployeeTaxes = line.FederalWithholding + line.SocialSecurityEmployee + line.MedicareEmployee + line.MaWithholding + line.MaPfmlEmployee;
        line.NetPay = Math.Max(0m, gross - totalEmployeeTaxes);

        line.SocialSecurityEmployer = Math.Round(gross * GetRate("FICA_SS_ER", 0.062m), 2);
        line.MedicareEmployer = Math.Round(gross * GetRate("FICA_MED_ER", 0.0145m), 2);
        line.FutaEmployer = Math.Round(gross * GetRate("FUTA", 0.006m), 2);
        line.MaPfmlEmployer = Math.Round(gross * GetRate("MA_PFML_ER", 0.0042m), 2);
        line.MaSuiEmployer = Math.Round(gross * GetRate("MA_SUI", 0.0242m), 2);
    }

    public async Task<PayrollRun> CreateAndPostPayrollRunAsync(PayrollRun run)
    {
        var user = await _permissionGuard.EnsureAccessAsync("RunPayroll");
        if (run.Lines.Count == 0)
            throw new InvalidOperationException("Add at least one employee line before posting payroll.");

        foreach (var line in run.Lines)
            await RecalculateLineAsync(line, run.PayDate);

        run.TotalGross = run.Lines.Sum(l => l.GrossPay);
        run.TotalFederalWithholding = run.Lines.Sum(l => l.FederalWithholding);
        run.TotalFicaEmployee = run.Lines.Sum(l => l.SocialSecurityEmployee + l.MedicareEmployee);
        run.TotalMaWithholding = run.Lines.Sum(l => l.MaWithholding);
        run.TotalPfmlEmployee = run.Lines.Sum(l => l.MaPfmlEmployee);
        run.TotalNetPay = run.Lines.Sum(l => l.NetPay);
        var erFica = run.Lines.Sum(l => l.SocialSecurityEmployer + l.MedicareEmployer);
        var erFuta = run.Lines.Sum(l => l.FutaEmployer);
        var erPfml = run.Lines.Sum(l => l.MaPfmlEmployer);
        var erSui = run.Lines.Sum(l => l.MaSuiEmployer);
        run.TotalEmployerTaxes = erFica + erFuta + erPfml + erSui;

        await using var db = await _dbFactory.CreateDbContextAsync();
        var accts = await db.Accounts.AsNoTracking().ToDictionaryAsync(a => a.AccountNumber, a => a.AccountId);

        int Acct(string num) => accts.TryGetValue(num, out var id)
            ? id
            : throw new InvalidOperationException($"Required system account '{num}' not found in Chart of Accounts.");

        var nextSeq = await db.PayrollRuns.CountAsync() + 1;
        run.RunNumber = $"PR-{run.PayDate:yyyyMM}-{nextSeq:D3}";
        run.CreatedByUserId = user.UserId;
        run.CreatedUtc = DateTime.UtcNow;

        var jeLines = new List<JournalEntryLine>
        {
            new() { AccountId = Acct("5000"), Debit = run.TotalGross, LineDescription = "Gross wages" },
            new() { AccountId = Acct("5010"), Debit = run.TotalEmployerTaxes, LineDescription = "Employer payroll taxes" },
            new() { AccountId = Acct("1010"), Credit = run.TotalNetPay, LineDescription = "Net payroll disbursement" },
            new() { AccountId = Acct("2100"), Credit = run.TotalFederalWithholding + run.TotalFicaEmployee + erFica, LineDescription = "Federal 941 liability" },
            new() { AccountId = Acct("2110"), Credit = run.TotalMaWithholding, LineDescription = "MA M-941 withholding" },
            new() { AccountId = Acct("2120"), Credit = run.TotalPfmlEmployee + erPfml, LineDescription = "MA PFML liability" },
            new() { AccountId = Acct("2130"), Credit = erSui, LineDescription = "MA DUA SUI liability" },
            new() { AccountId = Acct("2140"), Credit = erFuta, LineDescription = "FUTA 940 liability" }
        };

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = run.PayDate,
            Memo = $"Payroll Run {run.RunNumber} ({run.PeriodStart:MMM d} – {run.PeriodEnd:MMM d, yyyy})",
            SourceType = "Payroll",
            SourceReference = run.RunNumber,
            Lines = jeLines.Where(l => l.Debit > 0 || l.Credit > 0).ToList()
        });

        run.JournalEntryId = je.JournalEntryId;
        run.Status = PayrollRunStatus.Posted;
        db.PayrollRuns.Add(run);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("POST_PAYROLL_RUN", "PayrollRun", run.PayrollRunId.ToString(),
            $"{run.RunNumber}: Gross {run.TotalGross:C}, Net {run.TotalNetPay:C}, ER Tax {run.TotalEmployerTaxes:C}");

        return run;
    }

    public async Task<byte[]> GeneratePayStubPdfAsync(long payrollRunLineId)
    {
        await _permissionGuard.EnsureAccessAsync("GeneratePayStubPdf");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var line = await db.PayrollRunLines.AsNoTracking()
            .Include(l => l.PayrollRun)
            .FirstOrDefaultAsync(l => l.PayrollRunLineId == payrollRunLineId)
            ?? throw new InvalidOperationException("Payroll line not found.");

        var run = line.PayrollRun;
        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(40);
                page.DefaultTextStyle(x => x.FontSize(10));

                page.Header().Row(row =>
                {
                    row.RelativeItem().Column(c =>
                    {
                        c.Item().Text("Gloucester Fraternity Club").FontSize(16).Bold();
                        c.Item().Text("Earnings Statement (Pay Stub)").FontSize(11).FontColor("#2ca01c").Bold();
                    });
                    row.ConstantItem(200).AlignRight().Column(c =>
                    {
                        c.Item().Text($"Run: {run.RunNumber}").Bold();
                        c.Item().Text($"Period: {run.PeriodStart:MMM d} – {run.PeriodEnd:MMM d, yyyy}");
                        c.Item().Text($"Pay Date: {run.PayDate:MMM d, yyyy}");
                    });
                });

                page.Content().PaddingVertical(20).Column(col =>
                {
                    col.Item().PaddingBottom(12).Text($"Employee: {line.EmployeeName}").FontSize(12).Bold();
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(c => { c.RelativeColumn(3); c.RelativeColumn(1); c.RelativeColumn(1); c.RelativeColumn(1.5f); });
                        t.Header(h =>
                        {
                            h.Cell().Background("#f4f5f8").Padding(6).Text("Description").Bold();
                            h.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Hours").Bold();
                            h.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Rate").Bold();
                            h.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Amount").Bold();
                        });
                        t.Cell().Padding(6).Text("Regular Wages");
                        t.Cell().Padding(6).AlignRight().Text($"{line.RegularHours:0.00}");
                        t.Cell().Padding(6).AlignRight().Text(line.HourlyRate.ToString("C"));
                        t.Cell().Padding(6).AlignRight().Text((line.RegularHours * line.HourlyRate).ToString("C"));

                        t.Cell().Padding(6).Text("Overtime Wages (1.5x)");
                        t.Cell().Padding(6).AlignRight().Text($"{line.OvertimeHours:0.00}");
                        t.Cell().Padding(6).AlignRight().Text((line.HourlyRate * 1.5m).ToString("C"));
                        t.Cell().Padding(6).AlignRight().Text((line.OvertimeHours * line.HourlyRate * 1.5m).ToString("C"));

                        t.Cell().Padding(6).Text("Reported Tips");
                        t.Cell().Padding(6).AlignRight().Text("—");
                        t.Cell().Padding(6).AlignRight().Text("—");
                        t.Cell().Padding(6).AlignRight().Text(line.Tips.ToString("C"));
                    });

                    col.Item().PaddingTop(14).Column(tx =>
                    {
                        tx.Item().Text("TAX WITHHOLDINGS").FontSize(9).Bold().FontColor(Colors.Grey.Darken1);
                        tx.Item().Text($"Federal Income Tax: {line.FederalWithholding:C}");
                        tx.Item().Text($"Social Security (6.2%): {line.SocialSecurityEmployee:C}");
                        tx.Item().Text($"Medicare (1.45%): {line.MedicareEmployee:C}");
                        tx.Item().Text($"MA State Income Tax (5%): {line.MaWithholding:C}");
                        tx.Item().Text($"MA PFML (Employee): {line.MaPfmlEmployee:C}");
                    });

                    col.Item().PaddingTop(16).Background("#edf7eb").Padding(12).Row(r =>
                    {
                        r.RelativeItem().Text($"Gross Pay: {line.GrossPay:C}").Bold();
                        r.RelativeItem().AlignRight().Text($"NET PAY: {line.NetPay:C}").FontSize(13).Bold().FontColor("#1f6f14");
                    });
                });
            });
        });

        return doc.GeneratePdf();
    }

    public string GenerateNachaBatchFile(
        PayrollRun run,
        string companyName,
        string companyId,
        string originRouting,
        string originBankName)
    {
        // Standard 94-character fixed-width NACHA ACH format
        var sb = new StringBuilder();
        var now = DateTime.Now;
        var origRtn = PadLeftDigits(originRouting, 9);
        var compId = PadRight(companyId, 10);
        var compName = PadRight(companyName.ToUpperInvariant(), 16);
        var bankName = PadRight(originBankName.ToUpperInvariant(), 23);

        // Record 1: File Header
        sb.AppendLine($"101 {origRtn}{compId}{now:yyMMdd}{now:HHmm}A094101{bankName}{PadRight(companyName.ToUpperInvariant(), 23)}{new string(' ', 8)}");

        // Record 5: Batch Header (PPD = Payroll)
        sb.AppendLine($"5220{compName}{new string(' ', 20)}{compId}PPDPAYROLL    {now:yyMMdd}{run.PayDate:yyMMdd}   1{origRtn[..8]}0000001");

        long hashTotal = 0;
        long totalCreditsCents = 0;
        var trace = 1;

        foreach (var line in run.Lines)
        {
            var eeRtn = PadLeftDigits(string.IsNullOrWhiteSpace(line.RoutingNumberOverride) ? "000000000" : line.RoutingNumberOverride, 9);
            var eeAcct = PadRight(string.IsNullOrWhiteSpace(line.AccountNumberOverride) ? "000000000" : line.AccountNumberOverride, 17);
            var cents = (long)Math.Round(line.NetPay * 100m);
            totalCreditsCents += cents;
            if (long.TryParse(eeRtn[..8], out var rtn8)) hashTotal += rtn8;

            var name = PadRight(line.EmployeeName.ToUpperInvariant(), 22);
            var empId = PadRight(line.ExternalEmployeeRef, 15);
            // Record 6: Entry Detail (22 = checking credit)
            sb.AppendLine($"622{eeRtn}{eeAcct}{cents:D10}{empId}{name}  0{origRtn[..8]}{trace:D7}");
            trace++;
        }

        var entryCount = run.Lines.Count;
        var entryHash = hashTotal % 10000000000L;

        // Record 8: Batch Control
        sb.AppendLine($"8220{entryCount:D6}{entryHash:D10}{0:D12}{totalCreditsCents:D12}{compId}{new string(' ', 19)}{new string(' ', 6)}{origRtn[..8]}0000001");

        // Record 9: File Control
        var blockCount = (int)Math.Ceiling((entryCount + 4) / 10.0);
        sb.AppendLine($"9000001{blockCount:D6}{entryCount:D8}{entryHash:D10}{0:D12}{totalCreditsCents:D12}{new string(' ', 39)}");

        return sb.ToString();
    }

    private static string PadRight(string s, int len) => (s ?? string.Empty).Length >= len ? s![..len] : (s ?? string.Empty).PadRight(len);
    private static string PadLeftDigits(string s, int len)
    {
        var digits = new string((s ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length >= len ? digits[..len] : digits.PadLeft(len, '0');
    }
}
