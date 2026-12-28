using GFC.Accounting.Data;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Payroll;
using GFC.Accounting.Services.Reports;
using GFC.Accounting.Services.Security;
using GFC.Accounting.Services.Subledgers;
using GFC.Accounting.Services.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using QuestPDF.Infrastructure;

namespace GFC.Accounting;

/// <summary>
/// Marker type and DI registration entry point for the GFC.Accounting Razor Class Library.
/// </summary>
public static class AccountingModule
{
    public const string RoutePrefix = "/accounting";
    public const string PermissionPageName = "Accounting & Payroll";
    public const string PermissionCategory = "FINANCE";
    public const string SchemaName = "accounting";

    /// <summary>
    /// Registers GFC.Accounting DbContext, security/encryption, audit logging, and Phase A services.
    /// Reuses the host's SQL Server connection string while isolating all tables under the <c>accounting</c> schema.
    /// </summary>
    public static IServiceCollection AddGfcAccounting(
        this IServiceCollection services,
        string connectionString,
        IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required for GFC.Accounting.", nameof(connectionString));

        // QuestPDF Community license (free for organizations under $1M gross annual revenue).
        QuestPDF.Settings.License = LicenseType.Community;

        services.Configure<AccountingSecurityOptions>(
            configuration.GetSection(AccountingSecurityOptions.SectionName));

        services.AddDbContextFactory<AccountingDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SchemaName)));

        services.AddScoped<IAccountingPermissionGuard, AccountingPermissionGuard>();
        services.AddSingleton<ISensitiveDataProtector, AesGcmSensitiveDataProtector>();
        services.AddScoped<IAccountingAuditService, AccountingAuditService>();
        services.AddScoped<IAccountingService, AccountingService>();
        services.AddScoped<IBankAndReconcileService, BankAndReconcileService>();
        services.AddScoped<IVendorApService, VendorApService>();
        services.AddScoped<ICustomerArService, CustomerArService>();
        services.AddScoped<IFinancialReportService, FinancialReportService>();
        services.AddScoped<IEmployeePayrollDataProvider, DefaultEmployeePayrollDataProvider>();
        services.AddScoped<IPayrollService, PayrollService>();
        services.AddScoped<ITaxCenterService, TaxCenterService>();
        services.AddScoped<IContractorService, ContractorService>();
        services.AddScoped<IHoursImportSource, NullHoursImportSource>();
        services.AddScoped<ITimeAndPtoService, TimeAndPtoService>();
        services.AddScoped<AccountingUiState>();

        return services;
    }
}
