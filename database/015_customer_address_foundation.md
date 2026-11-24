# 015 customer and address foundation

Apply `015_customer_address_foundation.sql` after migrations 001–014 and after verifying the active staging database identity and a restorable staging backup. This phase does not run the script against a hosted database. The script uses SQL Server 2019 syntax and `GO` batch separators; use a SQL client that understands them. Stop POS writes during application and schema cutover. Do not run the new API model against a database lacking this migration.

If an earlier attempt reported `Invalid column name 'IsArchived'` or `Invalid column name 'NormalizedPhone'`, SQL Server compiled statements referencing those columns before the `ALTER TABLE` statements ran. The revised script compiles those statements after the columns are added. The helper functions may have been created before that failed batch; the revised script reuses them. Check the target database and column state before rerunning:

```sql
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName, @@TRANCOUNT AS OpenTransactions;
SELECT t.name AS TableName, c.name AS ColumnName
FROM sys.tables AS t JOIN sys.columns AS c ON c.object_id = t.object_id
WHERE (t.name = N'Customers' AND c.name IN (N'NormalizedPhone', N'LastOrderAtUtc', N'IsArchived'))
   OR (t.name = N'CustomerAddresses' AND c.name IN (N'DeliveryInstructions', N'LastUsedAtUtc', N'IsArchived', N'AddressKey'))
   OR (t.name = N'Orders' AND c.name IN (N'CustomerAddressId', N'DeliveryInstructions'))
ORDER BY t.name, c.name;
```

If any new columns exist, review the partial state and backup before rerunning; do not assume the earlier transaction rolled back. Do not run the migration against production without separate explicit authorisation.

## Pre-migration checks (read only)

```sql
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName;
SELECT COUNT_BIG(*) AS Customers FROM dbo.Customers;
SELECT COUNT_BIG(*) AS Addresses FROM dbo.CustomerAddresses;
SELECT COUNT_BIG(*) AS Orders FROM dbo.Orders;
SELECT CustomerId, COUNT(*) AS DefaultCount FROM dbo.CustomerAddresses
WHERE IsDefault = 1 GROUP BY CustomerId HAVING COUNT(*) > 1;
-- Review these rows individually; do not merge or delete automatically.
SELECT CustomerId, UPPER(LTRIM(RTRIM(Line1))) AS Line1,
       UPPER(LTRIM(RTRIM(ISNULL(Line2, N'')))) AS Line2,
       UPPER(LTRIM(RTRIM(City))) AS City,
       UPPER(REPLACE(LTRIM(RTRIM(ISNULL(Postcode, N''))), N' ', N'')) AS Postcode,
       COUNT(*) AS Matches
FROM dbo.CustomerAddresses GROUP BY CustomerId, UPPER(LTRIM(RTRIM(Line1))),
       UPPER(LTRIM(RTRIM(ISNULL(Line2, N'')))), UPPER(LTRIM(RTRIM(City))),
       UPPER(REPLACE(LTRIM(RTRIM(ISNULL(Postcode, N''))), N' ', N'')) HAVING COUNT(*) > 1;
```

The migration performs a stronger duplicate check after collapsing repeated spaces. It throws and rolls back if duplicates or multiple defaults exist. Resolve conflicts by explicit review, then repeat the backup and preflight. Existing phone values are intentionally not guessed into canonical values; they remain available for legacy lookup. A separate reviewed data correction can populate `NormalizedPhone` for existing records.

## Schema and rollback

The script adds nullable normalized phone, last-order time, address last-used time, delivery instructions and order address reference fields; adds archive flags; creates a persisted computed address comparison key; and creates non-unique phone, unique active-address and unique active-default indexes. The key is calculated by SQL Server on every insert or address edit, including writes from the previous application version. It adds an order-to-address foreign key with no cascading delete. The order snapshots are untouched. `CreatedAtUtc` and `UpdatedAtUtc` already exist on both customer tables.

The migration is transactional and conditionally adds columns, indexes and constraints. Review any partial schema from earlier attempts before rerunning. On failure, the transaction rolls back. After commit, restore from the verified staging backup only with explicit approval if a rollback is required; dropping these columns would lose new data. The two address-normalisation functions can remain safely if the transaction rolls back.

## Post-migration checks (read only)

```sql
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName;
SELECT COUNT_BIG(*) AS Customers FROM dbo.Customers;
SELECT COUNT_BIG(*) AS Addresses FROM dbo.CustomerAddresses;
SELECT COUNT_BIG(*) AS Orders FROM dbo.Orders;
SELECT COUNT(*) AS BadKeys FROM dbo.CustomerAddresses
WHERE AddressKey <> dbo.CustomerAddressKey(Line1, Line2, City, Postcode);
SELECT CustomerId, AddressKey, COUNT(*) AS Matches FROM dbo.CustomerAddresses
WHERE IsArchived = 0 GROUP BY CustomerId, AddressKey HAVING COUNT(*) > 1;
SELECT CustomerId, COUNT(*) AS Defaults FROM dbo.CustomerAddresses
WHERE IsArchived = 0 AND IsDefault = 1 GROUP BY CustomerId HAVING COUNT(*) > 1;
SELECT name, is_disabled FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.Orders');
SELECT name, is_disabled FROM sys.indexes WHERE object_id IN (OBJECT_ID(N'dbo.Customers'), OBJECT_ID(N'dbo.CustomerAddresses'))
AND name IN (N'IX_Customers_NormalizedPhone', N'UX_CustomerAddresses_ActiveKey', N'UX_CustomerAddresses_ActiveDefault');
```

Compare row counts with the preflight. A local SQL Server migration test was not available in this workspace.
