using GFC.Accounting.Data;
using GFC.Accounting.Models;
using GFC.Accounting.Services.Ledger;
using GFC.Accounting.Services.Security;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GFC.Accounting.Services.Subledgers;

public interface ICustomerArService
{
    Task<List<Customer>> GetCustomersAsync();
    Task<Customer> SaveCustomerAsync(Customer customer);
    Task<List<Invoice>> GetInvoicesAsync(bool includePaid = true);
    Task<Invoice> CreateInvoiceAsync(Invoice invoice);
    Task RecordInvoicePaymentAsync(long invoiceId, decimal amount, DateTime paymentDate, int depositGlAccountId, string method, string? reference);
    Task<List<AgingBucketRow>> GetArAgingAsync(DateTime? asOfDate = null);
    Task<byte[]> GenerateInvoicePdfAsync(long invoiceId);
}

public class CustomerArService : ICustomerArService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;
    private readonly IAccountingAuditService _auditService;
    private readonly IAccountingService _accountingService;

    public CustomerArService(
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

    public async Task<List<Customer>> GetCustomersAsync()
    {
        await _permissionGuard.EnsureAccessAsync("ViewCustomers");
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.Customers.AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    public async Task<Customer> SaveCustomerAsync(Customer customer)
    {
        await _permissionGuard.EnsureAccessAsync("SaveCustomer");
        if (string.IsNullOrWhiteSpace(customer.Name))
            throw new InvalidOperationException("Customer name is required.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        if (customer.CustomerId == 0)
        {
            customer.Name = customer.Name.Trim();
            customer.CreatedUtc = DateTime.UtcNow;
            db.Customers.Add(customer);
        }
        else
        {
            var existing = await db.Customers.FindAsync(customer.CustomerId)
                           ?? throw new InvalidOperationException("Customer not found.");
            existing.Name = customer.Name.Trim();
            existing.Email = customer.Email;
            existing.Phone = customer.Phone;
            existing.BillingAddress = customer.BillingAddress;
            existing.IsActive = customer.IsActive;
        }

        await db.SaveChangesAsync();
        await _auditService.LogAsync("SAVE_CUSTOMER", "Customer", customer.CustomerId.ToString(), customer.Name);
        return customer;
    }

    public async Task<List<Invoice>> GetInvoicesAsync(bool includePaid = true)
    {
        await _permissionGuard.EnsureAccessAsync("ViewInvoices");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var query = db.Invoices.AsNoTracking()
            .Include(i => i.Customer)
            .Include(i => i.LineItems).ThenInclude(l => l.RevenueAccount)
            .Include(i => i.Payments)
            .AsQueryable();

        if (!includePaid)
            query = query.Where(i => i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.PartiallyPaid);

        return await query.OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.InvoiceId).ToListAsync();
    }

    public async Task<Invoice> CreateInvoiceAsync(Invoice invoice)
    {
        await _permissionGuard.EnsureAccessAsync("CreateInvoice");
        if (invoice.LineItems == null || invoice.LineItems.Count == 0)
            throw new InvalidOperationException("Invoice requires at least one line item.");

        foreach (var line in invoice.LineItems)
            line.LineTotal = Math.Round(line.Quantity * line.UnitPrice, 2);

        invoice.TotalAmount = invoice.LineItems.Sum(l => l.LineTotal);
        if (invoice.TotalAmount <= 0)
            throw new InvalidOperationException("Invoice total must be greater than zero.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var arAccount = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountNumber == "1200")
            ?? throw new InvalidOperationException("Accounts Receivable (1200) system account not found.");

        var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.CustomerId == invoice.CustomerId)
                       ?? throw new InvalidOperationException("Customer not found.");

        var nextSeq = await db.Invoices.CountAsync() + 1001;
        invoice.InvoiceNumber = string.IsNullOrWhiteSpace(invoice.InvoiceNumber)
            ? $"INV-{DateTime.Today:yyyy}-{nextSeq}"
            : invoice.InvoiceNumber.Trim();

        var jeLines = new List<JournalEntryLine>
        {
            new() { AccountId = arAccount.AccountId, Debit = invoice.TotalAmount, LineDescription = $"Invoice {invoice.InvoiceNumber}", NameReference = customer.Name }
        };
        foreach (var line in invoice.LineItems)
        {
            jeLines.Add(new JournalEntryLine
            {
                AccountId = line.RevenueAccountId,
                Credit = line.LineTotal,
                LineDescription = line.Description,
                NameReference = customer.Name
            });
        }

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = invoice.InvoiceDate,
            Memo = $"Invoice {invoice.InvoiceNumber} — {customer.Name}",
            SourceType = "Invoice",
            SourceReference = invoice.InvoiceNumber,
            Lines = jeLines
        });

        invoice.JournalEntryId = je.JournalEntryId;
        invoice.PaidAmount = 0m;
        invoice.Status = InvoiceStatus.Open;
        invoice.CreatedUtc = DateTime.UtcNow;

        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        await _auditService.LogAsync("CREATE_INVOICE", "Invoice", invoice.InvoiceId.ToString(),
            $"{invoice.InvoiceNumber} for {customer.Name} ({invoice.TotalAmount:C})");

        return invoice;
    }

    public async Task RecordInvoicePaymentAsync(
        long invoiceId,
        decimal amount,
        DateTime paymentDate,
        int depositGlAccountId,
        string method,
        string? reference)
    {
        var user = await _permissionGuard.EnsureAccessAsync("ReceiveInvoicePayment");
        if (amount <= 0)
            throw new InvalidOperationException("Payment amount must be greater than zero.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var invoice = await db.Invoices.Include(i => i.Customer).FirstOrDefaultAsync(i => i.InvoiceId == invoiceId)
                      ?? throw new InvalidOperationException("Invoice not found.");

        if (amount > invoice.BalanceDue)
            throw new InvalidOperationException($"Payment ({amount:C}) exceeds remaining balance ({invoice.BalanceDue:C}).");

        var arAccount = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.AccountNumber == "1200")
            ?? throw new InvalidOperationException("Accounts Receivable (1200) system account not found.");

        var je = await _accountingService.CreateAndPostJournalEntryAsync(new JournalEntry
        {
            EntryDate = paymentDate,
            Memo = $"Invoice Payment — {invoice.Customer.Name} #{invoice.InvoiceNumber}",
            SourceType = "InvoicePayment",
            SourceReference = reference,
            Lines = new List<JournalEntryLine>
            {
                new() { AccountId = depositGlAccountId, Debit = amount, NameReference = invoice.Customer.Name },
                new() { AccountId = arAccount.AccountId, Credit = amount, NameReference = invoice.Customer.Name }
            }
        });

        invoice.Payments.Add(new InvoicePayment
        {
            PaymentDate = paymentDate.Date,
            Amount = amount,
            PaymentMethod = string.IsNullOrWhiteSpace(method) ? "Check" : method.Trim(),
            ReferenceNumber = reference,
            DepositGlAccountId = depositGlAccountId,
            JournalEntryId = je.JournalEntryId,
            CreatedByUserId = user.UserId,
            CreatedUtc = DateTime.UtcNow
        });

        invoice.PaidAmount += amount;
        invoice.Status = invoice.PaidAmount >= invoice.TotalAmount ? InvoiceStatus.Paid : InvoiceStatus.PartiallyPaid;
        await db.SaveChangesAsync();

        await _auditService.LogAsync("RECEIVE_PAYMENT", "Invoice", invoice.InvoiceId.ToString(),
            $"Received {amount:C} on {invoice.InvoiceNumber} ({method} {reference})");
    }

    public async Task<List<AgingBucketRow>> GetArAgingAsync(DateTime? asOfDate = null)
    {
        await _permissionGuard.EnsureAccessAsync("ViewArAging");
        var refDate = (asOfDate ?? DateTime.Today).Date;
        await using var db = await _dbFactory.CreateDbContextAsync();

        var openInvoices = await db.Invoices.AsNoTracking()
            .Include(i => i.Customer)
            .Where(i => i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.PartiallyPaid)
            .ToListAsync();

        return openInvoices
            .GroupBy(i => i.Customer.Name)
            .Select(g =>
            {
                decimal current = 0, d1 = 0, d31 = 0, d61 = 0, d90 = 0;
                foreach (var inv in g)
                {
                    var due = inv.BalanceDue;
                    var daysPast = (refDate - inv.DueDate.Date).Days;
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

    public async Task<byte[]> GenerateInvoicePdfAsync(long invoiceId)
    {
        await _permissionGuard.EnsureAccessAsync("GenerateInvoicePdf");
        await using var db = await _dbFactory.CreateDbContextAsync();

        var invoice = await db.Invoices.AsNoTracking()
            .Include(i => i.Customer)
            .Include(i => i.LineItems)
            .FirstOrDefaultAsync(i => i.InvoiceId == invoiceId)
            ?? throw new InvalidOperationException("Invoice not found.");

        // Generates PDF strictly in memory (never written unencrypted to disk)
        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(40);
                page.DefaultTextStyle(x => x.FontSize(10).FontColor(Colors.Grey.Darken3));

                page.Header().Row(row =>
                {
                    row.RelativeItem().Column(col =>
                    {
                        col.Item().Text("Gloucester Fraternity Club").FontSize(18).Bold().FontColor("#1f2429");
                        col.Item().Text("Gloucester, Massachusetts").FontSize(10).FontColor(Colors.Grey.Darken1);
                    });
                    row.ConstantItem(180).AlignRight().Column(col =>
                    {
                        col.Item().Text("INVOICE").FontSize(22).Bold().FontColor("#2ca01c");
                        col.Item().Text($"# {invoice.InvoiceNumber}").Bold();
                        col.Item().Text($"Date: {invoice.InvoiceDate:MMM d, yyyy}");
                        col.Item().Text($"Due: {invoice.DueDate:MMM d, yyyy}");
                    });
                });

                page.Content().PaddingVertical(20).Column(col =>
                {
                    col.Item().PaddingBottom(16).Column(billTo =>
                    {
                        billTo.Item().Text("BILL TO").FontSize(8).Bold().FontColor(Colors.Grey.Darken1);
                        billTo.Item().Text(invoice.Customer.Name).FontSize(12).Bold();
                        if (!string.IsNullOrWhiteSpace(invoice.Customer.BillingAddress))
                            billTo.Item().Text(invoice.Customer.BillingAddress);
                        if (!string.IsNullOrWhiteSpace(invoice.Customer.Email))
                            billTo.Item().Text(invoice.Customer.Email);
                    });

                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn(4);
                            columns.RelativeColumn(1);
                            columns.RelativeColumn(1.5f);
                            columns.RelativeColumn(1.5f);
                        });

                        table.Header(header =>
                        {
                            header.Cell().Background("#f4f5f8").Padding(6).Text("Description").Bold();
                            header.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Qty").Bold();
                            header.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Unit Price").Bold();
                            header.Cell().Background("#f4f5f8").Padding(6).AlignRight().Text("Total").Bold();
                        });

                        foreach (var item in invoice.LineItems)
                        {
                            table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(6).Text(item.Description);
                            table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(6).AlignRight().Text($"{item.Quantity:0.##}");
                            table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(6).AlignRight().Text(item.UnitPrice.ToString("C"));
                            table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(6).AlignRight().Text(item.LineTotal.ToString("C"));
                        }
                    });

                    col.Item().PaddingTop(16).AlignRight().Column(totals =>
                    {
                        totals.Item().Text($"Invoice Total: {invoice.TotalAmount:C}").FontSize(12).Bold();
                        totals.Item().Text($"Paid to Date: {invoice.PaidAmount:C}");
                        totals.Item().Text($"Balance Due: {invoice.BalanceDue:C}").FontSize(13).Bold().FontColor("#2ca01c");
                    });

                    if (!string.IsNullOrWhiteSpace(invoice.Memo))
                    {
                        col.Item().PaddingTop(20).Text($"Notes: {invoice.Memo}").Italic().FontColor(Colors.Grey.Darken1);
                    }
                });

                page.Footer().AlignCenter().Text("Thank you for supporting the Gloucester Fraternity Club.").FontSize(9).FontColor(Colors.Grey.Darken1);
            });
        });

        return document.GeneratePdf();
    }
}
