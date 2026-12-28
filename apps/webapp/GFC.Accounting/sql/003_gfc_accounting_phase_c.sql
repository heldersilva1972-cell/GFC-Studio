-- ============================================================================
-- GFC.Accounting — Phase C Migration (Idempotent)
-- Versioned TaxRates, PayrollRuns, TaxFilingStatuses, 1099 Contractors, Time/PTO
-- Note: Features #4 (Employee W-4/DD vault) and #19 (HR Documents) excluded.
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'accounting')
BEGIN
    EXEC('CREATE SCHEMA accounting');
END
GO

-- 1. Versioned TaxRates (Federal + MA + Club SUI)
IF OBJECT_ID('accounting.TaxRates', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.TaxRates (
        TaxRateId     INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Jurisdiction  NVARCHAR(40)      NOT NULL,
        TaxCode       NVARCHAR(60)      NOT NULL,
        DisplayName   NVARCHAR(150)     NOT NULL DEFAULT '',
        Rate          DECIMAL(9,6)      NOT NULL,
        AnnualWageCap DECIMAL(18,2)     NULL,
        EffectiveFrom DATE              NOT NULL,
        EffectiveTo   DATE              NULL,
        IsEmployerTax BIT               NOT NULL DEFAULT 0,
        IsActive      BIT               NOT NULL DEFAULT 1
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM accounting.TaxRates)
BEGIN
    INSERT INTO accounting.TaxRates (Jurisdiction, TaxCode, DisplayName, Rate, AnnualWageCap, EffectiveFrom, IsEmployerTax, IsActive)
    VALUES
        ('Federal', 'FICA_SS_EE',  'Social Security (Employee)',      0.062000, 176100.00, '2025-01-01', 0, 1),
        ('Federal', 'FICA_SS_ER',  'Social Security (Employer)',      0.062000, 176100.00, '2025-01-01', 1, 1),
        ('Federal', 'FICA_MED_EE', 'Medicare (Employee)',             0.014500, NULL,      '2025-01-01', 0, 1),
        ('Federal', 'FICA_MED_ER', 'Medicare (Employer)',             0.014500, NULL,      '2025-01-01', 1, 1),
        ('Federal', 'FUTA',        'Federal Unemployment (FUTA)',     0.006000, 7000.00,   '2025-01-01', 1, 1),
        ('MA',      'MA_INCOME',   'Massachusetts State Income Tax',  0.050000, NULL,      '2025-01-01', 0, 1),
        ('MA',      'MA_PFML_EE',  'MA PFML (Employee Share)',        0.004600, 176100.00, '2025-01-01', 0, 1),
        ('MA',      'MA_PFML_ER',  'MA PFML (Employer Share)',        0.004200, 176100.00, '2025-01-01', 1, 1),
        ('Club',    'MA_SUI',      'MA DUA SUI (Club Rate - Update)', 0.024200, 15000.00,  '2025-01-01', 1, 1);
END
GO

-- 2. Payroll Runs & Lines
IF OBJECT_ID('accounting.PayrollRuns', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.PayrollRuns (
        PayrollRunId            BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        RunNumber               NVARCHAR(30)         NOT NULL,
        PeriodStart             DATE                 NOT NULL,
        PeriodEnd               DATE                 NOT NULL,
        PayDate                 DATE                 NOT NULL,
        Status                  INT                  NOT NULL DEFAULT 0, -- 0=Draft,1=Posted,2=Voided
        TotalGross              DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalFederalWithholding DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalFicaEmployee       DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalMaWithholding      DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalPfmlEmployee       DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalNetPay             DECIMAL(18,2)        NOT NULL DEFAULT 0,
        TotalEmployerTaxes      DECIMAL(18,2)        NOT NULL DEFAULT 0,
        JournalEntryId          BIGINT               NULL,
        CreatedByUserId         INT                  NOT NULL,
        CreatedUtc              DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT UQ_PayrollRuns_RunNumber UNIQUE (RunNumber)
    );
END
GO

IF OBJECT_ID('accounting.PayrollRunLines', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.PayrollRunLines (
        PayrollRunLineId       BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        PayrollRunId           BIGINT               NOT NULL,
        ExternalEmployeeRef    NVARCHAR(60)         NOT NULL DEFAULT '',
        EmployeeName           NVARCHAR(150)        NOT NULL,
        EmployeeEmail          NVARCHAR(150)        NULL,
        RegularHours           DECIMAL(10,2)        NOT NULL DEFAULT 0,
        OvertimeHours          DECIMAL(10,2)        NOT NULL DEFAULT 0,
        HourlyRate             DECIMAL(10,2)        NOT NULL DEFAULT 0,
        Tips                   DECIMAL(18,2)        NOT NULL DEFAULT 0,
        GrossPay               DECIMAL(18,2)        NOT NULL DEFAULT 0,
        FederalWithholding     DECIMAL(18,2)        NOT NULL DEFAULT 0,
        SocialSecurityEmployee DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MedicareEmployee       DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MaWithholding          DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MaPfmlEmployee         DECIMAL(18,2)        NOT NULL DEFAULT 0,
        NetPay                 DECIMAL(18,2)        NOT NULL DEFAULT 0,
        SocialSecurityEmployer DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MedicareEmployer       DECIMAL(18,2)        NOT NULL DEFAULT 0,
        FutaEmployer           DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MaPfmlEmployer         DECIMAL(18,2)        NOT NULL DEFAULT 0,
        MaSuiEmployer          DECIMAL(18,2)        NOT NULL DEFAULT 0,
        CONSTRAINT FK_PayrollRunLines_Run FOREIGN KEY (PayrollRunId) REFERENCES accounting.PayrollRuns(PayrollRunId) ON DELETE CASCADE
    );
END
GO

-- 3. Tax Filing Statuses (Playwright Prep Hooks)
IF OBJECT_ID('accounting.TaxFilingStatuses', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.TaxFilingStatuses (
        TaxFilingStatusId  INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Portal             NVARCHAR(30)      NOT NULL, -- EFTPS, MassTaxConnect, DUA
        FormCode           NVARCHAR(30)      NOT NULL, -- 941, 940, M-941, PFML, SUI
        TaxYear            INT               NOT NULL,
        Quarter            INT               NOT NULL,
        Status             INT               NOT NULL DEFAULT 0, -- 0=NotStarted,1=PreFilled,2=Filed
        LiabilityAmount    DECIMAL(18,2)     NOT NULL DEFAULT 0,
        ConfirmationNumber NVARCHAR(80)      NULL,
        UpdatedUtc         DATETIME2         NULL,
        UpdatedByUserId    INT               NOT NULL DEFAULT 0,
        CONSTRAINT UQ_TaxFilingStatuses_Key UNIQUE (Portal, FormCode, TaxYear, Quarter)
    );
END
GO

-- 4. 1099 Contractors & Payments (AES-GCM Encrypted TIN/Bank fields)
IF OBJECT_ID('accounting.Contractors', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.Contractors (
        ContractorId           INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name                   NVARCHAR(150)     NOT NULL,
        BusinessName           NVARCHAR(150)     NULL,
        Email                  NVARCHAR(150)     NULL,
        Address                NVARCHAR(300)     NULL,
        EncryptedTin           NVARCHAR(500)     NULL,
        EncryptedRoutingNumber NVARCHAR(500)     NULL,
        EncryptedAccountNumber NVARCHAR(500)     NULL,
        IsActive               BIT               NOT NULL DEFAULT 1,
        CreatedUtc             DATETIME2         NOT NULL DEFAULT SYSUTCDATETIME()
    );
END
GO

IF OBJECT_ID('accounting.ContractorPayments', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.ContractorPayments (
        ContractorPaymentId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        ContractorId        INT                  NOT NULL,
        PaymentDate         DATE                 NOT NULL,
        Amount              DECIMAL(18,2)        NOT NULL,
        PaymentMethod       NVARCHAR(40)         NOT NULL DEFAULT 'Check',
        ReferenceNumber     NVARCHAR(60)         NULL,
        Description         NVARCHAR(250)        NULL,
        JournalEntryId      BIGINT               NULL,
        CreatedUtc          DATETIME2            NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_ContractorPayments_Contractor FOREIGN KEY (ContractorId) REFERENCES accounting.Contractors(ContractorId) ON DELETE CASCADE
    );
END
GO

-- 5. Time Tracking Approvals & PTO Policies / Balances
IF OBJECT_ID('accounting.PtoPolicies', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.PtoPolicies (
        PtoPolicyId        INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name               NVARCHAR(120)     NOT NULL,
        AccrualRatePerHour DECIMAL(8,4)      NOT NULL DEFAULT 0.0333,
        MaxAnnualHours     DECIMAL(8,2)      NOT NULL DEFAULT 40.00,
        CarryoverAllowed   BIT               NOT NULL DEFAULT 1,
        IsActive           BIT               NOT NULL DEFAULT 1
    );
    INSERT INTO accounting.PtoPolicies (Name, AccrualRatePerHour, MaxAnnualHours, CarryoverAllowed, IsActive)
    VALUES ('MA Earned Sick Time (1 hr / 30 hrs)', 0.0333, 40.00, 1, 1);
END
GO

IF OBJECT_ID('accounting.PtoBalances', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.PtoBalances (
        PtoBalanceId        INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        ExternalEmployeeRef NVARCHAR(60)      NOT NULL,
        EmployeeName        NVARCHAR(150)     NOT NULL,
        PtoPolicyId         INT               NOT NULL,
        AccruedHours        DECIMAL(10,2)     NOT NULL DEFAULT 0,
        UsedHours           DECIMAL(10,2)     NOT NULL DEFAULT 0,
        UpdatedUtc          DATETIME2         NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_PtoBalances_Policy FOREIGN KEY (PtoPolicyId) REFERENCES accounting.PtoPolicies(PtoPolicyId)
    );
END
GO

IF OBJECT_ID('accounting.TimesheetApprovals', 'U') IS NULL
BEGIN
    CREATE TABLE accounting.TimesheetApprovals (
        TimesheetApprovalId BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        ExternalEmployeeRef NVARCHAR(60)         NOT NULL,
        EmployeeName        NVARCHAR(150)        NOT NULL,
        PeriodStart         DATE                 NOT NULL,
        PeriodEnd           DATE                 NOT NULL,
        RegularHours        DECIMAL(10,2)        NOT NULL DEFAULT 0,
        OvertimeHours       DECIMAL(10,2)        NOT NULL DEFAULT 0,
        PtoHours            DECIMAL(10,2)        NOT NULL DEFAULT 0,
        ReportedTips        DECIMAL(18,2)        NOT NULL DEFAULT 0,
        Status              INT                  NOT NULL DEFAULT 0, -- 0=Pending,1=Approved,2=Rejected
        ApprovedByUserId    INT                  NULL,
        ApprovedUtc         DATETIME2            NULL,
        Notes               NVARCHAR(300)        NULL
    );
END
GO
