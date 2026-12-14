# Private GitHub Release recovery storage — Phase 6C

## Repository and scope

`eric12810/anise-pos-recovery` was verified private on 14 December 2026 and
contains a documentation-only `main` branch. Immutable Releases were enabled
and verified through GitHub's repository API. It has no deployment workflows.
This store holds application packages only. It must never hold SQL backups,
customer or payment records, hosted settings, keys or credentials.

Each package Release tag is
`<staging|production>-<original-POS-commit>-<manifest-SHA256>`. Staging and
production identities are distinct. The original POS commit is recorded in
`release-metadata.json`; the recovery repository tag itself points to that
repository's documentation commit. `application.zip` contains the exact V2
managed package and checksum manifest. For the retained .NET 9 staging source,
it is the original Actions archive byte for byte, with its SHA-256 checked
before upload. `manifest.json` records every managed
path and hash. `checksums.sha256` covers the other three assets. GitHub's own
asset digest is checked when present.

The client creates a **draft** Release, uploads all four assets, downloads and
verifies them, and publishes only after all checks pass. It then resolves the
published immutable Release once more. Existing matching Releases are verified
and reused. A conflicting Release, incomplete draft, missing asset, nonprivate
repository, untrusted path, unexpected redirect, or unavailable API stops the
operation. Nothing is overwritten automatically. An interrupted draft needs
manual inspection; it is never silently continued or deleted.

Approval and installation plan bytes are stored in separate immutable evidence
Releases named `evidence-<environment>-<target-commit>-<kind>-<SHA256>`, because
an immutable application Release cannot accept later assets. No automatic
release or evidence deletion exists. Retain all verified releases throughout
the migration. A later retention policy must keep both current and previous
healthy releases for both environments, any release referenced by a pending
plan, and the final healthy .NET 9 release until rollback is retired. Deletion
requires a separate review and approval.

## Credentials and workflow gates

The POS repository's ordinary `GITHUB_TOKEN` has no assumed access to the
separate private recovery repository. Protected staging and production
environments must provide:

- `V2_RECOVERY_WRITE_TOKEN`: GitHub App installation token or fine-grained
  token restricted to `eric12810/anise-pos-recovery`, Contents **write**.
- `V2_RECOVERY_READ_TOKEN`: separate restricted token, Contents **read**.

Do not use a broad classic PAT. Neither token is passed to untrusted pull
requests or the migration validation job. The recovery client prints only safe
status categories, never credentials or response bodies. If GitHub App tokens
are used, generate short-lived installation tokens within the protected job;
the environment variable names above remain the client interface.

The active staging workflow retains and verifies the exact target Release
before FTPS. Its recovery and healthy rollback operations download by full
commit and manifest, without the original Actions artifact. The CLI checks
the target Release before any deployment FTPS operation and, for managed-file
retirement, verifies both current and target Releases plus independent
approval/evidence. The production release and rollback YAML files remain
**templates**, not active production workflows. They preserve the existing
protected environment, preflight, SQL probe, application archive and approval
gates while adding Release retention and retrieval.

The migration branch's preservation workflow resolves the original successful
staging run `49343586308`, requires source commit
`75dc1158425287f9a7fb56a7bc1d88b2cee497d6`, requires manifest
`affe698460392126ab76b43ee77b61825cbc49be76afc0850462f7d6c3cf87ec`,
uploads that exact Actions archive to a **staging** Release, and downloads it
again. This is storage only: no Winserve, FTPS, health endpoint or database
connection. Its protected staging read/write credentials must be provisioned
before it can pass. The GitHub Release remains a candidate recovery artifact
until the actual hosted healthy pointer is checked in a later staging preflight.
The workflow's separate offline rehearsal job starts on a fresh runner with
no original Actions artifact. It retrieves the Release with the read token,
builds the current .NET 11 package, and uses fake FTPS to verify upgrade,
interrupted recovery, reverse rollback, full file hashes and protected files.
Its simulated health check does not establish IIS or Windows compatibility.
The retained Actions ZIP itself has SHA-256
`fd473a7808bf3958537ca6a0bf36ae752c1752e6392c278e75d2aae4684643ec`;
its extracted package has 164 managed files. Existing
`pos-v2-production-before-*` Actions archives are candidate historical
production backups, not verified live production recovery packages.

## Trust and limits

An archive and its adjacent checksum file alone do not establish the correct
recovery target. The caller supplies the independently established environment,
full source commit and manifest checksum from the V2 state or successful
staging run. The client checks these against the Release tag, metadata,
downloaded archive and every managed file. Production material is not inferred
from a staging package. A rebuilt .NET 9 package cannot replace the retained
staging artifact.

GitHub Releases outlive routine 90-day Actions artifact retention, but both
services depend on GitHub. This design does not protect against a GitHub-wide
outage, loss of the account, or removal of repository access. Production still
requires its separately retained restorable application and SQL backups.

The current migration branch is five commits ahead and 84 behind `origin/main`
at the Phase 6C review. Main's active production workflow lacks the migration
template's live DbProbe step and uses different preflight arguments. Reconcile
these workflows in a separate reviewed change before any production cutover;
this phase does not merge main.
