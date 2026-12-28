-- ============================================================================
-- GFC.Accounting — Phase B Migration (Idempotent)
-- Bank Transactions, Monthly Reconciliation, A/P, A/R
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'accounting')
BEGIN
    EXEC('CREATE SCHEMA accounting');
END
GO

-- 1. Bank Accounts
IF OBJECT_ID('accounting.BankAccounts', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.BankAccounts (
        BankAccountId         INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name                  NVARCHAR(120)     NOT NULL,
        InstitutionName       NVARCHAR(120)     NOT NULL DEFAULT '',
        AccountNumberLast4    NVARCHAR(20)      NOT NULL DEFAULT '',
        GlAccountId           INT               NOT NULL,
        LastReconciledBalance DECIMAL(18,2)     NOT NULL DEFAULT 0,
        LastReconciledDate    DATE              NULL,
        IsActive              BIT               NOT NULL DEFAULT 1,
        CONSTRAINT FK_BankAccounts_GlAccount FOREIGN KEY (GlAccountId) REFERENCES accounting.Accounts(AccountId)
    );
END
GO

-- Seed default Operating & Payroll bank accounts linked to 1000 & 1010
IF NOT EXISTS (SELECT 1 FROM accounting.BankAccounts)
   AND EXISTS (SELECT 1 FROM accounting.Accounts WHERE AccountNumber = '1000')
BEGIN
    DECLARE @OpId INT = (SELECT AccountId FROM accounting.Accounts WHERE AccountNumber = '1000');
    DECLARE @PayId INT = (SELECT AccountId FROM accounting.Accounts WHERE AccountNumber = '1010');
    INSERT INTO accounting.BankAccounts (Name, InstitutionName, AccountNumberLast4, GlAccountId, LastReconciledBalance, IsActive)
    VALUES ('Operating Checking', 'Primary Bank', '0000', @OpId, 0, 1);
    IF @PayId IS NOT NULL
        INSERT INTO accounting.BankAccounts (Name, InstitutionName, AccountNumberLast4, GlAccountId, LastReconciledBalance, IsActive)
        VALUES ('Payroll Checking', 'Primary Bank', '0000', @PayId, 0, 1);
END
GO

-- 2. Bank Transactions (CSV Import & Matching)
IF OBJECT_ID('accounting.BankTransactions', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.BankTransactions (
        BankTransactionId    BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        BankAccountId        INT                  NOT NULL,
        TransactionDate      DATE                 NOT NULL,
        Description          NVARCHAR(300)        NOT NULL,
        Amount               DECIMAL(18,2)        NOT NULL,
        Reference            NVARCHAR(100)        NULL,
        ImportHash           NVARCHAR(128)        NULL,
        MatchStatus          INT                  NOT NULL DEFAULT 0, -- 0=Unmatched,1=Matched,2=Categorized,3=Excluded
        CategorizedAccountId INT                  NULL,
        LinkedJournalEntryId BIGINT               NULL,
        IsCleared            BIT                  NOT NULL DEFAULT 0,
        IsReconciled         BIT                  NOT NULL DEFAULT 0,
        ImportedUtc          DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_BankTx_BankAccount FOREIGN KEY (BankAccountId) REFERENCES accounting.BankAccounts(BankAccountId),
        CONSTRAINT FK_BankTx_Account FOREIGN KEY (CategorizedAccountId) REFERENCES accounting.Accounts(AccountId)
    );
    CREATE INDEX IX_BankTx_Date ON accounting.BankTransactions(TransactionDate);
    CREATE INDEX IX_BankTx_ImportHash ON accounting.BankTransactions(ImportHash);
END
GO

-- 3. Bank Reconciliations
IF OBJECT_ID('accounting.BankReconciliations', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.BankReconciliations (
        BankReconciliationId   BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        BankAccountId          INT                  NOT NULL,
        StatementEndDate       DATE                 NOT NULL,
        BeginningBalance       DECIMAL(18,2)        NOT NULL,
        StatementEndingBalance DECIMAL(18,2)        NOT NULL,
        ClearedBalance         DECIMAL(18,2)        NOT NULL,
        Difference             DECIMAL(18,2)        NOT NULL,
        IsFinalized            BIT                  NOT NULL DEFAULT 0,
        FinalizedByUserId      INT                  NOT NULL,
        FinalizedUtc           DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        PeriodId               INT                  NOT NULL,
        CONSTRAINT FK_BankRec_BankAccount FOREIGN KEY (BankAccountId) REFERENCES accounting.BankAccounts(BankAccountId)
    );
END
GO

IF OBJECT_ID('accounting.BankReconciliationItems', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.BankReconciliationItems (
        BankReconciliationItemId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        BankReconciliationId     BIGINT               NOT NULL,
        BankTransactionId        BIGINT               NOT NULL,
        Amount                   DECIMAL(18,2)        NOT NULL,
        CONSTRAINT FK_BankRecItems_Rec FOREIGN KEY (BankReconciliationId) REFERENCES accounting.BankReconciliations(BankReconciliationId) ON DELETE CASCADE,
        CONSTRAINT FK_BankRecItems_Tx FOREIGN KEY (BankTransactionId) REFERENCES accounting.BankTransactions(BankTransactionId)
    );
END
GO

-- 4. Vendors & Bills (A/P)
IF OBJECT_ID('accounting.Vendors', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Vendors (
        VendorId                INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name                    NVARCHAR(150)     NOT NULL,
        ContactName             NVARCHAR(150)     NULL,
        Email                   NVARCHAR(150)     NULL,
        Phone                   NVARCHAR(40)      NULL,
        Address                 NVARCHAR(300)     NULL,
        DefaultExpenseAccountId INT               NULL,
        Is1099Eligible          BIT               NOT NULL DEFAULT 0,
        IsActive                BIT               NOT NULL DEFAULT 1,
        CreatedUtc              DATETIME2         NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_Vendors_ExpenseAccount FOREIGN KEY (DefaultExpenseAccountId) REFERENCES accounting.Accounts(AccountId)
    );
END
GO

IF OBJECT_ID('accounting.Bills', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Bills (
        BillId           BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        VendorId         INT                  NOT NULL,
        BillNumber       NVARCHAR(60)         NOT NULL DEFAULT '',
        BillDate         DATE                 NOT NULL,
        DueDate          DATE                 NOT NULL,
        ExpenseAccountId INT                  NOT NULL,
        Memo             NVARCHAR(300)        NOT NULL DEFAULT '',
        TotalAmount      DECIMAL(18,2)        NOT NULL,
        PaidAmount       DECIMAL(18,2)        NOT NULL DEFAULT 0,
        Status           INT                  NOT NULL DEFAULT 0, -- 0=Open,1=Partial,2=Paid,3=Voided
        JournalEntryId   BIGINT               NULL,
        CreatedUtc       DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_Bills_Vendor FOREIGN KEY (VendorId) REFERENCES accounting.Vendors(VendorId),
        CONSTRAINT FK_Bills_ExpenseAccount FOREIGN KEY (ExpenseAccountId) REFERENCES accounting.Accounts(AccountId)
    );
END
GO

IF OBJECT_ID('accounting.BillPayments', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.BillPayments (
        BillPaymentId   BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        BillId          BIGINT               NOT NULL,
        PaymentDate     DATE                 NOT NULL,
        Amount          DECIMAL(18,2)        NOT NULL,
        PaymentMethod   NVARCHAR(40)         NOT NULL DEFAULT 'Check',
        ReferenceNumber NVARCHAR(60)         NULL,
        BankGlAccountId INT                  NOT NULL,
        JournalEntryId  BIGINT               NULL,
        CreatedByUserId INT                  NOT NULL,
        CreatedUtc      DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_BillPayments_Bill FOREIGN KEY (BillId) REFERENCES accounting.Bills(BillId) ON DELETE CASCADE
    );
END
GO

-- 5. Customers, Invoices, Line Items & Payments (A/R)
IF OBJECT_ID('accounting.Customers', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Customers (
        CustomerId     INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name           NVARCHAR(150)     NOT NULL,
        Email          NVARCHAR(150)     NULL,
        Phone          NVARCHAR(40)      NULL,
        BillingAddress NVARCHAR(300)     NULL,
        IsActive       BIT               NOT NULL DEFAULT 1,
        CreatedUtc     DATETIME2         NOT NULL DEFAULT SYSUTCDATETIME()
    );
END
GO

IF OBJECT_ID('accounting.Invoices', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Invoices (
        InvoiceId      BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CustomerId     INT                  NOT NULL,
        InvoiceNumber  NVARCHAR(40)         NOT NULL,
        InvoiceDate    DATE                 NOT NULL,
        DueDate        DATE                 NOT NULL,
        Memo           NVARCHAR(300)        NULL,
        TotalAmount    DECIMAL(18,2)        NOT NULL,
        PaidAmount     DECIMAL(18,2)        NOT NULL DEFAULT 0,
        Status         INT                  NOT NULL DEFAULT 0, -- 0=Open,1=Partial,2=Paid,3=Voided
        JournalEntryId BIGINT               NULL,
        CreatedUtc     DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT UQ_Invoices_Number UNIQUE (InvoiceNumber),
        CONSTRAINT FK_Invoices_Customer FOREIGN KEY (CustomerId) REFERENCES accounting.Customers(CustomerId)
    );
END
GO

IF OBJECT_ID('accounting.InvoiceLineItems', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.InvoiceLineItems (
        InvoiceLineItemId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        InvoiceId         BIGINT               NOT NULL,
        Description       NVARCHAR(250)        NOT NULL,
        RevenueAccountId  INT                  NOT NULL,
        Quantity          DECIMAL(18,2)        NOT NULL DEFAULT 1,
        UnitPrice         DECIMAL(18,2)        NOT NULL,
        LineTotal         DECIMAL(18,2)        NOT NULL,
        CONSTRAINT FK_InvoiceLines_Invoice FOREIGN KEY (InvoiceId) REFERENCES accounting.Invoices(InvoiceId) ON DELETE CASCADE,
        CONSTRAINT FK_InvoiceLines_Account FOREIGN KEY (RevenueAccountId) REFERENCES accounting.Accounts(AccountId)
    );
END
GO

IF OBJECT_ID('accounting.InvoicePayments', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.InvoicePayments (
        InvoicePaymentId   BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        InvoiceId          BIGINT               NOT NULL,
        PaymentDate        DATE                 NOT NULL,
        Amount             DECIMAL(18,2)        NOT NULL,
        PaymentMethod      NVARCHAR(40)         NOT NULL DEFAULT 'Check',
        ReferenceNumber    NVARCHAR(60)         NULL,
        DepositGlAccountId INT                  NOT NULL,
        JournalEntryId     BIGINT               NULL,
        CreatedByUserId    INT                  NOT NULL,
        CreatedUtc         DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_InvoicePayments_Invoice FOREIGN KEY (InvoiceId) REFERENCES accounting.Invoices(InvoiceId) ON DELETE CASCADE
    );
END
GO
