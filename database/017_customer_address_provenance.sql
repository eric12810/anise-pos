-- Additive: historical saved addresses remain NULL (Unknown). Apply only after
-- verifying the staging SQL identity, schema and restorable backup; never via startup.
-- Read-only preflight: SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName;
SET XACT_ABORT ON;
IF DB_NAME() <> N'anisedb'
    THROW 51018, 'Migration 017 is restricted to the verified staging database.', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID(N'dbo.CustomerAddresses', N'U') IS NULL
        THROW 51017, 'CustomerAddresses table is required.', 1;
    IF COL_LENGTH(N'dbo.CustomerAddresses', N'AddressProvenance') IS NULL
        ALTER TABLE dbo.CustomerAddresses ADD AddressProvenance nvarchar(32) NULL;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
-- Read-only postflight: SELECT COL_LENGTH(N'dbo.CustomerAddresses', N'AddressProvenance') AS ProvenanceLength;
