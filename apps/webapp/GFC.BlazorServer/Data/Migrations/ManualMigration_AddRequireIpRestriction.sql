-- Upgrade script: add RequireIpRestriction column to dbo.SignageSettings
IF COL_LENGTH('dbo.SignageSettings', 'RequireIpRestriction') IS NULL
BEGIN
    ALTER TABLE dbo.SignageSettings
        ADD RequireIpRestriction BIT NOT NULL
            CONSTRAINT DF_SignageSettings_RequireIpRestriction DEFAULT (1);
    PRINT 'Added column RequireIpRestriction to dbo.SignageSettings';
END
ELSE
BEGIN
    PRINT 'Column RequireIpRestriction already exists on dbo.SignageSettings';
END
GO
