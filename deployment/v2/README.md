# POS Deployment V2 — design and activation record

The active staging workflow is `.github/workflows/pos-v2-staging.yml` and uses
this V2 engine. The YAML files in `deployment/v2/workflows/` are templates,
not active GitHub Actions workflows. The assessment below records the original
design decisions; the staging behavior described here reflects the current
engine.

## Assessment of the current system

The repository has seven deployment workflows, about a dozen deployment and
recovery scripts, and two deployment test modules. The staging workflow is the
useful baseline: it builds once, runs checks, validates and hashes a publish
package, uploads with curl explicit-TLS FTPS, downloads each file to verify its
hash, preserves hosted configuration, and stops on interrupted markers. The
existing production release resolves a successful staging run, but its offline
preflight checks source text and configured names; the backup gate is a flag,
the upload precedes a single `/health` request, and successful upload can be
recorded before runtime health. The recent baseline, diagnostic and numbered
rollback workflows exist because the production site and FTPS behavior needed
careful incident-specific recovery. Keep them until a V2 recovery has been
tested and explicitly accepted.

| Component | Decision |
| --- | --- |
| `scripts/build-web-assets.py`, package review and checksum generation | Retain during V2; strip generated `web.config` from the V2 artifact after review. |
| curl explicit TLS, `multicwd`, staging double-slash path, chrooted live path, relative `+RNFR/+RNTO` and `+DELE`, download hash verification | Retain in shared `transport.py`; test exact command behavior. |
| Current staging/production workflows and incident rollback tools | Keep active/available until approved cutover and a successful V2 staging test; retire only by a separate reviewed change. |
| Environment-specific upload and release scripts | Replace with `model.py`, `engine.py`, `transport.py`, `preflight.py`, `cli.py` after cutover. |
| SQL migration checksum review | Retain as offline check; future versioned migration runner needs its own approval and backup implementation. |

## V2 workflow

1. **Staging preparation** runs on a push to `staging`. It builds, tests and
   packages the exact commit, removes generated `web.config`, hashes all
   remaining files, uploads a temporary Actions artifact, retains the exact
   package in a private immutable GitHub Release, and independently downloads
   and verifies it. The summary records the full commit, manifest SHA-256,
   managed file count, package size, run ID, Release tag and integrity result.
   It makes no FTPS or database connection and does not install the package.
2. **Staging deployment** is a separate manual `deploy` dispatch on `staging`.
   Supply the full prepared target commit and manifest SHA-256, successful
   preparation run ID, and expected hosted healthy source commit and manifest.
   The dispatch must target the same staging commit as the prepared package.
   The job verifies the successful preparation run, compares its Actions
   artifact to the independently downloaded immutable Release, and verifies
   the exact source recovery package. The protected staging environment supplies
   any separately reviewed, release-specific retirement approval. The engine
   checks the actual hosted healthy source, then verifies that IIS serves the
   exact `app_offline.htm` body, waits another 30
   seconds before replacing files, then retries `/health` for up to about five
   minutes. `/health` must report both application and database OK. Only then is
   the release marked healthy. A failed install leaves `app_offline.htm` and the
   last healthy pointer intact.
3. **Production** resolves a successful V2 staging deployment run and its unexpired exact
   artifact. A protected environment approval gates the job. The read-only SQL
   probe checks the connected database and mapped schema without starting the
   API. Fresh protected evidence must identify the effective IIS site/config,
   SQL identity, runtime, working secure startup logging, schema compatibility,
   and two distinct retained/restorable application and SQL backups. The engine
   verifies and archives all current managed files before uploading. No SQL is
   changed. No release is called healthy before the retried health response.
4. **Rollback** requires protected production approval, exact failed release
   SHA, and the pre-release application archive. It verifies the archive against
   the last healthy server pointer, verifies failed-release-only files before
   removing them, restores only managed application files, and checks health.
   It never modifies hosted configuration, SQL, customer/order/payment data,
   data-protection keys or runtime data. A database migration is not reversed
   by application rollback.

## Configuration and release state

`Target.validate()` fixes the site URL, FTP account/root and database name for
each environment. The host and password come only from that environment's
protected GitHub secrets. There is no staging fallback for production. The
published artifact contains no `web.config` or `appsettings*`; V2 requires the
hosted `web.config` to exist and leaves it untouched. The FTPS account is
restricted to the approved `wwwroot`; production and staging remain separate
even if Winserve uses the same FTP hostname.

Each release is identified by its 40-character Git commit SHA plus the SHA-256
of `release-manifest.sha256`. The remote `.anise-v2-<sha>.json` records phase and
transition history (`uploaded`, `installed`, `healthy`, `failed`).
`.anise-v2-healthy.json` keeps the last verified healthy release;
`.anise-v2-current.json` identifies the currently approved healthy application.
State publication uses a verified `.pending` upload and same-directory Winserve
rename. Leftover `.pending`, `.previous` or `app_offline.htm` blocks another
normal deployment for recovery review. GitHub artifacts alone are not treated
as installed or healthy release history.

Before any installation plan or offline marker, staging and production compare
the healthy and target manifests. Every newly managed path must be absent in
the corresponding remote directory listing, even if an unmanaged file there
has identical bytes. Case-insensitive source/target changes, remote file and
directory collisions, Windows device names and ambiguous 8.3 aliases fail
closed. Listing errors stop deployment. New paths are checked again just
before upload. Healthy rollback applies the same check when restoring
previously retired files; recovery and rollback verify target-only hashes
again before deletion. No remote directory tree is scanned or unmanaged file
adopted. Resolve collisions outside the deployment before retrying.

Identify a prepared package by its successful preparation run summary and
full `anise-pos-v2-<commit>` artifact name. Copy its exact commit, manifest and
run ID into the manual dispatch; separately verify the actual hosted healthy
source identity and immutable recovery Release. If retirement is needed,
review and supply the source/target bound approval JSON through the protected
staging environment. A proposal in a summary is review evidence, never
authorisation. Source comparison remains provisional until the hosted source
identity is verified. The production resolver requires the successful
`Deploy and verify staging` job and its exact artifact in the same run;
preparation alone cannot qualify for promotion. Previously verified deployment
runs remain eligible while their exact artifact is available.

## Staging IIS shutdown and transfer retries

After uploading and downloading `app_offline.htm` to verify its bytes, staging
polls the site's `/health` URL with a fresh cache-busting query. It accepts
the exact offline-file body even when IIS returns HTTP 503. Polling is bounded
to 12 requests, each with a five-second timeout and five seconds between
requests. A missing or different response stops the deployment and retains
the offline marker for recovery review. A matching response confirms that IIS
is serving maintenance content; it does not prove that the process has exited
or released every DLL. The separate 30-second grace period always follows
confirmation before the first changed file is uploaded.

Verified uploads in both environments make at most five attempts. The four retry waits are
5, 10, 20 and 30 seconds. Only the existing eligible FTPS-operation and
download-hash-verification failures are retried; every successful upload is
still downloaded and hashed. Production logs the name of each changed file
before upload and keeps its existing shutdown behavior and health window.
Staging and staging recovery allow 30
application-health attempts at ten-second intervals after removing the marker.
The health endpoint must still confirm both application and database health.

On 1 December 2026, diagnostic deployment run 46630030319 uploaded every
changed file with the staging application pool stopped, then exhausted the
existing 18 health attempts over 176 seconds. The pool was still stopped at
that point and was restarted for recovery. This explains the failed health
check as the expected result of the diagnostic setup, although the sanitised
workflow log does not expose individual HTTP responses or rule out a separate
startup error. The two earlier DLL transfer failures remain unproven as IIS
locks: curl exits 25 and 13 also leave an FTPS-side fault possible.

## Protected evidence contract

`V2_PRODUCTION_PREFLIGHT_EVIDENCE` is a JSON object supplied through the
protected production environment. It is bound to the exact artifact checksum
and expires after 24 hours. Required fields are:

```json
{
  "checked_at": "2026-11-14T18:00:00Z",
  "environment": "production",
  "site": "https://pos.loveanise.co.uk",
  "ftps_host": "HOST_VERIFIED_IN_WINSERVE",
  "ftps_user": "liveposftp",
  "ftps_root": "/wwwroot",
  "sql_server": "SERVER_RETURNED_BY_READ_ONLY_SQL_PROBE",
  "sql_database": "anisedatabase",
  "artifact_sha256": "64_HEX_CHARACTERS_FROM_PACKAGE_MANIFEST",
  "effective_iis_config_checked": true,
  "sql_readonly_probe_passed": true,
  "schema_compatible": true,
  "runtime_compatible": true,
  "startup_logging_verified": true,
  "pending_sql_migrations": [],
  "backups": {
    "application": {"reference": "PRIVATE_APP_BACKUP_ID", "retained": true, "restorable": true},
    "database": {"reference": "PRIVATE_SQL_BACKUP_ID", "retained": true, "restorable": true}
  }
}
```

These booleans are attestations, not automatic Winserve or backup-provider
checks. Before activation, an authorised operator must verify the **effective**
IIS `web.config`, inherited/site variables and `ConnectionStrings__AniseDatabase`,
read-only SQL login and `DB_NAME()`/`@@SERVERNAME`, .NET runtime, actual stdout
logging location/permissions/retention, and restorable private backups. Do not
place a connection string, password or log contents in this JSON. The workflow
also runs `DbProbe` against SQL with a protected read-only login, verifies its
identity against this evidence, checks that the probe login lacks write access
to mapped tables, and fails on missing mapped columns or the required payment
index. The protected schema attestation must also cover types, constraints,
indexes and migration history; the probe is not a full schema diff. It does
not execute the API's startup SQL.

Startup exception collection remains a hosting-side operation: Winserve must
confirm a private writable log directory outside public `wwwroot`, log rotation
and restricted access; the relevant exception should be attached to a private
incident record, with secrets and customer data redacted. A workflow should
report the log reference and failure phase, never publish raw startup logs.
The unresolved production HTTP 500.30 exception must be investigated separately.

## Migration and activation

V2 does not run SQL migrations. A future integrated runner should keep an
`AniseSchemaMigrations` table with migration ID, immutable checksum, applied UTC
and release ID; compare live schema/history with checked-in migrations; fail on
changed checksums or gaps; apply reviewed pending changes to staging first;
require a fresh restorable SQL backup and explicit production approval; and
separate non-backward-compatible changes into expand/migrate/contract releases.
The release workflow currently rejects nonempty `pending_sql_migrations`.
The application-only rollback must never claim to reverse a migration.

Before any cutover: obtain the Winserve startup exception; verify protected
staging and production host/SQL identities and isolated credentials; confirm
private startup logs and a tested database backup/restore; run all offline
tests and a disposable staging FTPS rename/upload/download/delete test; seed a
V2 baseline from a byte-identical healthy artifact using the explicit `seed`
command; then activate only the staging workflow in a reviewed change. Test
staging failure and recovery with disposable data, verify the website's staging
menu/images/order compatibility, and request explicit approval before replacing
production workflows. The old and V2 staging push workflows must not both be
active during cutover. Keep the historical rollback scripts and backups until
the V2 production rollback has been rehearsed and accepted.

The 90-day GitHub artifacts are an immediate recovery copy, not a durable
backup. Protected evidence must point to separately retained, restorable
application and SQL backups. The current rollback template downloads its archive
from the producing Actions run; before production activation, add and rehearse a
protected retrieval path from the durable application backup store so rollback
still works after Actions artifact expiry. No production deployment, rollback,
SQL mutation, hosting configuration change or V2 workflow activation is part of
this branch.

The V2 transport probe is `python3 -m deployment.v2.cli ftps-probe --environment staging`
with the protected staging FTPS environment and `V2_FTPS_PROBE_APPROVAL=PROBE STAGING FTPS`.
It writes, verifies, renames and deletes one random disposable staging file.
It was not run against Winserve in this development branch.

## Fast staging deployment and recovery

The active staging workflow uses `staging-deploy`. It compares the new artifact
with the last healthy V2 manifest, uploads only changed managed files, and
downloads each upload for verification. It does not download every unchanged
remote file or create a full application archive on each run. The healthy
manifest is therefore the baseline for unchanged files; out-of-band edits to
those files are detected by application health or a separate full verification,
not by the routine deployment. The production `deploy`, `backup`, and `rollback`
paths retain their original full verification and backup behavior.

After an interrupted or unhealthy staging deployment, choose **recover** in the
POS V2 Staging Deploy workflow. Supply the successful V2 staging run ID for the
last healthy release and the failed release's full commit SHA. The workflow
resolves that run, downloads its exact retained artifact, checks it against the
remote healthy manifest, restores managed application files, removes only
verified failed-release additions, and requires healthy `/health` before
restoring the current pointer. Hosted configuration, runtime data and SQL are
untouched. The workflow will refuse recovery if the artifact has expired or
does not match the last healthy state. GitHub retains these artifacts for 90
days; export an exact healthy artifact to a protected location before that
window expires if staging remains unchanged that long. Previous staging
pre-deploy archives remain available for their original retention period.

The fast deploy prints managed/changed/unchanged file counts and aggregate FTPS
call counts and elapsed time for listings, downloads, uploads and commands.
These timings include curl process startup and network time. Health polling is
separate; measure the Actions step duration against the FTPS totals to identify
IIS startup and health delay. No live staging deployment was performed while
preparing this change.

## Managed-file retirement and exact recovery artifacts

The engine still rejects a package that removes managed files unless an
independent, release-specific approval names **exactly** those paths and their
source SHA-256 hashes. The approval also binds environment, current healthy
release/manifest, and target release/manifest. No package can approve its own
deletions. The CLI requires both exact packages in a protected persistent
`V2_STAGING_RECOVERY_STORE_ROOT` or `V2_PRODUCTION_RECOVERY_STORE_ROOT` before
opening FTPS for a retirement. `python3 -m deployment.v2.recovery_store retain`
validates and immutably copies packages into that store; the protected
approval and installation plan are retained by content hash. The engine
records a matching remote plan, verifies each retired file before deletion,
and hashes the complete target inventory while offline.

`staging_recover` and production `rollback` now accept a target-only file that
was never uploaded, while refusing unknown bytes. `staging-rollback` and
`rollback-healthy` restore an exact previous healthy package after a successful
release, using a new reverse retirement approval. Failed or uncertain
transitions leave the offline marker and healthy pointer in a recoverable or
review-required state. See `dotnet11-managed-file-retirement.md` and the
fake-FTPS tests for the approval format and failure cases.

Phase 6C adds the private, immutable GitHub Release provider while keeping the
local persistent store for offline and emergency use. See
`github-recovery-storage.md` for its release format, protected credentials,
workflow gates and remaining live verification. Ordinary 90-day Actions
artifacts and a runner's temporary workspace are not the long-term recovery
store. The exact current and previous healthy artifacts must be retained and
restore-tested before enabling retirement on a hosted site. No production
workflow was activated by this work.
