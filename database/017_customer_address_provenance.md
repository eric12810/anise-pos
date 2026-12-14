# Migration 017 — saved address provenance

`CustomerAddresses` currently has no source field. An order can record its source, but Save address loses that information when the saved address is loaded again. Migration 017 adds nullable `AddressProvenance nvarchar(32)` to `dbo.CustomerAddresses`. Historical rows remain `NULL` and are treated as `Unknown`; this migration does not classify or backfill them.

Apply 015 and 016 first. Before any staging write, verify the SQL session's server and database with a read-only identity query, compare the actual schema, and verify a restorable staging backup. Review the additive script and apply it to staging only after those checks. Do not start the updated API against a database missing this column: its mapped queries require migration 017. No hosted migration is part of Phase 3 local implementation.

The POS records a source only when creating a new saved address. Reusing or editing an existing row keeps its stored source. A `NULL` or unrecognised source is ineligible for directory learning. The migration does not alter the directory, customers, orders or payment records.
