using GFC.Accounting.Models;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Data;

/// <summary>
/// EF Core DbContext isolated to the <c>accounting</c> schema inside the existing club SQL Server 2025 Express database.
/// </summary>
public class AccountingDbContext : DbContext
{
    public AccountingDbContext(DbContextOptions<AccountingDbContext> options) : base(options)
    {
    }

    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<JournalEntryLine> JournalEntryLines => Set<JournalEntryLine>();
    public DbSet<AccountingPeriod> AccountingPeriods => Set<AccountingPeriod>();
    public DbSet<AccountingAuditLog> AuditLogs => Set<AccountingAuditLog>();

    // Phase B — Banking & Reconciliation
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<BankReconciliation> BankReconciliations => Set<BankReconciliation>();
    public DbSet<BankReconciliationItem> BankReconciliationItems => Set<BankReconciliationItem>();

    // Phase B — Vendors & A/P
    public DbSet<Vendor> Vendors => Set<Vendor>();
    public DbSet<Bill> Bills => Set<Bill>();
    public DbSet<BillPayment> BillPayments => Set<BillPayment>();

    // Phase B — Customers & A/R
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();
    public DbSet<InvoicePayment> InvoicePayments => Set<InvoicePayment>();

    // Phase C — Payroll, Tax Rates, Filing Statuses, 1099 Contractors & Time/PTO
    public DbSet<TaxRate> TaxRates => Set<TaxRate>();
    public DbSet<PayrollRun> PayrollRuns => Set<PayrollRun>();
    public DbSet<PayrollRunLine> PayrollRunLines => Set<PayrollRunLine>();
    public DbSet<TaxFilingStatus> TaxFilingStatuses => Set<TaxFilingStatus>();
    public DbSet<Contractor> Contractors => Set<Contractor>();
    public DbSet<ContractorPayment> ContractorPayments => Set<ContractorPayment>();
    public DbSet<PtoPolicy> PtoPolicies => Set<PtoPolicy>();
    public DbSet<PtoBalance> PtoBalances => Set<PtoBalance>();
    public DbSet<TimesheetApproval> TimesheetApprovals => Set<TimesheetApproval>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema(AccountingModule.SchemaName);

        modelBuilder.Entity<Account>(entity =>
        {
            entity.ToTable("Accounts", AccountingModule.SchemaName);
            entity.HasIndex(e => e.AccountNumber).IsUnique();
            entity.HasOne(e => e.ParentAccount)
                .WithMany()
                .HasForeignKey(e => e.ParentAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<JournalEntry>(entity =>
        {
            entity.ToTable("JournalEntries", AccountingModule.SchemaName);
            entity.HasIndex(e => e.EntryNumber).IsUnique();
            entity.HasIndex(e => e.EntryDate);
            entity.HasMany(e => e.Lines)
                .WithOne(l => l.JournalEntry)
                .HasForeignKey(l => l.JournalEntryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JournalEntryLine>(entity =>
        {
            entity.ToTable("JournalEntryLines", AccountingModule.SchemaName);
            entity.Property(e => e.Debit).HasPrecision(18, 2);
            entity.Property(e => e.Credit).HasPrecision(18, 2);
            entity.HasOne(e => e.Account)
                .WithMany(a => a.JournalLines)
                .HasForeignKey(e => e.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AccountingPeriod>(entity =>
        {
            entity.ToTable("AccountingPeriods", AccountingModule.SchemaName);
            entity.HasIndex(e => new { e.Year, e.Month }).IsUnique();
        });

        modelBuilder.Entity<AccountingAuditLog>(entity =>
        {
            entity.ToTable("AccountingAuditLog", AccountingModule.SchemaName);
            entity.HasIndex(e => e.TimestampUtc);
            entity.HasIndex(e => new { e.EntityType, e.EntityId });
        });

        modelBuilder.Entity<BankTransaction>(entity =>
        {
            entity.ToTable("BankTransactions", AccountingModule.SchemaName);
            entity.HasIndex(e => e.TransactionDate);
            entity.HasIndex(e => e.ImportHash);
            entity.HasOne(e => e.BankAccount)
                .WithMany()
                .HasForeignKey(e => e.BankAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CategorizedAccount)
                .WithMany()
                .HasForeignKey(e => e.CategorizedAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BankAccount>(entity =>
        {
            entity.ToTable("BankAccounts", AccountingModule.SchemaName);
            entity.HasOne(e => e.GlAccount)
                .WithMany()
                .HasForeignKey(e => e.GlAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BankReconciliation>(entity =>
        {
            entity.ToTable("BankReconciliations", AccountingModule.SchemaName);
            entity.HasMany(e => e.Items)
                .WithOne(i => i.Reconciliation)
                .HasForeignKey(i => i.BankReconciliationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Bill>(entity =>
        {
            entity.ToTable("Bills", AccountingModule.SchemaName);
            entity.HasOne(e => e.Vendor)
                .WithMany()
                .HasForeignKey(e => e.VendorId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ExpenseAccount)
                .WithMany()
                .HasForeignKey(e => e.ExpenseAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasMany(e => e.Payments)
                .WithOne(p => p.Bill)
                .HasForeignKey(p => p.BillId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Invoice>(entity =>
        {
            entity.ToTable("Invoices", AccountingModule.SchemaName);
            entity.HasIndex(e => e.InvoiceNumber).IsUnique();
            entity.HasOne(e => e.Customer)
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasMany(e => e.LineItems)
                .WithOne(l => l.Invoice)
                .HasForeignKey(l => l.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Payments)
                .WithOne(p => p.Invoice)
                .HasForeignKey(p => p.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InvoiceLineItem>(entity =>
        {
            entity.ToTable("InvoiceLineItems", AccountingModule.SchemaName);
            entity.HasOne(e => e.RevenueAccount)
                .WithMany()
                .HasForeignKey(e => e.RevenueAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PayrollRun>(entity =>
        {
            entity.ToTable("PayrollRuns", AccountingModule.SchemaName);
            entity.HasIndex(e => e.RunNumber).IsUnique();
            entity.HasMany(e => e.Lines)
                .WithOne(l => l.PayrollRun)
                .HasForeignKey(l => l.PayrollRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Contractor>(entity =>
        {
            entity.ToTable("Contractors", AccountingModule.SchemaName);
            entity.HasMany(e => e.Payments)
                .WithOne(p => p.Contractor)
                .HasForeignKey(p => p.ContractorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TaxFilingStatus>(entity =>
        {
            entity.ToTable("TaxFilingStatuses", AccountingModule.SchemaName);
            entity.HasIndex(e => new { e.Portal, e.FormCode, e.TaxYear, e.Quarter }).IsUnique();
        });
    }
}
