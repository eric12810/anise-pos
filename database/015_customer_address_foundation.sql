-- Apply only after the site identity, schema, conflicts, and restorable staging backup
-- have been verified. Never run from API startup. See 015_customer_address_foundation.md.
SET XACT_ABORT ON;
IF OBJECT_ID(N'dbo.Customers', N'U') IS NULL OR OBJECT_ID(N'dbo.CustomerAddresses', N'U') IS NULL OR OBJECT_ID(N'dbo.Orders', N'U') IS NULL
    THROW 51015, 'Required customer/address/order tables are missing.', 1;
GO
CREATE OR ALTER FUNCTION dbo.CustomerAddressPart(@value nvarchar(450))
RETURNS nvarchar(450)
WITH SCHEMABINDING
AS
BEGIN
    DECLARE @result nvarchar(450) = UPPER(LTRIM(RTRIM(ISNULL(@value, N''))));
    WHILE CHARINDEX(N'  ', @result) > 0 SET @result = REPLACE(@result, N'  ', N' ');
    RETURN @result;
END;
GO
CREATE OR ALTER FUNCTION dbo.CustomerAddressKey(
    @line1 nvarchar(150), @line2 nvarchar(150), @city nvarchar(100), @postcode nvarchar(20))
RETURNS nvarchar(424)
WITH SCHEMABINDING
AS
BEGIN
    RETURN dbo.CustomerAddressPart(@line1) + N'|' + dbo.CustomerAddressPart(@line2) + N'|' +
        dbo.CustomerAddressPart(@city) + N'|' + REPLACE(dbo.CustomerAddressPart(@postcode), N' ', N'');
END;
GO
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF EXISTS (SELECT 1 FROM dbo.CustomerAddresses WHERE IsDefault = 1 GROUP BY CustomerId HAVING COUNT(*) > 1)
        THROW 51016, 'Multiple default addresses require manual review.', 1;
    IF EXISTS (SELECT 1 FROM dbo.CustomerAddresses GROUP BY CustomerId,
        dbo.CustomerAddressKey(Line1, Line2, City, Postcode) HAVING COUNT(*) > 1)
        THROW 51017, 'Duplicate addresses require manual review.', 1;

    IF COL_LENGTH(N'dbo.Customers', N'NormalizedPhone') IS NULL ALTER TABLE dbo.Customers ADD NormalizedPhone nvarchar(16) NULL;
    IF COL_LENGTH(N'dbo.Customers', N'LastOrderAtUtc') IS NULL ALTER TABLE dbo.Customers ADD LastOrderAtUtc datetimeoffset(0) NULL;
    IF COL_LENGTH(N'dbo.Customers', N'IsArchived') IS NULL ALTER TABLE dbo.Customers ADD IsArchived bit NOT NULL CONSTRAINT DF_Customers_IsArchived DEFAULT 0;
    IF COL_LENGTH(N'dbo.CustomerAddresses', N'DeliveryInstructions') IS NULL ALTER TABLE dbo.CustomerAddresses ADD DeliveryInstructions nvarchar(500) NULL;
    IF COL_LENGTH(N'dbo.CustomerAddresses', N'LastUsedAtUtc') IS NULL ALTER TABLE dbo.CustomerAddresses ADD LastUsedAtUtc datetimeoffset(0) NULL;
    IF COL_LENGTH(N'dbo.CustomerAddresses', N'IsArchived') IS NULL ALTER TABLE dbo.CustomerAddresses ADD IsArchived bit NOT NULL CONSTRAINT DF_CustomerAddresses_IsArchived DEFAULT 0;
    IF COL_LENGTH(N'dbo.CustomerAddresses', N'AddressKey') IS NULL ALTER TABLE dbo.CustomerAddresses ADD AddressKey nvarchar(424) NULL;
    EXEC sys.sp_executesql N'UPDATE dbo.CustomerAddresses SET AddressKey = dbo.CustomerAddressKey(Line1, Line2, City, Postcode) WHERE AddressKey IS NULL';
    IF EXISTS (SELECT 1 FROM dbo.CustomerAddresses WHERE AddressKey <> dbo.CustomerAddressKey(Line1, Line2, City, Postcode))
        THROW 51018, 'Existing address key mismatch requires manual review.', 1;
    ALTER TABLE dbo.CustomerAddresses ALTER COLUMN AddressKey nvarchar(424) NOT NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CustomerAddresses_AddressKey' AND parent_object_id = OBJECT_ID(N'dbo.CustomerAddresses'))
        ALTER TABLE dbo.CustomerAddresses ADD CONSTRAINT CK_CustomerAddresses_AddressKey CHECK (AddressKey = dbo.CustomerAddressKey(Line1, Line2, City, Postcode));
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CustomerAddresses_ActiveDefault' AND parent_object_id = OBJECT_ID(N'dbo.CustomerAddresses'))
        ALTER TABLE dbo.CustomerAddresses ADD CONSTRAINT CK_CustomerAddresses_ActiveDefault CHECK (IsArchived = 0 OR IsDefault = 0);
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Customers_NormalizedPhone' AND object_id = OBJECT_ID(N'dbo.Customers'))
        CREATE INDEX IX_Customers_NormalizedPhone ON dbo.Customers(NormalizedPhone) WHERE NormalizedPhone IS NOT NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerAddresses_ActiveKey' AND object_id = OBJECT_ID(N'dbo.CustomerAddresses'))
        CREATE UNIQUE INDEX UX_CustomerAddresses_ActiveKey ON dbo.CustomerAddresses(CustomerId, AddressKey) WHERE IsArchived = 0;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CustomerAddresses_ActiveDefault' AND object_id = OBJECT_ID(N'dbo.CustomerAddresses'))
        CREATE UNIQUE INDEX UX_CustomerAddresses_ActiveDefault ON dbo.CustomerAddresses(CustomerId) WHERE IsDefault = 1 AND IsArchived = 0;
    IF COL_LENGTH(N'dbo.Orders', N'CustomerAddressId') IS NULL ALTER TABLE dbo.Orders ADD CustomerAddressId uniqueidentifier NULL;
    IF COL_LENGTH(N'dbo.Orders', N'DeliveryInstructions') IS NULL ALTER TABLE dbo.Orders ADD DeliveryInstructions nvarchar(500) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Orders_CustomerAddresses' AND parent_object_id = OBJECT_ID(N'dbo.Orders'))
        ALTER TABLE dbo.Orders ADD CONSTRAINT FK_Orders_CustomerAddresses FOREIGN KEY (CustomerAddressId) REFERENCES dbo.CustomerAddresses(Id) ON DELETE NO ACTION;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
