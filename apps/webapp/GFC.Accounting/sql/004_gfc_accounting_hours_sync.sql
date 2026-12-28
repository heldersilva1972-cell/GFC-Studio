-- ============================================================================
-- GFC.Accounting — Phase D (Part 1): Hours Sync Source Tracking (Idempotent)
-- Adds SourceType and ExternalId to accounting.TimesheetApprovals so imported
-- GFC web app hours are clearly distinguished from manual entries and never
-- imported twice.
-- ============================================================================

IF COL_LENGTH('accounting.TimesheetApprovals', 'SourceType') IS NULL
BEGIN
    ALTER TABLE accounting.TimesheetApprovals
        ADD SourceType NVARCHAR(30) NOT NULL CONSTRAINT DF_TimesheetApprovals_SourceType DEFAULT 'MANUAL';
END
GO

IF COL_LENGTH('accounting.TimesheetApprovals', 'ExternalId') IS NULL
BEGIN
    ALTER TABLE accounting.TimesheetApprovals
        ADD ExternalId NVARCHAR(150) NULL;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_TimesheetApprovals_SourceExternalId'
      AND object_id = OBJECT_ID('accounting.TimesheetApprovals')
)
BEGIN
    CREATE INDEX IX_TimesheetApprovals_SourceExternalId
        ON accounting.TimesheetApprovals(SourceType, ExternalId);
END
GO
