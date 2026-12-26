-- Upgrade script: add CreatedBy and UpdatedBy columns to dbo.SignageMessages
IF COL_LENGTH('dbo.SignageMessages', 'CreatedBy') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CreatedBy NVARCHAR(100) NULL;
    PRINT 'Added column CreatedBy to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column CreatedBy already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'UpdatedBy') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD UpdatedBy NVARCHAR(100) NULL;
    PRINT 'Added column UpdatedBy to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column UpdatedBy already exists on dbo.SignageMessages';
END
GO
