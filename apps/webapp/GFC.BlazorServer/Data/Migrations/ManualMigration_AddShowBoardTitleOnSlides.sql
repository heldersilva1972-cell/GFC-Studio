-- Upgrade script: add ShowBoardTitleOnSlides column to dbo.SignageSettings
IF COL_LENGTH('dbo.SignageSettings', 'ShowBoardTitleOnSlides') IS NULL
BEGIN
    ALTER TABLE dbo.SignageSettings
        ADD ShowBoardTitleOnSlides BIT NOT NULL
            CONSTRAINT DF_SignageSettings_ShowBoardTitleOnSlides DEFAULT (1);
    PRINT 'Added column ShowBoardTitleOnSlides to dbo.SignageSettings';
END
ELSE
BEGIN
    PRINT 'Column ShowBoardTitleOnSlides already exists on dbo.SignageSettings';
END
GO
