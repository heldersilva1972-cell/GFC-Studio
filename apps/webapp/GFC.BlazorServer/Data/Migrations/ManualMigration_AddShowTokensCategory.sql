IF NOT EXISTS (
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.PosMenuProfiles')
      AND name = N'ShowTokensCategory'
)
BEGIN
    ALTER TABLE dbo.PosMenuProfiles
    ADD ShowTokensCategory BIT NOT NULL CONSTRAINT DF_PosMenuProfiles_ShowTokensCategory DEFAULT (1);
END
GO
