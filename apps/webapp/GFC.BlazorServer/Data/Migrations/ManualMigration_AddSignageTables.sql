-- ============================================================================
-- GFC Studio V2 - Digital Signage / TV Message Board Module
-- Idempotent SQL Server Express migration script
-- Tables: SignageMessages, SignageDevices, SignageSettings
-- Also registers /admin/signage in AppPages for permission-based access.
-- Safe to run on both new and existing databases.
-- ============================================================================

IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'SignageMessages' AND schema_id = SCHEMA_ID('dbo'))
BEGIN
    CREATE TABLE dbo.SignageMessages
    (
        Id                   INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Title                NVARCHAR(200)     NOT NULL,
        Body                 NVARCHAR(MAX)     NULL,
        ImageUrl             NVARCHAR(500)     NULL,
        SlideType            NVARCHAR(30)      NOT NULL CONSTRAINT DF_SignageMessages_SlideType DEFAULT ('Message'),
        Theme                NVARCHAR(30)      NOT NULL CONSTRAINT DF_SignageMessages_Theme DEFAULT ('Default'),
        ImageLayout          NVARCHAR(30)      NOT NULL CONSTRAINT DF_SignageMessages_ImageLayout DEFAULT ('Split'),
        GalleryJson          NVARCHAR(MAX)     NULL,
        SlideDurationSeconds INT               NOT NULL CONSTRAINT DF_SignageMessages_SlideDuration DEFAULT (5),
        DisplayOrder         INT               NOT NULL CONSTRAINT DF_SignageMessages_DisplayOrder DEFAULT (0),
        DurationSeconds      INT               NOT NULL CONSTRAINT DF_SignageMessages_DurationSeconds DEFAULT (12),
        StartDate            DATETIME2(7)      NULL,
        EndDate              DATETIME2(7)      NULL,
        IsActive             BIT               NOT NULL CONSTRAINT DF_SignageMessages_IsActive DEFAULT (1),
        ShowOnCustomerDisplay BIT              NOT NULL CONSTRAINT DF_SignageMessages_ShowOnCustomerDisplay DEFAULT (0),
        CustomerDisplayTitle NVARCHAR(150)     NULL,
        CustomerDisplayMessage NVARCHAR(500)   NULL,
        CreatedBy            NVARCHAR(100)     NULL,
        UpdatedBy            NVARCHAR(100)     NULL,
        CreatedAt            DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageMessages_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt            DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageMessages_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_SignageMessages_ActiveOrder
        ON dbo.SignageMessages (IsActive, DisplayOrder, Id)
        INCLUDE (StartDate, EndDate);

    PRINT 'Created table dbo.SignageMessages';
END
ELSE
BEGIN
    PRINT 'Table dbo.SignageMessages already exists.';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'SignageDevices' AND schema_id = SCHEMA_ID('dbo'))
BEGIN
    CREATE TABLE dbo.SignageDevices
    (
        Id              INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DeviceName      NVARCHAR(100)     NOT NULL,
        LocationNote    NVARCHAR(200)     NULL,
        AccessTokenHash NVARCHAR(256)     NOT NULL,
        IsEnabled       BIT               NOT NULL CONSTRAINT DF_SignageDevices_IsEnabled DEFAULT (1),
        LastSeenAt      DATETIME2(7)      NULL,
        CreatedAt       DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageDevices_CreatedAt DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_SignageDevices_IsEnabled
        ON dbo.SignageDevices (IsEnabled);

    PRINT 'Created table dbo.SignageDevices';
END
ELSE
BEGIN
    PRINT 'Table dbo.SignageDevices already exists.';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'SignageSettings' AND schema_id = SCHEMA_ID('dbo'))
BEGIN
    CREATE TABLE dbo.SignageSettings
    (
        Id                      INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        BoardTitle              NVARCHAR(120)     NOT NULL CONSTRAINT DF_SignageSettings_BoardTitle DEFAULT ('Gloucester Fraternity Club'),
        StandbySubtitle         NVARCHAR(200)     NOT NULL CONSTRAINT DF_SignageSettings_StandbySubtitle DEFAULT ('Welcome — Announcements will appear here shortly'),
        StandbyLogoUrl          NVARCHAR(500)     NULL,
        DefaultTheme            NVARCHAR(30)      NOT NULL CONSTRAINT DF_SignageSettings_DefaultTheme DEFAULT ('Gold'),
        TransitionStyle         NVARCHAR(30)      NOT NULL CONSTRAINT DF_SignageSettings_TransitionStyle DEFAULT ('Fade'),
        DefaultDurationSeconds  INT               NOT NULL CONSTRAINT DF_SignageSettings_DefaultDuration DEFAULT (12),
        DefaultPhotoSeconds     INT               NOT NULL CONSTRAINT DF_SignageSettings_DefaultPhotoSeconds DEFAULT (5),
        ShowClock               BIT               NOT NULL CONSTRAINT DF_SignageSettings_ShowClock DEFAULT (1),
        ClockFormat             NVARCHAR(10)      NOT NULL CONSTRAINT DF_SignageSettings_ClockFormat DEFAULT ('12h'),
        ClockPosition           NVARCHAR(20)      NOT NULL CONSTRAINT DF_SignageSettings_ClockPosition DEFAULT ('TopRight'),
        ShowProgressBar         BIT               NOT NULL CONSTRAINT DF_SignageSettings_ShowProgressBar DEFAULT (1),
        ShowBoardTitleOnSlides  BIT               NOT NULL CONSTRAINT DF_SignageSettings_ShowBoardTitleOnSlides DEFAULT (1),
        ShowTicker              BIT               NOT NULL CONSTRAINT DF_SignageSettings_ShowTicker DEFAULT (0),
        TickerText              NVARCHAR(1000)    NULL,
        PollIntervalSeconds     INT               NOT NULL CONSTRAINT DF_SignageSettings_PollInterval DEFAULT (30),
        RequireIpRestriction    BIT               NOT NULL CONSTRAINT DF_SignageSettings_RequireIpRestriction DEFAULT (1),
        AllowedSubnetsOverride  NVARCHAR(1000)    NULL,
        UpdatedAt               DATETIME2(7)      NOT NULL CONSTRAINT DF_SignageSettings_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );

    INSERT INTO dbo.SignageSettings (BoardTitle, StandbySubtitle)
    VALUES ('Gloucester Fraternity Club', 'Welcome — Announcements will appear here shortly');

    PRINT 'Created and seeded table dbo.SignageSettings';
END
ELSE
BEGIN
    PRINT 'Table dbo.SignageSettings already exists.';
END
GO

-- Upgrade path for existing SignageMessages tables (audit columns)
IF COL_LENGTH('dbo.SignageMessages', 'CreatedBy') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD CreatedBy NVARCHAR(100) NULL;
    PRINT 'Added column CreatedBy to dbo.SignageMessages';
END
GO

IF COL_LENGTH('dbo.SignageMessages', 'UpdatedBy') IS NULL
BEGIN
    ALTER TABLE dbo.SignageMessages
        ADD UpdatedBy NVARCHAR(100) NULL;
    PRINT 'Added column UpdatedBy to dbo.SignageMessages';
END
GO

-- Upgrade path for existing SignageMessages tables (Customer Facing Display sharing)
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

-- Upgrade path for existing SignageSettings tables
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

-- Upgrade path for existing SignageSettings tables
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

-- Register /admin/signage in AppPages for permission-based access control
IF NOT EXISTS (SELECT 1 FROM dbo.AppPages WHERE PageRoute = '/admin/signage')
BEGIN
    INSERT INTO dbo.AppPages (PageName, PageRoute, Description, Category, RequiresAdmin, IsActive, DisplayOrder)
    VALUES (
        'TV Message Board',
        '/admin/signage',
        'Manage digital signage slides, photo slideshows, TV devices, and display settings.',
        'TV SIGNAGE',
        0,
        1,
        1
    );
    PRINT 'Registered AppPage: /admin/signage';
END
ELSE
BEGIN
    UPDATE dbo.AppPages
    SET PageName = 'TV Message Board',
        Category = 'TV SIGNAGE',
        IsActive = 1
    WHERE PageRoute = '/admin/signage';
    PRINT 'Updated AppPage: /admin/signage';
END
GO
