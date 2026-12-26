-- ============================================================================
-- GFC Studio V2 - Saved Multiple Tickers for TV Message Board
-- Idempotent SQL Server Express script.
-- Automatically migrates any existing SignageSettings.TickerText as Ticker #1.
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'SignageTickers' AND schema_id = SCHEMA_ID('dbo'))
BEGIN
    CREATE TABLE dbo.SignageTickers
    (
        Id           INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Text         NVARCHAR(500)     NOT NULL,
        DisplayOrder INT               NOT NULL CONSTRAINT DF_SignageTickers_DisplayOrder DEFAULT (0),
        IsActive     BIT               NOT NULL CONSTRAINT DF_SignageTickers_IsActive DEFAULT (1),
        CreatedBy    NVARCHAR(100)     NULL,
        UpdatedBy    NVARCHAR(100)     NULL,
        CreatedAt    DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageTickers_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt    DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageTickers_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_SignageTickers_ActiveOrder
        ON dbo.SignageTickers (IsActive, DisplayOrder, Id);

    PRINT 'Created table dbo.SignageTickers';
END
GO

-- Migrate existing single ticker text once if the table is empty
IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'SignageTickers' AND schema_id = SCHEMA_ID('dbo'))
   AND NOT EXISTS (SELECT 1 FROM dbo.SignageTickers)
BEGIN
    INSERT INTO dbo.SignageTickers (Text, DisplayOrder, IsActive)
    SELECT TOP 1 LEFT(LTRIM(RTRIM(TickerText)), 500), 0, ShowTicker
    FROM dbo.SignageSettings
    WHERE TickerText IS NOT NULL AND LTRIM(RTRIM(TickerText)) <> ''
    ORDER BY Id;

    IF @@ROWCOUNT > 0
        PRINT 'Migrated existing TickerText into dbo.SignageTickers';
END
GO
