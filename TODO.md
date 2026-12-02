# Anise — POS & Website To-do List

Shared task list for the Anise POS and customer website. This file lives in the Anise POS repository, but tracks work for both projects. Tick tasks off as they are completed.

_Last reviewed: 2 December 2026._

## Recommended work order

1. Resolve the staging deployment blocker, complete customer/address staging and physical-device validation, and obtain production release approval.
2. Establish verified production SQL and file backups; then integrate version-tracked SQL migrations and post-deployment smoke tests.
3. Persist End of Day reports and support historical retrieval, corrections and CSV bookkeeping export.
4. Implement the Stripe shortcut, remaining refund reporting and staff/manager permissions.
5. Add scheduled orders, dish image optimisation and deferred customer management improvements.
6. Plan emergency hosting after the core service and recovery procedures are stable.

This ordering is a suggested priority, not a change to the completion status of unverified tasks. The detailed task requirements below remain authoritative.

## POS

### Future order lifecycle work

- [ ] **End of Day Cancellation and Refund Compatibility** — Exclude unpaid cancelled orders from completed sales; record refunds on their actual transaction dates; preserve historical totals; break down refunds by payment method and platform; include cash refunds in till reconciliation; avoid double-counting marketplace figures; support refunds for prior trading days; distinguish gross sales, refunds and net sales.
- [ ] **Staff Permissions and Manager Approval** — Add configurable staff permissions and optional manager PIN approval for cancellations, full refunds, partial refunds and reopening completed orders, with staff-level audit records.

### Telephone orders and payments

- [ ] **Add “Copy & Open Stripe” button**
  - Keep the existing **Copy Total** button unchanged.
  - Copy the exact payable order total to the iPad clipboard.
  - Open `https://dashboard.stripe.com/` in a new Safari tab or window without replacing the current POS order.
  - Staff can use Safari's **Open in Stripe app** banner, where available; a direct app-opening link has not been verified.
  - Preserve the order when staff return to the POS.
  - **Never automatically mark an order paid** just because Stripe has opened. Staff should confirm the successful payment in Stripe before manually recording it in POS.
  - Test on the shop iPad: clipboard, Safari pop-up behaviour, app banner, returning to POS, cancelled payments and failed payments.

#### Implementation notes

- This is a convenience shortcut for the existing telephone-payment workflow, not a Stripe MOTO API integration.
- Do not collect, store or log customers' card details in Anise POS.

### End-of-day reporting and bookkeeping

- [ ] **Persist end-of-day platform takings and daily closing reports in SQL Server**
  - Replace the current printout-only `sessionStorage` workflow with a server-side saved closing record for each **trading date**. Keep the existing end-of-day preview and print format working.
  - Save the manually entered **gross takings** separately for **Just Eat, Uber Eats, Deliveroo and Other platforms**, alongside a snapshot of the Anise POS order/payment totals used for the closing report. Do not treat net platform payouts as gross sales.
  - Allow authorised staff to retrieve previous closing records by date, view the stored platform breakdown, and **reprint** the report without retyping figures. Add **CSV export** for bookkeeping and future accounting integration.
  - Allow corrections without silently overwriting history: record original and revised values, editor, timestamp and optional reason; use appropriate Owner/Manager permissions and preserve an audit trail.
  - Prevent double-counting: distinguish orders already recorded in POS from externally entered platform totals before calculating **combined takings**. Clearly label POS sales, external sales and totals, and don't add the same order twice.
  - Decide how repeat saves, incomplete days, late adjustments and missing/zero entries behave. Use date-unique closing records or explicit revisions rather than accidental duplicate daily records.
  - Prepare a **staging-only** database migration and tests for saving, refreshing, retrieving, editing, printing, exporting and avoiding double counts. Keep staging and production databases separate; **do not migrate or modify production without explicit approval**.

## Website

_No website-only tasks recorded yet. Add them here as they arise._

## Shared / Infrastructure

### Scheduled orders — post-launch

- [ ] **Design scheduled collection and delivery orders after the current production release**
  - Website: offer ASAP or a later date and time during checkout. Derive available slots from opening hours, preparation time, delivery availability and order cutoffs; validate the selected slot before payment.
  - POS: show the requested fulfilment date and time, clearly distinguish scheduled orders, introduce them into the preparation queue at the appropriate time, and prevent premature ready or dispatched states.
  - Customer communications: include the scheduled date and time in confirmation emails and order status screens.
  - Handle UK daylight saving transitions explicitly, including ambiguous and nonexistent local times. Revalidate availability before accepting payment.
  - Design the flow and review the existing order model before proposing any database changes. Implement and test on staging in both repositories after launch; keep this out of the current production release.

### Deployment safety and recovery

- [ ] **Integrate version-tracked SQL migrations into the POS production release workflow**
  - Detect pending numbered, reviewed SQL migrations and track applied versions/checksums in a dedicated migration-history table; refuse changed scripts, duplicate versions or unexpected schema drift.
  - Validate the exact target database and credentials before any SQL change: production must be `anisedatabase` via a dedicated production migration identity; staging must remain `anisedb`. Never copy live customer, order or payment data to staging.
  - Test migrations against staging first, including repeat/no-op execution, failure recovery and compatibility with both the current live application and the incoming release.
  - Before applying production migrations, require an approved release, a **fresh recoverable production SQL backup verified by a separate backup mechanism**, and an ordering/write freeze when required. Fail closed if any prerequisite cannot be verified; do not rely on a manually set backup flag alone.
  - Apply only approved pending migrations in order with appropriate transaction/rollback handling, run schema and data-integrity postchecks, and **stop application deployment on any migration failure**. Do not silently use startup-time schema changes as a substitute.
  - Separate potentially destructive or non-backward-compatible changes for explicit manual review and a staged expand/migrate/contract plan. Application rollback does not automatically reverse database migrations.
  - Integrate this into the existing protected production release action rather than requiring a separate routine manual SQL step; skip cleanly when no migrations are pending. Keep database access credentials in protected secrets and never print them.
  - Implement **after the current first production release is stable**, not as an untested change to the in-progress release.

- [ ] **Automate pre-deployment backups for the live website and POS**
  - Add a backup step before each production deployment in the relevant GitHub Actions workflows.
  - Retrieve the current live website and POS files over FTPS, keeping their backups separate.
  - Save a timestamped backup with the environment, Git commit and file manifest/checksums, in private storage with an appropriate retention policy.
  - Fail closed: **do not start uploading the new release unless the full backup has completed and passed verification**.
  - Protect secrets and sensitive configuration; encrypt backups when required, restrict access and keep credentials out of logs.
  - Test backup and manual restore procedures on staging before relying on them in production.
  - Document a controlled manual rollback procedure; do not trigger automatic production rollback.

- [ ] **Plan and verify separate production SQL database backups**
  - Confirm a supported database-backup method with the SQL Server hosting provider and which account can perform it.
  - Back up production data independently of the website/POS file backups; document retention, encryption, access and recovery.
  - Test restoring to a separate non-production database, never over the production database during verification.
  - Decide whether database backup verification should be a mandatory deployment gate once implemented.

- [ ] **Add automated post-deployment production smoke tests for website and POS**
  - Integrate checks into both live GitHub Actions workflows after a successful deployment; also allow manual runs.
  - Verify HTTPS, expected pages, essential CSS/JS assets, safe read-only APIs, menu data and representative dish images.
  - Use a real browser test (for example Playwright) to detect JavaScript errors, CORS problems, broken image loads and accidental staging API/image URLs on production.
  - Check POS login-page availability and, where appropriate, a restricted, read-only application/database health endpoint.
  - Where feasible, confirm the live build/release marker matches the commit just deployed.
  - Apply sensible timeouts, retries and clear diagnostics; mark smoke-test failures in GitHub Actions and retain logs.
  - **Never create live orders, initiate payments, change stock, or write to production data as part of smoke tests.**
  - Validate tests on staging first; report production failures without automatically redeploying or rolling back.

### Emergency hosting and business continuity

- [ ] **Prepare a Mac-based emergency hosting setup for Anise website and POS**
  - Treat this as a future project **after the core live POS is stable**; first document and test a manual recovery plan, not automatic failover.
  - Establish how to run the customer website, .NET POS/API and any IIS-dependent components from the Mac (or an appropriately configured Windows/Linux VM), without using staging as a substitute for production.
  - Assess Cloudflare Tunnel or another secure reverse proxy, independent DNS/traffic routing, HTTPS, internet connectivity, and a controlled manual cutover of the website and POS domains. Do not expose a development server directly to the public internet.
  - Design a separate **production-safe emergency SQL database** with off-host backups and a tested restoration/replication strategy. Never point public ordering to the staging database or copy production customer, order or payment data into staging.
  - Define safe outage operation: prevent split-brain ordering; handle unique order IDs, payment callbacks, refunds, customer data, local receipt printing and order acknowledgement without duplicates.
  - Provide clear activation, health checks, monitoring, customer-facing fallback messaging (including telephone ordering), and recovery/failback steps with reconciliation of emergency orders into production **exactly once**.
  - Test host outage, database outage, shop internet failure, recovery, duplicate prevention and restoration in an isolated environment before any live use.
  - Document operational limitations: the Mac must remain powered on; shop-local POS operation may still work without internet, but public website ordering and externally processed card payments require working connectivity and available providers.
  - **Do not switch production DNS, connect to or modify production databases, or deploy an emergency server publicly without explicit approval.**

### Dish image optimisation

- [ ] **Automatically generate and store two optimised image versions for each POS dish**
  - Let staff upload **one** original photograph through POS Menu Management; accept the existing supported JPEG, PNG and WebP formats (currently up to 5 MB).
  - Automatically produce an approximately **800 × 800 px main image** (target **100–150 KB**) and **400 × 400 px thumbnail** (target **30–70 KB**), preferably as WebP. Preserve aspect ratio and avoid unintended cropping; treat file-size targets as guidance, not hard limits.
  - Store both versions as binary data in SQL Server, associated with the same ProductId. Plan a safe schema change from the existing single-image `ProductImages` record.
  - Serve thumbnails to POS and website menu cards, and main images to larger previews/details. Keep existing API clients and existing dish images working during migration.
  - Replace both versions atomically when a photo is updated; use versioned URLs or equivalent cache invalidation so customers see the new photo without repeated unnecessary downloads.
  - Decide whether to retain original high-resolution uploads separately for future reuse, rather than silently discarding them during conversion.
  - Check image quality, mobile loading performance, database growth, and backup/restore coverage. Test with staging POS and staging website only before proposing a production migration.

### Customer and address management — current release (high priority)

#### Remaining release tasks

- [ ] **Resolve the staging FTPS deployment and recovery blocker.** The Save address refinement passed local and CI checks, but deployments failed on `AnisePOS.Api.dll` and recovery restored the last healthy artifact. On 1 December the user reported that stopping the application pool allowed file uploads to complete, but the deployment then failed its health check and recovery was underway. Verify the latest recovery result and the exact deployed commit; investigate controlled application-pool restart and health-check timing without weakening release safeguards. Do not treat successful upload alone as a successful deployment.
- [ ] **Deploy and verify the Save address refinement on staging.** Confirm the “Address line 2” label and saving an unnamed customer with a valid complete phone number, postcode and address line 1. No additional database migration is required for this refinement.
- [ ] **Complete authenticated staging integration and browser checks.** Verify POS and website customer/address matching, shared phone numbers, multiple addresses, postcode/street suggestions, manual and Google Places fallback, route/delivery charges, Settings and Menu manager flows, permissions, and website cash/Stripe orders. Review Google Routes/Places agreement and network behaviour. Verify continuous hosted Stripe reconciliation and IIS keepalive; recheck refunds and End of Day.
- [ ] **Complete physical iPad and shop hardware checks.** Test Safari and the installed POS web app, menu/category loading, phone/postcode suggestions, customer management and Settings layout, direct links/Back behaviour, actual receipt and End of Day printing, caller ID, order notifications, and payment lifecycle.
- [ ] **Prepare and release customer/address management to production after staging sign-off.** Review the exact release commit, migration prerequisites and verified recoverable backup, then obtain explicit production approval. Verify production smoke checks after the release; do not assume staging migrations 015 and 016 have been applied to production.

#### Completed implementation and staging milestones

- [x] Phase 2: customer/address schema foundation; migration 015 applied to staging on 30 November.
- [x] Phase 3: transactional automatic POS customer/address association and manual address reuse.
- [x] Phase 4: saved-address lookup, explicit profile selection for shared phone numbers and preserved order snapshots.
- [x] Phase 5: website cash and Stripe customer association implemented and locally tested, including payment failure, duplicate webhook handling, recovery, database failure/retry, refunds and End of Day. Hosted and shop checks remain under release verification above.
- [x] Phase 6: Customers management interface, search, profiles, contact and address correction, archive/default controls and order history implemented and locally tested.
- [x] Phase 7: postcode/street directory implemented and locally tested; migration 016 applied to verified staging `anisedb` on 1 December.
- [x] Phase 7: POS form, navigation, Settings and embedded Menu manager refinements implemented and locally tested.
- [x] Phase 7: initial staging deployment and HTTPS/menu health checks passed; stale menu-link JavaScript issue fixed and deployed. Physical iPad confirmation remains open.

#### Deferred customer management improvements

- [ ] **Phase 6B — audited customer profile merge.** Design a management-only transactional merge with conflict preview and durable audit before reassociating records. Review data retention, access, correction and erasure; current edit/archive events are application logs, not a permanent audit ledger. Consider Google Places autocomplete in the management address form if needed.

<details>
<summary>Historical implementation and testing notes through 1 December 2026 (preserved for reference)</summary>

The following entries preserve earlier recorded statuses and requirements. The current actionable checklist above supersedes their historical checkboxes. Local test results do not constitute production release approval.

- **Previously tracked:** Phase 7 local postcode and street directory on `feature/customer-address-management`: additive migration 016, order provenance, eligible post-commit learning, authenticated lookup, manager correction/suppression and audit, lazy Google Places fallback, and process-local usage counters are implemented locally. On 30 November, migration 016 applied to the verified `testingrestoredb` after a rolled-back dry run; direct SQL confirmed the new table was empty and the unique/lookup indexes exist. Synthetic API orders verified POS and website cash learning, repeat-order counts, exclusion of Google/local/unknown sources, collection and failed-order exclusion, suppression, manager audit, role checks, and concurrent uniqueness. Two locally signed synthetic paid Stripe webhook deliveries returned HTTP 200 and direct SQL showed one completed checkout, one paid order, one payment, and one directory row with confirmation count 1; the reconciliation worker uses the same fulfillment method but was not run against Stripe. The local Safari POS screen displayed a postcode match and filled Address Line 2 after selection; its manager screen showed lookup and selection counters. The 11-inch iPad landscape preset kept the address form usable. All synthetic streets were suppressed after testing. Release publish, offline checks, 17 POS JavaScript tests, and 2 website JavaScript tests passed. On 1 December, two recent local delivery orders with the same seven-digit number were confirmed to have no linked customer or saved address; POS now explains that a complete phone number is required for reuse and converts pasted +44 numbers to the UK 0 form. See `database/016_postcode_streets.md`. On 1 December, the user confirmed a restorable staging backup and authorised migration 016. The deployed staging web.config identified anisedb; independent read-only SQL queries confirmed staging anisedb and separate production anisedatabase. Migration 016 completed on staging with a database-name guard; postchecks found the nullable order provenance column, both new empty tables, all three indexes, and no open transaction. The staging POS application was then deployed at e4357c9; basic HTTPS smoke checks passed. Authenticated POS/website workflows, browser network behaviour, Google Routes and agreement review, physical iPad/installed web app, notifications, and printer checks remain. Production was untouched.

- **Previously tracked:** Phase 7 staging iPad menu follow-up (1 December 2026): the POS menu loader referenced a Settings link ID removed by shared navigation, causing a JavaScript error before categories and dishes loaded. Removed the stale lookup and added a regression test for staff and menu loading without that ID. All 28 POS JavaScript tests and staging deployment workflow 46569585417 passed. The served staging POS page has the fix, health reports `ok`, and `/api/menu` returns 15 categories and 91 dishes. Confirm the result on the physical iPad; production remains untouched.

- **Previously tracked:** Phase 7 Save address refinement (1 December 2026): the POS label now reads “Address line 2”; the manual Save address action accepts a blank name while still requiring a complete phone, postcode and address line 1. The API permits unnamed customer profiles using existing nullable name fields. All 29 POS JavaScript tests and .NET checks passed locally and in CI. Staging deployments d933b23 and 8a73ee8 both stopped on the first changed file, `AnisePOS.Api.dll`, after three FTPS attempts (curl exits 25 and 13 respectively). Guarded recovery runs 46572441386 and 46576372019 each restored the exact last healthy artifact from run 46569585417; staging `/health` is `ok` and the live page still has the old label. Test the suspected IIS file lock by stopping only the staging application pool before a fresh release ID, then starting it immediately after `app_offline.htm` disappears and before the health-check window expires. Keep the deployment engine and release safeguards unchanged until the diagnostic result is known. No database migration is required.

- **Recorded as completed:** Phase 7 POS form refinements on `feature/customer-address-management` (1 December 2026): saved addresses and known streets now use floating, scrollable suggestions anchored to Phone and Postcode. The last-used address remains selected automatically; switching addresses or starting a new one clears stale route and delivery charge state. Map shares the Postcode field height; Search Google and Save address sit beneath it on the right. Empty status rows no longer consume space. The local POS served the updated HTML, and focused synthetic UI tests plus the full POS JavaScript suite passed. Live signed-in browser, iPad Safari/installed web app, Google widget alignment, and dedicated test-database interaction checks remain for release verification because browser access was unavailable in this session. No backend, schema, hosted database, website, or deployment change was made.

- **Recorded as completed:** Phase 7 Settings and navigation organisation (1 December 2026): all shared POS headers show POS, Order queue, Order history, Customers, Settings. Staff and Reports now use their existing management and reporting logic inside Settings; Menu manager initially remained a dedicated page with a Settings return link. Old Staff and Reports URLs redirect to the Settings sections. Owner-only Staff and Owner/Manager Reports/Menu visibility match the existing API policies. Sections initialise on first visit, and the End of Day calculation and print code was left intact. Local signed-in Safari verified all Settings sections, Menu manager navigation, the End of Day dialog, refresh and browser Back; 27 POS JavaScript tests passed. Still verify the updated layout on a physical iPad in Safari and the installed POS web app, plus live caller/order notifications and an actual End of Day printer output before release. No push, deployment, or hosted database change was made.

- **Recorded as completed:** Phase 7 Menu manager Settings follow-up (1 December 2026): Menu manager now opens inside POS Settings using the existing forms, rendering and menu APIs. The script and styles are scoped to its section and initialise once on first visit; the former `/menu-admin.html` URL redirects to `#menu-manager` without adding a browser history entry. Owner/Manager visibility and the existing `ManageMenu` API policy remain. Local signed-in Safari showed the menu forms and loaded category/product data; 27 POS JavaScript tests passed. Physical iPad and installed web app layout, menu edits, and direct-link browser Back behaviour still need hands-on release checks. No push, deployment, or hosted database change was made.

- **Previously tracked:** Phase 7 staging release validation (1 December 2026): the user confirmed a restorable staging database backup; migration 016 applied to verified anisedb and passed schema/empty-table postchecks. Commit e4357c9 was pushed to the staging branch. POS V2 Staging Deploy run 46567237844 completed successfully: exact-commit checkout, .NET restore/build/application checks, 27 POS JavaScript tests, 72 deployment safeguards, migration preflight, Release publish, asset and package validation, guarded FTPS install, and workflow health verification passed. A separate live HTTPS check returned database ok from /health and HTTP 200 from /api/menu and /staff-login.html. Still verify signed-in customer/address and Settings flows, POS/website integration, browser network behaviour, physical iPad Safari and installed web app layout, caller/order notifications, and an actual End of Day print. No production push, deployment, or database change was made.

- **Recorded as completed:** Phase 6 Customers management on `feature/customer-address-management`: local implementation adds authenticated, paginated search and statistics, customer profiles, contact correction, manual creation, address editing/archive/default controls, linked order history and duplicate comparison. Owner/Manager can view spending and archive profiles; Cashier can correct contacts and addresses. Qualifying frequency counts placed, non-cancelled orders with a valid cash or confirmed payment, including fully refunded orders; net spending subtracts completed refunds. New customer means first qualifying order this calendar month in the business timezone; inactive means no qualifying order in 90 days. A connected read-only SQL session confirmed `testingrestoredb`; synthetic API tests verified writes, refunds, archiving, shared phones, concurrency and record cleanup. No new migration or hosted database change was made. iPad landscape visual verification remains outstanding.
- **Previously tracked:** Phase 6B: design a transactional, management-only merge with conflict preview and durable audit record before allowing reassociation. Review data retention, access, correction and erasure processes; current edit/archive events are application logs, not a permanent audit ledger. Reuse Google Places in the management address form if staff need autocomplete; manual entry is available. Check iPad landscape in signed-in Safari and run staged integration, printer, caller ID and payment lifecycle checks before release.

- **Recorded as completed:** Phase 2 source foundation on `feature/customer-address-management`: optional canonical customer phone, address comparison key, archive metadata, active-address/default constraints, nullable order address reference and independent delivery-instructions snapshot.
- **Recorded as completed:** Apply migration 015 to verified staging `anisedb` after backup restore confirmation and conflict review (30 November 2026). Postchecks found all nine new columns, the persisted address key, three enabled indexes, the check constraint and order foreign key; customer, address and order counts were unchanged. Staging POS restarted and `/api/menu` responded.
- **Previously tracked:** Test POS and website customer/address integration, hosted recovery, printer delivery and notifications on staging after the code release.
- **Recorded as completed:** Phase 3 automatic POS association on `feature/customer-address-management`: server-side customer and address matching, transactional order association, manual Save address reuse, and latest-address lookup. Verified with synthetic POS orders and record-level checks in isolated `testingrestoredb` on 24 November 2026; staging integration and migration 015 remain separate release work.
- **Recorded as completed:** Phase 4 local implementation: POS staff lookup returns active saved addresses and explicit profile choices for shared numbers; order creation validates selected IDs and preserves snapshots. The compact saved-address selector and separate delivery instructions were verified in signed-in Safari on localhost. Synthetic API orders, negative ID checks and read-only relationship/snapshot checks passed in `testingrestoredb` on 24 November 2026. Build and 11 browser-source tests pass. Live caller ID, rapid lookup races, iPad Safari and installed-web-app checks remain before staging release. Dedicated Customers management is tracked as Phase 6.
- **Previously tracked:** Phase 5 in progress on `feature/customer-address-management`: website cash and paid Stripe fulfilment now call the shared customer service inside their order transactions. Guest matching requires an exact normalised name plus matching email or active delivery address; ambiguous phone matches leave the order unassociated. On 28 November 2026, synthetic `testingrestoredb` checks passed for cash collection/delivery, same-address formatting, a second flat, returning collection, conflicting recipient, concurrent duplicate cash submissions, and one paid Stripe delivery. Database checks confirmed one shared customer, two distinct saved flats, one default address, an unassociated conflicting recipient, one order/payment for concurrent cash submissions, and no customer/order for an unpaid Stripe session. Unauthenticated address lookup returned 401. POS checks, API build, 11 POS browser-source tests, 2 website JavaScript tests, and 72/27 POS/website deployment tests passed. Still unverified: authenticated POS cross-channel flows, archived records, failed-payment and duplicate/delayed webhook end-to-end cases, worker recovery (local Development disables it; the earlier paid test checkout was deliberately left pending at user request), forced database failure/retry, and live printer/notification behaviour. Local follow-up and explicitly deferred checks are recorded below; finish staging verification after deployment.
  - 30 November local follow-up on `testingrestoredb`: signed-in POS showed the website cash and paid Stripe orders and found the website customer's two saved flats. A POS delivery order reused the website customer's exact customer and address IDs. A website delivery order reused a staff-created customer and address after formatting changes. Archiving a synthetic customer excluded it from a later website match while preserving the historical order link; archiving a synthetic address kept it archived and the later website delivery order retained its address snapshot without a saved-address link. With two active profiles sharing one phone, the website linked the exact returning customer by email, while another name and a conflicting email were accepted as unassociated orders. SQL checks verified these associations and the test database identity. The POS order's printing was not confirmed. Remaining live gaps: failed Stripe payment, duplicate/delayed webhook, recovery worker, forced database failure/retry, printer/notification delivery, and refund/End of Day regression. The earlier paid checkout remains untouched at user request.
  - 30 November continuation: three locally signed paid Stripe webhook replays (two `checkout.session.completed`, one `checkout.session.async_payment_succeeded`) for completed synthetic order 508356 returned HTTP 200. SQL on `testingrestoredb` still showed exactly one completed checkout, one order and one Stripe payment. POS offline checks passed again, including webhook validation, refund and End of Day calculations; the API build passed with no warnings or errors. All 11 POS and 2 website Node test files passed again. Remaining live gaps: failed Stripe payment, a delayed first-time paid webhook, recovery worker, forced database failure/retry, actual printer/notification delivery, and live refund/End of Day regression. The earlier pending paid checkout remains untouched at user request.
  - 30 November failed Stripe test: new synthetic £22.50 collection checkout `658acc17-7d1b-4d0c-81e5-1062e44c4dab` used Stripe's generic-decline test card in its Sandbox checkout. Stripe displayed “Your card was declined. Try another card.” The local `stripe-return` check reported `open` and the public order-status endpoint returned HTTP 202. SQL on `testingrestoredb` showed one incomplete checkout and zero orders, payments, customer profiles or saved addresses for the synthetic phone after the decline. The checkout remains open for retry; no successful payment was attempted. The earlier pending paid checkout remains untouched.
  - 30 November replay retest: signed duplicate `checkout.session.completed` and `checkout.session.async_payment_succeeded` events for completed test order 508356 returned HTTP 200; a signed event with a mismatched amount returned HTTP 409. SQL still showed one completed checkout, one order and one Stripe payment. Offline checks for direct Stripe reconciliation identity and webhook validation passed. A live recovery-worker test remains outstanding: the current Development run does not register the worker, and enabling it on `testingrestoredb` would inspect older pending checkouts, including one the user asked to leave untouched.
  - 30 November recovery follow-up, after the user authorized including the older paid checkout: a dedicated one-shot harness invoked the actual reconciliation worker pass against verified `testingrestoredb` with Stripe test settings. Of eight pending candidates, Stripe reported only the authorized older checkout as paid; seven were unpaid. The worker completed that checkout as order 944707, linked a customer, and recorded one Stripe payment. The seven unpaid checkouts remained incomplete. A signed `checkout.session.completed` replay for order 944707 returned HTTP 200; SQL afterward confirmed exactly one completed checkout, one order, and one Stripe payment. The public order-status endpoint returned HTTP 404 for this older checkout because its 24-hour lookup window had elapsed; this does not reverse the database recovery. The test exercised one worker pass, not continuous hosted scheduling or IIS keepalive. No production endpoint or database was changed.
  - 30 November forced database connection failure/retry: created a fresh £7.50 collection checkout on `testingrestoredb`; Stripe confirmed its test session was paid. With the local webhook listener paused, a dedicated harness invoked the actual paid-session fulfilment method first with an intentionally unreachable SQL Server address, then with the verified `testingrestoredb` connection. The first attempt failed to connect and left the checkout incomplete with no Stripe payment or order. The healthy retry completed order 730735; a duplicate retry left exactly one completed checkout, one order and one Stripe payment. The public order-status endpoint returned HTTP 200 with `Placed`. The local Stripe listener was resumed. This simulates a connection failure in the fulfilment path; it does not take down the SQL Server service or verify continuous hosted retries.
  - 30 November live Stripe test refund and End of Day check: at the user's request, printer and notification delivery checks are deferred until staging. In the signed-in local POS, today's End of Day preview showed Website Card £15.00 before declining synthetic paid order 730735 (£7.50). The queue's decline flow reported success; Stripe test mode confirmed the £7.50 charge was fully refunded. SQL on `testingrestoredb` showed the order cancelled, payment refunded, and exactly one completed £7.50 refund. The sales report's refund total increased from £51.00 to £58.50, and the End of Day preview's Website Card net amount fell to £7.50. No production payment or database was changed. Continuous hosted recovery and staging printer/notification delivery remain separate checks.
  - 30 November hosted scheduling check before staging: a dedicated .NET Generic Host registered the real `WebsiteStripeReconciliationWorker` under a Staging environment against verified `testingrestoredb`. Its Stripe HTTP client returned only synthetic unpaid responses so the scheduling test could not create or refund orders. A database command interceptor observed two reconciliation selection queries 120.3 seconds apart; the host then stopped cleanly. The database still contained eight incomplete test checkouts, seven with a recent reconciliation check, and no order for the declined-card test phone. This verifies the worker's recurring two-minute loop when hosted; Winserve/IIS keepalive and staging environment settings still require verification on staging. No production site, payment or database was changed.

- **Previously tracked:** **Improve customer/address storage and local postcode lookup after POS and website launch**
  - Review existing customer and address tables; prefer dedicated tables within each environment's existing SQL Server database unless a separate database is genuinely necessary.
  - Build a postcode-to-street directory from independently confirmed customer-provided address information, without storing personal customer details in the shared directory.
  - When staff enter a postcode, check locally known streets and suggest them alongside Google Places. A postcode may cover multiple streets or buildings: never silently assume one street is correct.
  - Preserve manual address entry and corrections for missing or inaccurate Google results; save confirmed details for future lookups.
  - Consider secure, verified customer-address reuse across POS and website through the POS API; never expose records solely from an unverified phone-number match.
  - Isolate staging and production databases and data. Never copy live customer, order or payment records to staging.
  - Plan schema migrations and tests on staging first; do not modify production databases without explicit approval.

</details>

### Other improvements

_Add new shared tasks here as they arise; place POS-only and Website-only tasks in their respective sections._
