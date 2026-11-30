-- Depends on 015_customer_address_foundation.sql and existing Orders.
-- Additive. Start empty; do not backfill legacy orders or saved addresses.
-- Preflight (read-only): SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName;
-- SELECT OBJECT_ID(N'dbo.Orders', N'U') AS OrdersTable, OBJECT_ID(N'dbo.PostcodeStreets', N'U') AS ExistingDirectory;
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.Orders', N'U') IS NULL THROW 51016, 'Orders table is required.', 1;
    IF COL_LENGTH(N'dbo.Orders', N'AddressProvenance') IS NULL
        ALTER TABLE dbo.Orders ADD AddressProvenance nvarchar(32) NULL;
    IF OBJECT_ID(N'dbo.PostcodeStreets', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.PostcodeStreets (
            Id uniqueidentifier NOT NULL CONSTRAINT PK_PostcodeStreets PRIMARY KEY,
            Postcode nvarchar(8) NOT NULL,
            NormalizedPostcode nvarchar(7) NOT NULL,
            StreetName nvarchar(120) NOT NULL,
            NormalizedStreetName nvarchar(120) NOT NULL,
            DataSource nvarchar(32) NOT NULL,
            ConfirmationCount int NOT NULL CONSTRAINT DF_PostcodeStreets_ConfirmationCount DEFAULT 1,
            FirstConfirmedAtUtc datetimeoffset(0) NOT NULL,
            LastConfirmedAtUtc datetimeoffset(0) NOT NULL,
            IsSuppressed bit NOT NULL CONSTRAINT DF_PostcodeStreets_IsSuppressed DEFAULT 0,
            CreatedAtUtc datetimeoffset(0) NOT NULL,
            UpdatedAtUtc datetimeoffset(0) NULL,
            CONSTRAINT CK_PostcodeStreets_ConfirmationCount CHECK (ConfirmationCount >= 1)
        );
    END;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PostcodeStreets') AND name = N'UX_PostcodeStreets_Key')
        CREATE UNIQUE INDEX UX_PostcodeStreets_Key ON dbo.PostcodeStreets(NormalizedPostcode, NormalizedStreetName);
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PostcodeStreets') AND name = N'IX_PostcodeStreets_Lookup')
        CREATE INDEX IX_PostcodeStreets_Lookup ON dbo.PostcodeStreets(NormalizedPostcode, IsSuppressed, LastConfirmedAtUtc);
    IF OBJECT_ID(N'dbo.PostcodeStreetAudits', N'U') IS NULL
        CREATE TABLE dbo.PostcodeStreetAudits (
            Id uniqueidentifier NOT NULL CONSTRAINT PK_PostcodeStreetAudits PRIMARY KEY,
            PostcodeStreetId uniqueidentifier NOT NULL,
            Action nvarchar(24) NOT NULL,
            StaffId nvarchar(100) NOT NULL,
            PreviousValue nvarchar(160) NULL,
            NewValue nvarchar(160) NULL,
            CreatedAtUtc datetimeoffset(0) NOT NULL,
            UpdatedAtUtc datetimeoffset(0) NULL
        );
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PostcodeStreetAudits') AND name = N'IX_PostcodeStreetAudits_PostcodeStreetId_CreatedAtUtc')
        CREATE INDEX IX_PostcodeStreetAudits_PostcodeStreetId_CreatedAtUtc ON dbo.PostcodeStreetAudits(PostcodeStreetId, CreatedAtUtc);
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
-- Postflight (read-only): SELECT COL_LENGTH(N'dbo.Orders', N'AddressProvenance') AS ProvenanceLength;
-- SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PostcodeStreets');
-- SELECT COUNT(*) AS DirectoryRows FROM dbo.PostcodeStreets; -- must be zero on first application
