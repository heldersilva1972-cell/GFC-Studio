-- Upgrade script: add per-message eye-catching effect columns to dbo.SignageMessages
IF COL_LENGTH('dbo.SignageMessages', 'PulseStyle') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD PulseStyle NVARCHAR(30) NOT NULL CONSTRAINT DF_SignageMessages_PulseStyle DEFAULT 'None';
    PRINT 'Added column PulseStyle to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column PulseStyle already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'PulseColor') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD PulseColor NVARCHAR(20) NOT NULL CONSTRAINT DF_SignageMessages_PulseColor DEFAULT '#fbbf24';
    PRINT 'Added column PulseColor to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column PulseColor already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'PulseSpeed') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD PulseSpeed NVARCHAR(20) NOT NULL CONSTRAINT DF_SignageMessages_PulseSpeed DEFAULT 'Medium';
    PRINT 'Added column PulseSpeed to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column PulseSpeed already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'EntranceAnimation') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD EntranceAnimation NVARCHAR(30) NOT NULL CONSTRAINT DF_SignageMessages_EntranceAnimation DEFAULT 'None';
    PRINT 'Added column EntranceAnimation to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column EntranceAnimation already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CardStyle') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CardStyle NVARCHAR(30) NOT NULL CONSTRAINT DF_SignageMessages_CardStyle DEFAULT 'Dark';
    PRINT 'Added column CardStyle to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column CardStyle already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'CardColor') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CardColor NVARCHAR(20) NULL;
    PRINT 'Added column CardColor to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column CardColor already exists on dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'TextSize') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD [TextSize] NVARCHAR(20) NOT NULL CONSTRAINT DF_SignageMessages_TextSize DEFAULT 'Normal';
    PRINT 'Added column [TextSize] to dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Column [TextSize] already exists on dbo.SignageMessages';
END
GO
