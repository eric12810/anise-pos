# 016 — Local postcode and street directory

Apply after `015_customer_address_foundation.sql`. This is an additive SQL Server migration. It creates an empty `PostcodeStreets` directory and an administrative audit table, and adds nullable `Orders.AddressProvenance`. It does not copy old orders or saved addresses. Apply separately to each environment only after verifying the connected database identity and a restorable backup. The staging application was separately authorised on 1 December 2026; production remains unapproved.

## Staging application — 1 December 2026

The user confirmed that the staging backup was restorable and authorised migration 016 through the open staging SQL connection. The SolidCP staging site root was `\pos-staging.loveanise.co.uk\wwwroot`; its deployed `web.config` identified `mssqluk20.prosql.net` / `anisedb`. The production site's deployed `web.config` separately identified `mssqluk20.prosql.net` / `anisedatabase`. Independent read-only SQL queries returned `anisedb` and `anisedatabase` for the staging and production connections respectively, both on server `emerald`. Before the write, staging had the 015 customer/address columns, no `AddressProvenance` column and neither 016 table. Inherited IIS/environment overrides were not independently visible in SolidCP.

The SQL editor executed the exact migration script with an additional `DB_NAME() = N'anisedb'` guard. It reported “Commands completed successfully.” Postchecks found nullable `Orders.AddressProvenance` as `nvarchar(32)`, both new tables, the unique directory key index, the directory lookup index and the audit lookup index. Both new tables had zero rows and `@@TRANCOUNT` was zero. No application deployment or production write was performed. The hosting environment and database mapping must be checked again before any later deployment or database change.

## Verification SQL

Before migration, run in a read-only session against the intended database:

```sql
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName;
SELECT OBJECT_ID(N'dbo.Orders', N'U') AS OrdersTable,
       OBJECT_ID(N'dbo.PostcodeStreets', N'U') AS ExistingDirectory;
SELECT COL_LENGTH(N'dbo.Orders', N'AddressProvenance') AS ExistingProvenanceLength;
```

Check that `Orders` exists and the result identifies the dedicated test database. Before migration, take a restorable backup of that test database. Run `016_postcode_streets.sql` with `sqlcmd -b` or a SQL editor that stops on errors. It is safe to rerun after a fully successful application, but it is not a replacement for a backup.

After migration:

```sql
SELECT COL_LENGTH(N'dbo.Orders', N'AddressProvenance') AS ProvenanceLength;
SELECT name, is_unique FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PostcodeStreets');
SELECT COUNT(*) AS DirectoryRows FROM dbo.PostcodeStreets;
SELECT COUNT(*) AS AuditRows FROM dbo.PostcodeStreetAudits;
```

The new tables should have zero rows immediately after migration. `UX_PostcodeStreets_Key` must be unique; `IX_PostcodeStreets_Lookup` supports exact postcode lookup. Production startup checks mapped columns, so apply the migration before deploying code there.

## Source and confirmation rules

`TelephoneManual` and `WebsiteManual` are the only order provenance values eligible for automatic learning. POS Google Places selections and later edits stay `GooglePlaces`. Local suggestions stay `LocalSuggestion`, including later edits. Previously saved addresses stay `SavedAddress`; old orders and unknown sources remain ineligible. Selecting “+ New delivery address” starts a new manual entry. The public website currently uses typed address fields and no Places widget; its cash orders and new Stripe checkout snapshots record `WebsiteManual`. Older Stripe snapshots lack this marker and cannot backfill the directory.

The server accepts only a complete UK postcode and a separate street in Address Line 2. It rejects missing streets, likely flat or unit labels, controls, house-number-leading streets, and excessive length. This is structural validation, not proof that a postcode or street exists. A unique `(NormalizedPostcode, NormalizedStreetName)` index and key-range lock protect concurrent insertion. Automatic first observation sets `ConfirmationCount` to 1. Further orders update the last observation time without incrementing the count: the system cannot prove independent people without collecting more personal data. Suppressed rows remain suppressed until a manager restores them. Manual additions require an independently verified source and are audited; corrections and suppression are audited too.

Directory rows contain no customer, order, telephone, email, house number, delivery instruction, coordinate, route, or Places payload. Only authenticated staff can look up streets; only Owner and Manager can list or modify the directory. A very rare postcode and street can still suggest an individual address, so directory listings and stats stay management only.

## Google Maps and API use

The POS now starts with a plain postcode field and queries the local directory after a complete postcode. The Google Places widget loads only on explicit “Search with Google Places”. Selecting a local street avoids a Places Autocomplete session and Place Details request for that selection. The existing Google Routes request remains necessary to calculate a driving route from the complete address. Opening its map still loads Maps JavaScript. The website checkout flow is unchanged and continues its existing postcode-based eligibility check. The directory does not cache route results or Google content. `PostcodeDirectory:Enabled=false` disables local lookup and learning while keeping manual entry and Google available.

Google's [Places policies](https://developers.google.com/maps/documentation/places/web-service/policies), [Maps JavaScript policies](https://developers.google.com/maps/documentation/javascript/policies), and [service terms](https://cloud.google.com/maps-platform/terms/maps-service-terms) generally restrict storing or indexing Maps content, including addresses. Before production deployment, confirm with the business's legal or Google account contact that independently typed customer street and postcode information may be retained in this directory and that the POS attribution, privacy policy, and Terms of Use satisfy the applicable agreement. Do not seed the directory from Google responses.

## Operational limits

The management page shows active postcode and street counts, recent new rows, and suppressed rows. Lookup, match, local selection, and Google fallback counters are anonymous in-memory process counters. They reset on application restart and are not billing evidence. The lookup and selection rates are indicative only because the browser reuses a lookup for the same postcode. No exact cost saving is claimed. Directory learning uses a separate database scope after order commit, with a two-second timeout; failed learning never rolls back a successful order. A replayed website cash request or paid Stripe webhook can retry missed learning without creating a second order or increasing the confirmation count.

Browser network inspection and remaining hands-on iPad checks must pass before calling Phase 7 complete. Do not deploy or push this work until separately approved.
