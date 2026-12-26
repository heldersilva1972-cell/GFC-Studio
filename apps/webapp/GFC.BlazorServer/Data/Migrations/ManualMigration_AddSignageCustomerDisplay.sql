-- ============================================================================
-- Upgrade script: add Customer Facing Display sharing & styling columns to dbo.SignageMessages
-- Safe / idempotent to run on existing databases.
-- Does NOT modify dbo.PosCustomerAnnouncements.
-- ============================================================================

IF COL_LENGTH('dbo.SignageMessages', 'ShowOnCustomerDisplay') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD ShowOnCustomerDisplay BIT NOT NULL
            CONSTRAINT DF_SignageMessages_ShowOnCustomerDisplay DEFAULT (0);
    PRINT 'Added column ShowOnCustomerDisplay to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CustomerDisplayTitle') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CustomerDisplayTitle NVARCHAR(150) NULL;
    PRINT 'Added column CustomerDisplayTitle to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CustomerDisplayMessage') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CustomerDisplayMessage NVARCHAR(500) NULL;
    PRINT 'Added column CustomerDisplayMessage to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CustomerDisplayTheme') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CustomerDisplayTheme NVARCHAR(30) NULL;
    PRINT 'Added column CustomerDisplayTheme to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CustomerDisplayBadge') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CustomerDisplayBadge NVARCHAR(100) NULL;
    PRINT 'Added column CustomerDisplayBadge to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CustomerDisplayIcon') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CustomerDisplayIcon NVARCHAR(100) NULL;
    PRINT 'Added column CustomerDisplayIcon to dbo.SignageMessages';
END
GO
