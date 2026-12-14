# Managed-file retirement and recovery design — Phase 6B

## Exact package evidence

The retained staging artifact for `75dc1158425287f9a7fb56a7bc1d88b2cee497d6`
(Actions run `49343586308`) has 164 managed files and manifest SHA-256
`affe698460392126ab76b43ee77b61825cbc49be76afc0850462f7d6c3cf87ec`.
The reviewed local .NET 11 package for `cabc815056d65dea65d4eb21f358329232f8b4b2`
has 152 managed files and manifest SHA-256
`24ea3abb8ad2a6757960a7bdbdb10d23707a518def10f8b75c3feded0496d705`.
The comparison has 18 additions, 30 removals, 25 changes and 109 unchanged
files. A fresh .NET 9 build differs in six hashes from the retained staging
artifact. The successful Actions run does not prove the current hosted pointer.

## Approval and retained source

An external protected JSON document has exactly these fields: `version` (1),
`environment`, `source_release`, `source_artifact_sha256`, `target_release`,
`target_artifact_sha256`, and `retired_files` (relative path to SHA-256). The
approved map must exactly equal the source managed files absent from the
target. Duplicate JSON keys, unsafe or noncanonical paths, case-insensitive
collisions, protected/unmanaged files, wrong releases, hashes and environments
are rejected. A reverse rollback needs its own approval. A package cannot
authorize its own deletion.

The CLI requires separately retained exact source **and target** packages whenever an
approval is supplied. `recovery_store.retain` copies a validated package into
an immutable environment/release/manifest-named entry. `resolve` verifies its
receipt, manifest, file map and every checksum. The store root must come from
the protected `V2_*_RECOVERY_STORE_ROOT` setting. The protected approval and
planned installation bytes are retained in the target entry by content hash
before application changes. Production retains its
existing pre-release archive as an additional safeguard. An external durable
filesystem/provider and mount or credentials have **not** been selected or
configured. A temporary Actions workspace and its 90-day artifact do not
qualify. Until provisioned, retirement via CLI fails before FTPS.

## Installation

1. Validate target package, live equal `CURRENT`/`HEALTHY` state, approval,
   exact recovery artifact and each proposed retirement file's remote hash.
   Production also verifies every current managed file and its archive.
2. Publish `.anise-v2-plan-<target-release>.json` before application changes.
   It records both release IDs and manifests, complete file maps, retirement
   map and approval checksum. An unresolved plan blocks normal deployment.
3. Keep the existing verified offline marker, staging maintenance confirmation
   and shutdown grace. Upload and download-verify changed/new files. Delete
   only approved files whose live hashes still match, checking absence after
   each deletion.
4. While still offline, hash **all** target managed files and verify every
   retired path absent. Continue through existing state publications, health
   checks and healthy/current pointer updates. Failures keep or restore the
   offline marker. `.pending`/`.previous` state publications require review.

Hosted configuration and persistent data are excluded by managed-path
validation; tests assert representative protected bytes remain unchanged.
FTPS operations are not atomic. An unexpected partial or externally modified
file is never treated as an approved target file.

## Recovery and healthy rollback

Staging recovery validates the exact healthy source artifact and the plan or
failed-release record. It classifies each observed path as source bytes,
target bytes or an allowed absence. A never-uploaded target-only file can be
absent. Present target-only files must hash-match before deletion. Retired and
overwritten source files are restored from exact source bytes, then the full
source map is verified before health and pointer update. Successful recovery
marks the failed release `recovered`; a repeated recovery also verifies that
target-only files remain absent. A lost marker after
a planned install is reinstated and verified before recovery. Unverifiable
bytes or interrupted state renames stop for manual review with the site offline.

Production failed-release rollback uses its verified archive and accepts an
absent never-uploaded target-only file. A separate `rollback_healthy` operation
supports rollback **after a successful release**: reverse approval, exact
previous package/archive, rollback plan, full observed-state check, verified
restore and retirement, health, and healthy/current pointer update. Retries
can resume while pointers agree. An interrupted pointer publication leaves
the marker and requires manual state review.

## Workflow and storage gate

Protected environments must supply approvals and the persistent store root.
The exact current and previous healthy packages for each environment must be
retained independently of routine Actions expiry, with protected approvals
and installation evidence. The local retention/lookup interface is implemented;
the external provider, access policy and restore rehearsal remain required.
No migration-branch workflow is authorized to deploy automatically. The main
production workflow lacks the migration template's DbProbe wiring; reconcile
that divergence before production promotion. Phase 6 identified 84 main-branch
commits outside this migration branch; this phase does not merge them.
The current failed-release recovery workflows still download their 90-day
Actions artifacts. Reconnect these to a provisioned durable store before
relying on recovery after artifact expiry.

## Offline evidence and limits

The original 80 deployment tests remain intact. Added fake-FTPS tests cover
approval, path and artifact validation, combined and removal-only deployment,
partial upload/retirement/restore, unexpected bytes, failed health, state
publication interruption, repeat recovery and healthy rollback. The exact
164-file staging artifact and 152-file .NET 11 package completed an offline
upgrade and reverse rollback with all final hashes checked. Representative
interruptions recovered to exact source bytes. Production engine paths used
fake FTPS and a verified archive with the staging artifact as a **hypothetical**
production source; no actual production bytes were accessed.

Simulated health does not verify Windows, IIS, database or Winserve runtime
compatibility. External durable storage is not configured, so hosted
deployment remains blocked. No hosted file or database was changed.
