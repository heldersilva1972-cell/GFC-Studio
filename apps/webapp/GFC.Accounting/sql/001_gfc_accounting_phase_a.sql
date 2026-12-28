-- ============================================================================
-- GFC.Accounting — Phase A Foundation Migration (Idempotent)
-- Target: SQL Server 2025 Express (existing GFC club database, isolated schema)
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'accounting')
BEGIN
    EXEC('CREATE SCHEMA accounting');
END
GO

-- 1. Chart of Accounts
IF OBJECT_ID('accounting.Accounts', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Accounts (
        AccountId       INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        AccountNumber   NVARCHAR(20)      NOT NULL,
        Name            NVARCHAR(120)     NOT NULL,
        AccountType     INT               NOT NULL, -- 1=Asset, 2=Liability, 3=Equity, 4=Revenue, 5=Expense
        SubType         NVARCHAR(60)      NOT NULL DEFAULT '',
        Description     NVARCHAR(500)     NULL,
        ParentAccountId INT               NULL,
        IsSystemAccount BIT               NOT NULL DEFAULT 0,
        IsActive        BIT               NOT NULL DEFAULT 1,
        CreatedUtc      DATETIME2         NOT NULL DEFAULT SYSUTCDATETIME(),
        UpdatedUtc      DATETIME2         NULL,
        CONSTRAINT UQ_Accounts_AccountNumber UNIQUE (AccountNumber),
        CONSTRAINT FK_Accounts_Parent FOREIGN KEY (ParentAccountId) REFERENCES accounting.Accounts(AccountId)
    );
END
GO

-- 2. Double-Entry Journal Entries
IF OBJECT_ID('accounting.JournalEntries', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.JournalEntries (
        JournalEntryId    BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        EntryNumber       NVARCHAR(30)         NOT NULL,
        EntryDate         DATE                 NOT NULL,
        Memo              NVARCHAR(300)        NOT NULL,
        SourceType        NVARCHAR(60)         NOT NULL DEFAULT 'Manual',
        SourceReference   NVARCHAR(60)         NULL,
        Status            INT                  NOT NULL DEFAULT 0, -- 0=Draft, 1=Posted, 2=Voided
        CreatedByUserId   INT                  NOT NULL,
        CreatedByUsername NVARCHAR(100)        NOT NULL DEFAULT '',
        CreatedUtc        DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        PostedByUserId    INT                  NULL,
        PostedUtc         DATETIME2            NULL,
        CONSTRAINT UQ_JournalEntries_EntryNumber UNIQUE (EntryNumber)
    );
    CREATE INDEX IX_JournalEntries_EntryDate ON accounting.JournalEntries(EntryDate);
END
GO

-- 3. Journal Entry Lines
IF OBJECT_ID('accounting.JournalEntryLines', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.JournalEntryLines (
        JournalEntryLineId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        JournalEntryId     BIGINT               NOT NULL,
        AccountId          INT                  NOT NULL,
        LineDescription    NVARCHAR(250)        NULL,
        Debit              DECIMAL(18,2)        NOT NULL DEFAULT 0,
        Credit             DECIMAL(18,2)        NOT NULL DEFAULT 0,
        NameReference      NVARCHAR(120)        NULL,
        CONSTRAINT FK_JournalEntryLines_Entry FOREIGN KEY (JournalEntryId) REFERENCES accounting.JournalEntries(JournalEntryId) ON DELETE CASCADE,
        CONSTRAINT FK_JournalEntryLines_Account FOREIGN KEY (AccountId) REFERENCES accounting.Accounts(AccountId),
        CONSTRAINT CK_JournalEntryLines_NonNegative CHECK (Debit >= 0 AND Credit >= 0)
    );
END
GO

-- 4. Monthly Accounting Period Locks
IF OBJECT_ID('accounting.AccountingPeriods', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.AccountingPeriods (
        PeriodId       INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [Year]         INT               NOT NULL,
        [Month]        INT               NOT NULL,
        IsLocked       BIT               NOT NULL DEFAULT 0,
        LockedByUserId INT               NULL,
        LockedUtc      DATETIME2         NULL,
        Notes          NVARCHAR(300)     NULL,
        CONSTRAINT UQ_AccountingPeriods_YearMonth UNIQUE ([Year], [Month])
    );
END
GO

-- 5. Security & Reveal Audit Log
IF OBJECT_ID('accounting.AccountingAuditLog', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.AccountingAuditLog (
        AuditLogId   BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        UserId       INT                  NOT NULL,
        Username     NVARCHAR(100)        NOT NULL DEFAULT '',
        Action       NVARCHAR(80)         NOT NULL,
        EntityType   NVARCHAR(60)         NOT NULL DEFAULT '',
        EntityId     NVARCHAR(80)         NOT NULL DEFAULT '',
        Details      NVARCHAR(1000)       NULL,
        IpAddress    NVARCHAR(64)         NULL,
        TimestampUtc DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_AccountingAuditLog_Timestamp ON accounting.AccountingAuditLog(TimestampUtc DESC);
    CREATE INDEX IX_AccountingAuditLog_Entity ON accounting.AccountingAuditLog(EntityType, EntityId);
END
GO

-- 6. Default Gloucester Fraternity Club Chart of Accounts (Seeded once)
IF NOT EXISTS (SELECT 1 FROM accounting.Accounts)
BEGIN
    INSERT INTO accounting.Accounts (AccountNumber, Name, AccountType, SubType, Description, IsSystemAccount, IsActive)
    VALUES
        ('1000', 'Operating Checking',        1, 'Bank / Checking',     'Primary club operating bank account',         1, 1),
        ('1010', 'Payroll Checking',          1, 'Bank / Checking',     'Dedicated payroll funding account',           1, 1),
        ('1050', 'Bar & Lottery Cash Drawer', 1, 'Cash on Hand',        'Physical cash drawer float',                  0, 1),
        ('1200', 'Accounts Receivable',       1, 'Accounts Receivable', 'Open customer and hall rental invoices',      1, 1),
        ('2000', 'Accounts Payable',          2, 'Accounts Payable',    'Unpaid vendor bills',                         1, 1),
        ('2100', 'Federal Payroll Taxes Payable', 2, 'Payroll Liability', 'Federal income tax & FICA withholdings',    1, 1),
        ('2110', 'MA State Withholding Payable',  2, 'Payroll Liability', 'Massachusetts 5% state income tax',         1, 1),
        ('2120', 'MA PFML Payable',               2, 'Payroll Liability', 'MA Paid Family and Medical Leave',            1, 1),
        ('2130', 'MA DUA SUI Payable',            2, 'Payroll Liability', 'MA Unemployment Insurance payable',           1, 1),
        ('2140', 'FUTA Payable',                  2, 'Payroll Liability', 'Federal Unemployment Tax payable',            1, 1),
        ('3000', 'Opening Balance Equity',    3, 'Equity',              'Initial opening balance offset',              1, 1),
        ('3100', 'Retained Earnings',         3, 'Equity',              'Accumulated club net income',                 1, 1),
        ('4000', 'Bar Sales Revenue',         4, 'Operating Revenue',   'Bar drink and food sales',                    0, 1),
        ('4100', 'Lottery Commission Revenue',4, 'Operating Revenue',   'Massachusetts lottery commissions',           0, 1),
        ('4200', 'Hall Rental Revenue',       4, 'Operating Revenue',   'Function hall rental bookings',               0, 1),
        ('4300', 'Membership Dues Revenue',   4, 'Operating Revenue',   'Annual member dues',                          0, 1),
        ('5000', 'Wages & Salaries Expense',  5, 'Payroll Expense',     'Gross employee wages',                        1, 1),
        ('5010', 'Employer Payroll Tax Expense', 5, 'Payroll Expense',  'Employer FICA, FUTA, MA PFML & SUI',          1, 1),
        ('5100', 'Liquor & Bar Supplies',     5, 'Cost of Goods Sold',  'Wholesale liquor, beer, mixers, supplies',    0, 1),
        ('5200', 'Utilities & Facility',      5, 'Operating Expense',   'Electric, gas, water, trash, maintenance',    0, 1),
        ('5300', 'Insurance & Permits',       5, 'Operating Expense',   'Liquor license, liability & property ins.',   0, 1),
        ('5400', 'Contractor Expense (1099)', 5, 'Operating Expense',   'Outside contractors and entertainment',       0, 1);
END
GO

-- 7. Single AppPages permission entry under FINANCE (default unchecked for non-admins)
IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'AppPages')
BEGIN
    IF NOT EXISTS (SELECT 1 FROM AppPages WHERE PageRoute = '/accounting')
    BEGIN
        INSERT INTO AppPages (PageName, PageRoute, Description, Category, RequiresAdmin, IsActive, DisplayOrder)
        VALUES ('Accounting & Payroll', '/accounting', 'Self-hosted accounting, payroll, A/P, A/R, reconciliation, and tax center', 'FINANCE', 0, 1, 20);
    END
    ELSE
    BEGIN
        UPDATE AppPages
        SET PageName = 'Accounting & Payroll',
            Category = 'FINANCE',
            IsActive = 1
        WHERE PageRoute = '/accounting';
    END
END
GO
