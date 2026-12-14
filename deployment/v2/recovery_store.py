"""Local interface for an externally retained, immutable V2 package store.

The caller supplies a protected persistent filesystem root. GitHub Actions'
temporary workspace and routine 90-day artifacts are not suitable roots.
"""
import json
import os
from pathlib import Path
import shutil
import tempfile
import argparse
from hashlib import sha256

from .model import COMMIT, SHA, package


def entry_name(environment, release, artifact):
    if environment not in {"staging", "production"} or not COMMIT.fullmatch(release) or not SHA.fullmatch(artifact):
        raise ValueError("Invalid recovery-store identity")
    return f"{environment}-{release}-{artifact}"


def _receipt(environment, release, artifact, files):
    return (json.dumps({"version": 1, "environment": environment, "release": release,
                        "artifact_sha256": artifact, "files": files},
                       sort_keys=True, separators=(",", ":")) + "\n").encode()


def retain(root, source, environment, release):
    """Copy a validated package once; never replace an existing store entry."""
    source = Path(source)
    files, artifact = package(source)
    store = Path(root)
    if not store.is_dir() or store.is_symlink() or source.resolve() == store.resolve() or store.resolve() in source.resolve().parents:
        raise ValueError("Protected persistent recovery store is unavailable")
    name = entry_name(environment, release, artifact)
    destination = store / name
    if destination.exists():
        resolve(root, environment, release, artifact)
        return destination / "package"
    temporary = Path(tempfile.mkdtemp(prefix=".pending-", dir=store))
    try:
        shutil.copytree(source, temporary / "package")
        (temporary / "receipt.json").write_bytes(_receipt(environment, release, artifact, files))
        package(temporary / "package")
        os.replace(temporary, destination)
    except Exception:
        shutil.rmtree(temporary, ignore_errors=True)
        raise
    return destination / "package"


def resolve(root, environment, release, artifact):
    """Verify complete retained bytes before a caller relies on the package."""
    store = Path(root)
    if not store.is_dir() or store.is_symlink():
        raise ValueError("Protected persistent recovery store is unavailable")
    destination = store / entry_name(environment, release, artifact)
    if not destination.is_dir() or destination.is_symlink():
        raise ValueError("Exact retained recovery artifact is unavailable")
    receipt = destination / "receipt.json"
    payload = destination / "package"
    if receipt.is_symlink() or payload.is_symlink() or not receipt.is_file():
        raise ValueError("Recovery-store entry is incomplete")
    files, digest = package(payload)
    if digest != artifact or receipt.read_bytes() != _receipt(environment, release, artifact, files):
        raise ValueError("Retained recovery artifact or receipt differs")
    return payload


def retain_evidence(root, environment, release, artifact, kind, content):
    """Keep an immutable, content-addressed approval or installation plan."""
    if kind not in {"approval", "plan", "recovery"} or not isinstance(content, bytes) or not 0 < len(content) <= 256000:
        raise ValueError("Invalid protected recovery evidence")
    resolve(root, environment, release, artifact)
    directory = Path(root) / entry_name(environment, release, artifact) / "evidence"
    directory.mkdir(exist_ok=True)
    name = f"{kind}-{sha256(content).hexdigest()}.json"
    destination = directory / name
    if destination.exists():
        if destination.is_symlink() or destination.read_bytes() != content:
            raise ValueError("Retained recovery evidence differs")
        return destination
    with tempfile.NamedTemporaryFile(dir=directory, prefix=".pending-", delete=False) as stream:
        temporary = Path(stream.name)
        stream.write(content)
        stream.flush()
        os.fsync(stream.fileno())
    try:
        if destination.exists():
            raise ValueError("Recovery evidence was installed concurrently")
        os.replace(temporary, destination)
    finally:
        temporary.unlink(missing_ok=True)
    return destination


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("operation", choices=("retain", "resolve"))
    parser.add_argument("--environment", choices=("staging", "production"), required=True)
    parser.add_argument("--release", required=True)
    parser.add_argument("--artifact", default="")
    parser.add_argument("--package", default="artifacts/staging")
    args = parser.parse_args(argv)
    root = os.environ.get("V2_" + args.environment.upper() + "_RECOVERY_STORE_ROOT")
    if not root:
        raise ValueError("Protected persistent recovery store is not configured")
    if args.operation == "retain":
        _, actual = package(args.package)
        if args.artifact and args.artifact != actual:
            raise ValueError("Package manifest differs from expected recovery artifact")
        retain(root, args.package, args.environment, args.release)
        resolve(root, args.environment, args.release, actual)
        print("Exact recovery artifact retained:", args.environment, args.release, actual)
    else:
        if not args.artifact:
            raise ValueError("Exact recovery manifest checksum required")
        resolve(root, args.environment, args.release, args.artifact)
        print("Exact recovery artifact verified:", args.environment, args.release, args.artifact)


if __name__ == "__main__":
    main()
