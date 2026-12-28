using System.Text;
using System.Text.Json;
using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;

namespace GFC.Accounting.Services.Payroll;

public interface ITaxCenterService
{
    Task<QuarterlyTaxSummary> GetQuarterlySummaryAsync(int taxYear, int quarter);
    Task<List<TaxFilingStatus>> GetFilingStatusesAsync(int taxYear);
    Task<TaxFilingStatus> UpdateFilingStatusAsync(string portal, string formCode, int taxYear, int quarter, TaxFilingStatusState status, decimal liability, string? confirmation);
    Task<string> ExportPlaywrightPrepJsonAsync(string portal, string formCode, int taxYear, int quarter);
    Task<string> ExportEfw2Async(int taxYear, string employerEin, string employerName);
    Task<byte[]> Generate1099NecPdfAsync(int contractorId, int taxYear);
}

public class TaxCenterService : ITaxCenterService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly ISensitiveDataProtector _protector;

    public TaxCenterService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard,
        IAccountingAuditService auditService,
        ISensitiveDataProtector protector)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
        _auditService = auditService;
        _protector = protector;
    }

    public async Task<QuarterlyTaxSummary> GetQuarterlySummaryAsync(int taxYear, int quarter)
    {
        await _permissionGuard.EnsureAccessAsync("ViewTaxCenter");
        var startMonth = (quarter - 1) * 3 + 1;
        var start = new DateTime(taxYear, startMonth, 1);
        var end = start.AddMonths(3).AddDays(-1);

        await using var db = await _dbFactory.CreateDbContextAsync();
        var runs = await db.PayrollRuns.AsNoTracking()
            .Include(r => r.Lines)
            .Where(r => r.Status == PayrollRunStatus.Posted && r.PayDate >= start && r.PayDate <= end)
            .ToListAsync();

        var lines = runs.SelectMany(r => r.Lines).ToList();
        return new QuarterlyTaxSummary
        {
            TaxYear = taxYear,
            Quarter = quarter,
            RunCount = runs.Count,
            GrossWages = lines.Sum(l => l.GrossPay),
            FederalWithholding941 = lines.Sum(l => l.FederalWithholding),
            SocialSecurity941 = lines.Sum(l => l.SocialSecurityEmployee + l.SocialSecurityEmployer),
            Medicare941 = lines.Sum(l => l.MedicareEmployee + l.MedicareEmployer),
            Futa940Liability = lines.Sum(l => l.FutaEmployer),
            MaWithholdingM941 = lines.Sum(l => l.MaWithholding),
            MaPfmlEmployee = lines.Sum(l => l.MaPfmlEmployee),
            MaPfmlEmployer = lines.Sum(l => l.MaPfmlEmployer),
            MaDuaSuiLiability = lines.Sum(l => l.MaSuiEmployer)
        };
    }

    public async Task<List<TaxFilingStatus>> GetFilingStatusesAsync(int taxYear)
    {
        await _permissionGuard.EnsureAccessAsync("ViewTaxFilingStatuses");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TaxFilingStatuses.AsNoTracking()
            .Where(s => s.TaxYear == taxYear)
            .OrderBy(s => s.Quarter)
            .ThenBy(s => s.Portal)
            .ToListAsync();
    }

    public async Task<TaxFilingStatus> UpdateFilingStatusAsync(
        string portal,
        string formCode,
        int taxYear,
        int quarter,
        TaxFilingStatusState status,
        decimal liability,
        string? confirmation)
    {
        var user = await _permissionGuard.EnsureAccessAsync("UpdateTaxFilingStatus");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var existing = await db.TaxFilingStatuses
            .FirstOrDefaultAsync(s => s.Portal == portal && s.FormCode == formCode && s.TaxYear == taxYear && s.Quarter == quarter);

        if (existing == null)
        {
            existing = new TaxFilingStatus
            {
                Portal = portal,
                FormCode = formCode,
                TaxYear = taxYear,
                Quarter = quarter
            };
            db.TaxFilingStatuses.Add(existing);
        }

        existing.Status = status;
        existing.LiabilityAmount = liability;
        existing.ConfirmationNumber = confirmation;
        existing.UpdatedUtc = DateTime.UtcNow;
        existing.UpdatedByUserId = user.UserId;
        await db.SaveChangesAsync();

        await _auditService.LogAsync("UPDATE_TAX_FILING_STATUS", "TaxFilingStatus", existing.TaxFilingStatusId.ToString(),
            $"{portal} {formCode} Q{quarter} {taxYear} -> {status}");

        return existing;
    }

    public async Task<string> ExportPlaywrightPrepJsonAsync(string portal, string formCode, int taxYear, int quarter)
    {
        await _permissionGuard.EnsureAccessAsync("ExportPlaywrightPrep");
        var summary = await GetQuarterlySummaryAsync(taxYear, Math.Clamp(quarter, 1, 4));
        var liability = formCode switch
        {
            "941" => summary.Total941Liability,
            "940" => summary.Futa940Liability,
            "M-941" => summary.MaWithholdingM941,
            "PFML" => summary.TotalMaPfml,
            "SUI" => summary.MaDuaSuiLiability,
            _ => 0m
        };

        var dto = new PlaywrightTaxPrepDto(
            portal,
            formCode,
            taxYear,
            quarter,
            summary.GrossWages,
            liability,
            DateTime.UtcNow,
            new Dictionary<string, string>
            {
                ["GrossWages"] = summary.GrossWages.ToString("F2"),
                ["FederalWithholding"] = summary.FederalWithholding941.ToString("F2"),
                ["SocialSecurity"] = summary.SocialSecurity941.ToString("F2"),
                ["Medicare"] = summary.Medicare941.ToString("F2"),
                ["MaWithholding"] = summary.MaWithholdingM941.ToString("F2"),
                ["MaPfmlTotal"] = summary.TotalMaPfml.ToString("F2"),
                ["MaDuaSui"] = summary.MaDuaSuiLiability.ToString("F2")
            });

        return JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task<string> ExportEfw2Async(int taxYear, string employerEin, string employerName)
    {
        await _permissionGuard.EnsureAccessAsync("ExportEfw2");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var lines = await db.PayrollRunLines.AsNoTracking()
            .Include(l => l.PayrollRun)
            .Where(l => l.PayrollRun.Status == PayrollRunStatus.Posted && l.PayrollRun.PayDate.Year == taxYear)
            .ToListAsync();

        var byEmp = lines.GroupBy(l => l.EmployeeName).ToList();
        var sb = new StringBuilder();
        var ein = new string(employerEin.Where(char.IsDigit).ToArray()).PadLeft(9, '0')[..9];
        var empName = employerName.ToUpperInvariant().PadRight(57)[..57];

        // Simplified SSA EFW2 512-byte record layout (RA, RE, RW, RT, RF)
        sb.AppendLine($"RA{ein}{new string(' ', 20)}{empName}".PadRight(512));
        sb.AppendLine($"RE{taxYear}{ein}{empName}".PadRight(512));
        foreach (var g in byEmp)
        {
            var wagesCents = (long)Math.Round(g.Sum(x => x.GrossPay) * 100m);
            var fitCents = (long)Math.Round(g.Sum(x => x.FederalWithholding) * 100m);
            var ssCents = (long)Math.Round(g.Sum(x => x.SocialSecurityEmployee) * 100m);
            var medCents = (long)Math.Round(g.Sum(x => x.MedicareEmployee) * 100m);
            var name = g.Key.ToUpperInvariant().PadRight(40)[..40];
            sb.AppendLine($"RW000000000{name}{wagesCents:D11}{fitCents:D11}{ssCents:D11}{medCents:D11}".PadRight(512));
        }
        sb.AppendLine($"RT{byEmp.Count:D7}".PadRight(512));
        sb.AppendLine($"RF{byEmp.Count:D9}".PadRight(512));
        return sb.ToString();
    }

    public async Task<byte[]> Generate1099NecPdfAsync(int contractorId, int taxYear)
    {
        await _permissionGuard.EnsureAccessAsync("Generate1099NecPdf");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var contractor = await db.Contractors.AsNoTracking()
            .Include(c => c.Payments)
            .FirstOrDefaultAsync(c => c.ContractorId == contractorId)
            ?? throw new InvalidOperationException("Contractor not found.");

        var ytd = contractor.Payments.Where(p => p.PaymentDate.Year == taxYear).Sum(p => p.Amount);
        var maskedTin = "****";
        if (!string.IsNullOrEmpty(contractor.EncryptedTin))
        {
            try { maskedTin = _protector.MaskLast4(_protector.Unprotect(contractor.EncryptedTin)); } catch { }
        }

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(40);
                page.Content().Column(col =>
                {
                    col.Item().Text($"FORM 1099-NEC — Nonemployee Compensation ({taxYear})").FontSize(16).Bold();
                    col.Item().PaddingTop(10).Text("Payer: Gloucester Fraternity Club, Gloucester, MA").Bold();
                    col.Item().PaddingTop(12).Text($"Recipient: {contractor.Name}");
                    if (!string.IsNullOrWhiteSpace(contractor.BusinessName))
                        col.Item().Text($"Business: {contractor.BusinessName}");
                    col.Item().Text($"Recipient TIN: {maskedTin}");
                    col.Item().PaddingTop(16).Background("#f4f5f8").Padding(14)
                        .Text($"Box 1 — Nonemployee Compensation: {ytd:C}").FontSize(14).Bold();
                });
            });
        });

        return doc.GeneratePdf();
    }
}
