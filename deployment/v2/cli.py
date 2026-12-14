"""V2 command line entry point; no deployment workflow invokes it until activation."""
import argparse
import os
from pathlib import Path
import sys
import tempfile

from .engine import backup_current, deploy, rollback, rollback_healthy, seed, disposable_ftps_probe, staging_deploy, staging_recover
from .model import Target, package, strict_json
from .preflight import validate_evidence
from .recovery_store import resolve as resolve_recovery_artifact, retain_evidence
from .github_recovery_store import GitHubRecoveryStore
from .transport import CurlFTPS


def target_from_env(name):
    prefix = "V2_" + name.upper() + "_"
    return Target(name, os.environ.get(prefix + "FTPS_HOST", ""), os.environ.get(prefix + "FTPS_USER", ""),
                  os.environ.get(prefix + "FTPS_ROOT", ""), os.environ.get(prefix + "SITE_URL", ""),
                  os.environ.get(prefix + "DATABASE", ""))


def protected_recovery_path(environment, approval, *, previous=False):
    """Require an exact package in a separately provisioned persistent store."""
    data = strict_json(approval)
    side = "target" if previous else "source"
    if data.get("environment") != environment:
        raise ValueError("Retirement approval environment differs")
    if os.environ.get("V2_RECOVERY_STORE_PROVIDER") == "github":
        paths = {}
        for name in ("source", "target"):
            paths[name] = github_recovery_path(environment, data[name + "_release"],
                                                data[name + "_artifact_sha256"])
        return paths[side]
    root = os.environ.get("V2_" + environment.upper() + "_RECOVERY_STORE_ROOT")
    if not root:
        raise ValueError("Protected persistent recovery store is not configured")
    for name in ("source", "target"):
        resolve_recovery_artifact(root, environment, data[name + "_release"],
                                  data[name + "_artifact_sha256"])
    return resolve_recovery_artifact(root, environment, data[side + "_release"],
                                     data[side + "_artifact_sha256"])


def github_recovery_path(environment, release, manifest):
    """Download and verify against a separately supplied release/manifest identity."""
    if os.environ.get("V2_RECOVERY_STORE_PROVIDER") != "github":
        raise ValueError("GitHub recovery storage is not configured")
    location = Path(tempfile.mkdtemp(prefix="anise-v2-github-recovery-")) / "package"
    GitHubRecoveryStore(os.environ.get("V2_RECOVERY_READ_TOKEN")).resolve(
        environment, release, manifest, location)
    return location


def protected_plan_sink(environment, approval):
    data = strict_json(approval)
    if os.environ.get("V2_RECOVERY_STORE_PROVIDER") == "github":
        def retain_protected(plan):
            store = GitHubRecoveryStore(os.environ.get("V2_RECOVERY_WRITE_TOKEN"))
            store.retain_evidence(environment, data["target_release"], "approval", approval.encode())
            store.retain_evidence(environment, data["target_release"], "plan", plan)
        return retain_protected
    root = os.environ["V2_" + environment.upper() + "_RECOVERY_STORE_ROOT"]
    def retain_local(plan):
        retain_evidence(root, environment, data["target_release"], data["target_artifact_sha256"],
                        "approval", approval.encode())
        retain_evidence(root, environment, data["target_release"], data["target_artifact_sha256"],
                        "plan", plan)
    return retain_local


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=("package", "preflight", "backup", "deploy", "staging-deploy", "staging-recover", "staging-rollback", "rollback", "rollback-healthy", "seed", "ftps-probe"))
    parser.add_argument("--environment", choices=("staging", "production"), required=True)
    parser.add_argument("--artifact", default="artifacts/staging")
    parser.add_argument("--release", default="")
    parser.add_argument("--archive", default="")
    parser.add_argument("--evidence", default="")
    parser.add_argument("--db-probe", default="")
    parser.add_argument("--retirement-approval", default="")
    parser.add_argument("--recovery-artifact", default="")
    parser.add_argument("--recovery-release", default="")
    parser.add_argument("--recovery-hash", default="")
    parser.add_argument("--expected-source-release", default="")
    parser.add_argument("--expected-source-manifest", default="")
    args = parser.parse_args(argv)
    if (bool(args.recovery_release) != bool(args.recovery_hash)
            or (args.archive and args.recovery_release)):
        raise ValueError("Recovery source must be specified unambiguously")
    if (args.command == "staging-recover" and os.environ.get("V2_RECOVERY_STORE_PROVIDER") == "github"
            and not args.recovery_release):
        raise ValueError("Exact durable staging recovery identity required")
    target = target_from_env(args.environment)
    target.validate()
    if args.command in {"rollback", "rollback-healthy"}:
        if not os.environ.get("V2_ACTIVATED") == "yes" or args.environment != "production" or os.environ.get("V2_ROLLBACK_APPROVAL") != "ROLLBACK POS PRODUCTION":
            raise ValueError("Protected production rollback approval required")
        if len(args.release) != 40 or (args.command == "rollback" and not args.archive
                                      and not (args.recovery_release and args.recovery_hash)):
            raise ValueError("Exact failed release and recovery artifact required")
        ftp = CurlFTPS(target, os.environ.get("V2_PRODUCTION_FTPS_PASSWORD", ""))
        if args.command == "rollback-healthy":
            if not args.retirement_approval:
                raise ValueError("Protected release-specific retirement approval required")
            approval = Path(args.retirement_approval).read_text()
            retained = protected_recovery_path(args.environment, approval, previous=True)
            print(rollback_healthy(ftp, target, retained, args.release, approval,
                                   evidence_sink=protected_plan_sink(args.environment, approval)))
        else:
            source = (github_recovery_path(args.environment, args.recovery_release, args.recovery_hash)
                      if args.recovery_release and args.recovery_hash else args.archive)
            print(rollback(ftp, target, source, args.release))
        return
    if args.command == "ftps-probe":
        if args.environment != "staging" or os.environ.get("V2_FTPS_PROBE_APPROVAL") != "PROBE STAGING FTPS":
            raise ValueError("Explicit disposable staging FTPS probe approval required")
        ftp = CurlFTPS(target, os.environ.get("V2_STAGING_FTPS_PASSWORD", ""))
        print(disposable_ftps_probe(ftp, target))
        return
    if args.command == "staging-rollback":
        if (args.environment != "staging" or len(args.release) != 40
                or os.environ.get("V2_ACTIVATED") != "yes"
                or os.environ.get("V2_STAGING_RECOVERY_APPROVAL") != "RECOVER POS STAGING"
                or not args.retirement_approval):
            raise ValueError("Protected staging rollback approval and exact release required")
        approval = Path(args.retirement_approval).read_text()
        retained = protected_recovery_path(args.environment, approval, previous=True)
        ftp = CurlFTPS(target, os.environ.get("V2_STAGING_FTPS_PASSWORD", ""))
        print(rollback_healthy(ftp, target, retained, args.release, approval,
                               evidence_sink=protected_plan_sink(args.environment, approval)))
        return
    if args.command in {"staging-deploy", "staging-recover", "staging-rollback"} and args.environment != "staging":
        raise ValueError("Staging operation requires staging target")
    if args.command == "staging-recover" and args.recovery_release and args.recovery_hash:
        args.artifact = str(github_recovery_path(args.environment, args.recovery_release, args.recovery_hash))
    files, digest = package(args.artifact)
    if args.command == "package":
        print("Validated package:", len(files), "files; manifest SHA-256", digest)
        return
    approval = Path(args.retirement_approval).read_text() if args.retirement_approval else None
    retained = protected_recovery_path(args.environment, approval) if approval is not None else None
    if retained is not None and args.recovery_artifact and Path(args.recovery_artifact).resolve() != retained.resolve():
        raise ValueError("Recovery artifact differs from protected retained package")
    if args.environment == "production":
        if not args.evidence or not args.db_probe:
            raise ValueError("Protected production evidence and live read-only SQL probe are required")
        validate_evidence(Path(args.evidence).read_text(), target, digest,
                          db_probe=Path(args.db_probe).read_text())
    if args.command == "preflight":
        print("Protected preflight evidence validated for exact artifact")
        return
    staging_seed = args.command == "seed" and args.environment == "staging"
    if not staging_seed and os.environ.get("V2_ACTIVATED") != "yes":
        raise ValueError("V2 is dormant until explicit workflow activation")
    if args.command in {"deploy", "staging-deploy"} and os.environ.get("V2_RECOVERY_STORE_PROVIDER") == "github":
        # Every newly healthy release must already have its own durable bytes.
        # This check precedes construction of the FTPS transport.
        github_recovery_path(args.environment, args.release, digest)
    if args.command == "staging-deploy" and (args.expected_source_release or args.expected_source_manifest):
        if not args.expected_source_release or not args.expected_source_manifest:
            raise ValueError("Both exact source identifiers are required")
        github_recovery_path("staging", args.expected_source_release, args.expected_source_manifest)
    if args.command == "seed":
        if os.environ.get("V2_SEED_APPROVAL") != "SEED POS V2 BASELINE" or len(args.release) != 40:
            raise ValueError("Reviewed baseline approval and exact commit SHA required")
    prefix = "V2_" + args.environment.upper() + "_"
    ftp = CurlFTPS(target, os.environ.get(prefix + "FTPS_PASSWORD", ""))
    if args.command == "backup":
        if not args.archive:
            raise ValueError("Backup archive path required")
        state = backup_current(ftp, target, args.archive)
        print("Verified application archive for healthy release", state["release"])
    elif args.command == "deploy":
        if len(args.release) != 40:
            raise ValueError("Exact commit SHA required")
        print(deploy(ftp, target, args.artifact, args.release,
                     retirement_approval=approval, recovery_artifact=retained,
                     evidence_sink=protected_plan_sink(args.environment, approval) if approval else None))
    elif args.command == "staging-deploy":
        if len(args.release) != 40:
            raise ValueError("Exact commit SHA required")
        try:
            print(staging_deploy(ftp, target, args.artifact, args.release,
                                 retirement_approval=approval, recovery_artifact=retained,
                                 expected_source_release=args.expected_source_release or None,
                                 expected_source_artifact=args.expected_source_manifest or None,
                                 evidence_sink=protected_plan_sink(args.environment, approval) if approval else None))
        finally:
            print(ftp.timing_summary(), flush=True)
    elif args.command == "staging-recover":
        if len(args.release) != 40 or os.environ.get("V2_STAGING_RECOVERY_APPROVAL") != "RECOVER POS STAGING":
            raise ValueError("Exact failed release and staging recovery approval required")
        try:
            print(staging_recover(ftp, target, args.artifact, args.release))
        finally:
            print(ftp.timing_summary(), flush=True)
    elif args.command == "seed":
        print(seed(ftp, target, args.artifact, args.release))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # No server replies, passwords or raw evidence are printed.
        safe_detail = str(error) if str(error).startswith(("FTPS operation failed (curl exit ", "FTPS download verification failed:")) else ""
        print("V2 stopped safely:", type(error).__name__, safe_detail, file=sys.stderr)
        raise SystemExit(1)
