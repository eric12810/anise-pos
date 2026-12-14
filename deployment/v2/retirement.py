"""Exact-source recovery and release-bound approval for managed-file retirement."""
from hashlib import sha256
import json
from pathlib import Path
import zipfile

from .model import COMMIT, SHA, distinct_paths, package, parse_state, strict_json


def verify_source_artifact(path, target, current):
    """Accept an exact V2 package or a verified pre-release application archive."""
    if not path:
        raise ValueError("Exact recovery artifact required before retirement")
    source = Path(path)
    if source.is_dir():
        files, digest = package(source)
        if files != current["files"] or digest != current["artifact"]:
            raise ValueError("Recovery package differs from current healthy release")
        payloads = {name: (source / name).read_bytes() for name in files}
        if any(sha256(payloads[name]).hexdigest() != expected for name, expected in files.items()):
            raise ValueError("Recovery package changed during verification")
        return payloads
    if not source.is_file():
        raise ValueError("Recovery artifact is missing or unavailable")
    try:
        with zipfile.ZipFile(source) as archive:
            names = archive.namelist()
            expected = {"release-state.json"} | {"files/" + name for name in current["files"]}
            if len(names) != len(expected) or set(names) != expected:
                raise ValueError("Recovery archive has missing or unexpected files")
            if parse_state(archive.read("release-state.json"), target) != current:
                raise ValueError("Recovery archive does not match current healthy state")
            payloads = {name: archive.read("files/" + name) for name in current["files"]}
            for name, digest in current["files"].items():
                if sha256(payloads[name]).hexdigest() != digest:
                    raise ValueError("Recovery archive file checksum mismatch: " + name)
            return payloads
    except (OSError, zipfile.BadZipFile, KeyError) as error:
        raise ValueError("Recovery archive is incomplete or corrupt") from error


def validate_approval(raw, target, current, release, artifact, files):
    """Require a separately supplied approval for exactly the removed source files."""
    removed = {name: digest for name, digest in current["files"].items() if name not in files}
    if not removed:
        if raw is not None:
            raise ValueError("Retirement approval supplied for a release with no removals")
        return {}, None
    if raw is None:
        raise ValueError("Explicit managed-file retirement approval required")
    try:
        value = strict_json(raw)
        expected_keys = {"version", "environment", "source_release", "source_artifact_sha256",
                         "target_release", "target_artifact_sha256", "retired_files"}
        if not isinstance(value, dict) or set(value) != expected_keys or value["version"] != 1:
            raise ValueError("Incomplete managed-file retirement approval")
        if (value["environment"] != target.name or value["source_release"] != current["release"]
                or value["source_artifact_sha256"] != current["artifact"]
                or value["target_release"] != release or value["target_artifact_sha256"] != artifact):
            raise ValueError("Retirement approval is bound to a different release")
        approved = value["retired_files"]
        if not isinstance(approved, dict):
            raise ValueError("Invalid retired-file approval map")
        distinct_paths(approved)
        if approved != removed or any(not SHA.fullmatch(digest) for digest in approved.values()):
            raise ValueError("Approved retirement set or source hashes differ from manifest")
        if not COMMIT.fullmatch(release) or not SHA.fullmatch(artifact):
            raise ValueError("Invalid target release identity")
    except (TypeError, KeyError, json.JSONDecodeError) as error:
        raise ValueError("Incomplete managed-file retirement approval") from error
    return removed, sha256(raw.encode()).hexdigest()


def plan_bytes(target, current, release, artifact, files, removed, approval_digest):
    payload = {"version": 1, "environment": target.name, "source_release": current["release"],
               "source_artifact_sha256": current["artifact"], "target_release": release,
               "target_artifact_sha256": artifact, "source_files": current["files"],
               "target_files": files, "retired_files": removed, "approval_sha256": approval_digest}
    return (json.dumps(payload, sort_keys=True, separators=(",", ":")) + "\n").encode()


def parse_plan(raw, target, source, release, artifact, files):
    try:
        plan = strict_json(raw)
        if not COMMIT.fullmatch(release) or not isinstance(artifact, str) or not SHA.fullmatch(artifact) or not isinstance(files, dict):
            raise ValueError("Invalid installation-plan target identity")
        if (plan["version"] != 1 or plan["environment"] != target.name
                or plan["source_release"] != source["release"]
                or plan["source_artifact_sha256"] != source["artifact"]
                or plan["target_release"] != release or plan["target_artifact_sha256"] != artifact
                or plan["source_files"] != source["files"] or plan["target_files"] != files
                or plan["retired_files"] != {k: v for k, v in source["files"].items() if k not in files}):
            raise ValueError("Installation plan differs from verified source or target")
        distinct_paths(plan["source_files"])
        distinct_paths(plan["target_files"])
        if any(not SHA.fullmatch(digest) for digest in (*plan["source_files"].values(), *plan["target_files"].values())):
            raise ValueError("Invalid installation-plan file checksum")
        if plan["approval_sha256"] is not None and not SHA.fullmatch(plan["approval_sha256"]):
            raise ValueError("Invalid plan approval checksum")
        if bool(plan["retired_files"]) != (plan["approval_sha256"] is not None):
            raise ValueError("Installation plan retirement approval is incomplete")
        return plan
    except (KeyError, TypeError, json.JSONDecodeError) as error:
        raise ValueError("Incomplete installation plan") from error
