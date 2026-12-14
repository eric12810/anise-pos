"""One release transaction for staging, production and approved application rollback."""
from hashlib import sha256
import io
import json
from pathlib import Path, PurePosixPath
import secrets
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import zipfile

from .model import package, parse_state, state_bytes, strict_json
from .retirement import validate_approval, verify_source_artifact, plan_bytes, parse_plan

CURRENT = ".anise-v2-current.json"
HEALTHY = ".anise-v2-healthy.json"
OFFLINE = "app_offline.htm"


def record_name(release):
    return ".anise-v2-" + release + ".json"


def plan_name(release):
    return ".anise-v2-plan-" + release + ".json"


def rollback_plan_name(release):
    return ".anise-v2-rollback-" + release + ".json"


def read_state(ftp, target, name):
    return parse_state(ftp.get(name), target)


def verified_put(ftp, name, content):
    attempts = 5
    retry_delays = (5, 10, 20, 30)
    for attempt in range(attempts):
        try:
            ftp.put(name, content)
            if sha256(ftp.get(name)).digest() != sha256(content).digest():
                raise RuntimeError("FTPS download verification failed: " + name)
            return
        except RuntimeError as error:
            if attempt == attempts - 1 or not str(error).startswith(("FTPS operation failed (curl exit ", "FTPS download verification failed:")):
                raise
            print("FTPS transfer retry:", name, "attempt", attempt + 2, flush=True)
            time.sleep(retry_delays[attempt])


def publish_state(ftp, target, name, content):
    """Publish one state document with Winserve's verified same-directory rename."""
    ftp.cwd(target.root)
    pending, previous = name + ".pending", name + ".previous"
    names = set(ftp.list())
    if pending in names or previous in names:
        raise RuntimeError("Interrupted release-state publication requires review")
    verified_put(ftp, pending, content)
    had_previous = name in names
    if had_previous:
        ftp.rename(name, previous)
    try:
        ftp.rename(pending, name)
    except Exception:
        if had_previous:
            ftp.rename(previous, name)
        raise
    if ftp.get(name) != content:
        raise RuntimeError("Published release state differs from verified candidate")
    if had_previous:
        ftp.delete(previous)


def disposable_ftps_probe(ftp, target):
    """Exercise V2 upload, download, rename and delete on one disposable file."""
    if target.name != "staging":
        raise ValueError("Disposable FTPS probe is staging-only")
    ftp.cwd(target.root)
    token = secrets.token_hex(8)
    source, renamed = ".anise-v2-probe-" + token, ".anise-v2-probe-" + token + ".renamed"
    names = set(ftp.list())
    if OFFLINE in names or source in names or renamed in names:
        raise RuntimeError("Staging site is not ready for disposable FTPS probe")
    content = secrets.token_bytes(32)
    verified_put(ftp, source, content)
    ftp.rename(source, renamed)
    if ftp.get(renamed) != content:
        raise RuntimeError("Disposable FTPS rename verification failed")
    ftp.delete(renamed)
    if source in ftp.list() or renamed in ftp.list():
        raise RuntimeError("Disposable FTPS probe cleanup failed")
    return "staging FTPS upload, download, rename and delete verified"


def directory_for(ftp, target, name):
    ftp.cwd(target.root)
    for part in PurePosixPath(name).parent.parts:
        if part == ".":
            continue
        if part not in ftp.list():
            ftp.mkdir(part)
        ftp.cwd(part)


def remote_hash_or_none(ftp, target, name):
    """Distinguish an absent file from a failed download without creating folders."""
    ftp.cwd(target.root)
    parts = PurePosixPath(name).parts
    for part in parts[:-1]:
        if part not in ftp.list():
            return None
        ftp.cwd(part)
    if parts[-1] not in ftp.list():
        return None
    return sha256(ftp.get(parts[-1])).hexdigest()


def verify_new_paths(ftp, target, current_files, target_files):
    """Check only new managed paths, using one fresh listing per existing parent."""
    from .model import distinct_paths, windows_ambiguous
    distinct_paths(list(current_files) + list(target_files))
    added = sorted(set(target_files) - set(current_files))
    listings = {}
    for name in added:
        parts = PurePosixPath(name).parts
        parent = PurePosixPath(target.root)
        for index, part in enumerate(parts):
            directory = str(parent)
            if directory not in listings:
                ftp.cwd(directory)
                entries = ftp.list()  # Any transport/listing failure aborts preflight.
                if (len(entries) != len(set(entries)) or
                        any(windows_ambiguous(entry) for entry in entries)):
                    raise RuntimeError("Ambiguous remote directory listing: " + directory)
                listings[directory] = entries
            matches = [entry for entry in listings[directory] if entry.casefold() == part.casefold()]
            if len(matches) > 1 or (matches and matches[0] != part):
                raise RuntimeError("Case-insensitive remote path collision: " + name)
            if index == len(parts) - 1:
                if matches:
                    raise RuntimeError("New managed path is already occupied: " + name)
            elif matches:
                parent = parent / part
                try:
                    ftp.cwd(str(parent))
                except Exception as error:
                    raise RuntimeError("Remote file conflicts with managed directory: " + name) from error
                continue
            else:
                break  # An absent parent means every descendant is absent.
    ftp.cwd(target.root)
    return set(added)


def verify_inventory(ftp, target, files, absent=()):
    for name, digest in sorted(files.items()):
        if remote_hash_or_none(ftp, target, name) != digest:
            raise RuntimeError("Installed managed file differs from manifest: " + name)
    for name in sorted(absent):
        if remote_hash_or_none(ftp, target, name) is not None:
            raise RuntimeError("Retired managed file is still present: " + name)
    ftp.cwd(target.root)


def retire_files(ftp, target, removed):
    for name, digest in sorted(removed.items()):
        if remote_hash_or_none(ftp, target, name) != digest:
            raise RuntimeError("Managed file changed before retirement: " + name)
        directory_for(ftp, target, name)
        ftp.delete(PurePosixPath(name).name)
        if remote_hash_or_none(ftp, target, name) is not None:
            raise RuntimeError("Retired managed file remains present: " + name)
    ftp.cwd(target.root)


def install_files(ftp, target, root, files, verified_existing=None, known_dirs=None, progress=None,
                  newly_managed=()):
    newly_managed = set(newly_managed)
    for name, digest in sorted(files.items()):
        # The caller has already downloaded and hashed every managed live file.
        if verified_existing is not None and verified_existing.get(name) == digest:
            continue
        if name in newly_managed:
            verify_new_paths(ftp, target, {}, {name: digest})
        parent = PurePosixPath(name).parent
        if known_dirs is not None and str(parent) in known_dirs:
            ftp.cwd(str(PurePosixPath(target.root) / parent))
        else:
            directory_for(ftp, target, name)
            if known_dirs is not None:
                known_dirs.add(str(parent))
        data = (Path(root) / name).read_bytes()
        if sha256(data).hexdigest() != digest:
            raise ValueError("Local artifact changed during deployment")
        if progress is not None:
            progress(name)
        verified_put(ftp, PurePosixPath(name).name, data)
    ftp.cwd(target.root)


def health(url, *, attempts=18, interval=10, opener=urlopen, sleeper=time.sleep):
    last = "no response"
    for number in range(attempts):
        try:
            with opener(url + "/health", timeout=20) as response:
                body = json.load(response)
                if response.status == 200 and body.get("status") == "ok" and body.get("database") == "ok":
                    return
                last = "health response did not confirm application and database"
        except Exception as error:
            last = type(error).__name__
        if number + 1 < attempts:
            sleeper(interval)
    raise RuntimeError("POS did not become healthy after startup grace/retries: " + last)


def staging_health(url):
    # Production retains the existing health window; staging can wait longer for IIS startup.
    health(url, attempts=30, interval=10)


def verify_maintenance(url, marker, *, attempts=12, interval=5, opener=urlopen, sleeper=time.sleep):
    """Confirm IIS serves this release's offline file, including its HTTP 503 body."""
    for number in range(attempts):
        request = Request(url + "/health?maintenance=" + secrets.token_hex(8),
                          headers={"Cache-Control": "no-store"})
        try:
            try:
                response = opener(request, timeout=5)
            except HTTPError as error:
                response = error
            with response:
                if response.read(len(marker) + 1) == marker:
                    return
        except Exception:
            pass
        if number + 1 < attempts:
            sleeper(interval)
    raise RuntimeError("Staging did not enter verified IIS maintenance mode")


def inspect(ftp, target):
    ftp.cwd(target.root)
    names = set(ftp.list())
    if OFFLINE in names:
        raise RuntimeError("Existing IIS maintenance marker requires recovery review")
    if any(name.startswith(".anise-v2-") and name.endswith((".pending", ".previous")) for name in names):
        raise RuntimeError("Interrupted release-state publication requires recovery review")
    for name in names:
        if name.startswith(".anise-v2-plan-") and name.endswith(".json"):
            release = name.removeprefix(".anise-v2-plan-").removesuffix(".json")
            if record_name(release) not in names or read_state(ftp, target, record_name(release))["phase"] not in {"healthy", "recovered"}:
                raise RuntimeError("Unresolved installation plan requires recovery review")
        if name.startswith(".anise-v2-rollback-") and name.endswith(".json"):
            release = name.removeprefix(".anise-v2-rollback-").removesuffix(".json")
            if record_name(release) not in names or read_state(ftp, target, record_name(release))["phase"] != "recovered":
                raise RuntimeError("Unresolved rollback plan requires recovery review")
    if CURRENT not in names or HEALTHY not in names:
        raise RuntimeError("V2 healthy baseline is absent; seed only after a reviewed activation")
    current = read_state(ftp, target, CURRENT)
    healthy_state = read_state(ftp, target, HEALTHY)
    if current != healthy_state or current["phase"] != "healthy":
        raise RuntimeError("Current application is not the verified healthy baseline")
    if record_name(current["release"]) not in names or read_state(ftp, target, record_name(current["release"])) != current:
        raise RuntimeError("Healthy release history is missing or inconsistent")
    return current


def seed(ftp, target, root, release, *, health_check=health):
    """One-time, explicitly approved baseline from a byte-identical live artifact."""
    files, artifact = package(root)
    ftp.cwd(target.root)
    names = set(ftp.list())
    if (OFFLINE in names or CURRENT in names or HEALTHY in names
            or any(name.startswith(".anise-v2-") or name.endswith((".pending", ".previous"))
                   for name in names)):
        raise RuntimeError("Baseline seed requires a clean, unseeded healthy site")
    if "web.config" not in names:
        raise RuntimeError("Hosted IIS web.config is absent")
    for name, digest in files.items():
        try:
            actual = sha256(ftp.get(name)).hexdigest()
        except (KeyError, RuntimeError) as error:
            raise RuntimeError("Live baseline file missing: " + name) from error
        if actual != digest:
            raise RuntimeError("Live application differs from reviewed baseline: " + name)
    health_check(target.url)
    healthy = state_bytes(target, release, artifact, "healthy", files)
    publish_state(ftp, target, record_name(release), healthy)
    publish_state(ftp, target, HEALTHY, healthy)
    publish_state(ftp, target, CURRENT, healthy)
    return "V2 baseline verified healthy"


def backup_current(ftp, target, destination):
    """Read-only, verified managed-file backup; caller retains it before any upload."""
    current = inspect(ftp, target)
    with zipfile.ZipFile(destination, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        archive.writestr("release-state.json", state_bytes(target, current["release"], current["artifact"],
                                                           "healthy", current["files"], current["previous_healthy"], current["history"]))
        for name, digest in sorted(current["files"].items()):
            content = ftp.get(name)
            if sha256(content).hexdigest() != digest:
                raise RuntimeError("Live managed file differs from healthy baseline: " + name)
            archive.writestr("files/" + name, content)
    with zipfile.ZipFile(destination) as archive:
        if parse_state(archive.read("release-state.json"), target) != current:
            raise RuntimeError("Application archive state verification failed")
        for name, digest in current["files"].items():
            if sha256(archive.read("files/" + name)).hexdigest() != digest:
                raise RuntimeError("Application archive checksum verification failed")
    return current


def deploy(ftp, target, root, release, *, health_check=health, sleeper=time.sleep,
           retirement_approval=None, recovery_artifact=None, evidence_sink=None):
    files, artifact = package(root)
    current = inspect(ftp, target)
    if current["release"] == release and current["artifact"] == artifact and current["files"] == files:
        health_check(target.url)
        return "already healthy"
    if record_name(release) in ftp.list() or plan_name(release) in ftp.list():
        raise RuntimeError("Release ID already has history; refusing replay")
    removed, approval_digest = validate_approval(retirement_approval, target, current, release, artifact, files)
    if removed:
        verify_source_artifact(recovery_artifact, target, current)
        for name, digest in removed.items():
            if remote_hash_or_none(ftp, target, name) != digest:
                raise RuntimeError("Managed file changed before retirement: " + name)
    changed = {name: digest for name, digest in files.items() if current["files"].get(name) != digest}
    newly_managed = verify_new_paths(ftp, target, current["files"], files)
    print(f"PRODUCTION: {len(files)} managed, {len(changed)} changed, {len(files)-len(changed)} unchanged", flush=True)
    ftp.cwd(target.root)
    for name, digest in current["files"].items():
        if sha256(ftp.get(name)).hexdigest() != digest:
            raise RuntimeError("Live managed file changed since healthy baseline: " + name)
    plan = plan_bytes(target, current, release, artifact, files, removed, approval_digest)
    if removed and evidence_sink is not None:
        evidence_sink(plan)
    publish_state(ftp, target, plan_name(release), plan)
    marker = b"<html><body>POS deployment in progress</body></html>\n"
    transitions = []
    verified_put(ftp, OFFLINE, marker)
    try:
        sleeper(15)
        install_files(ftp, target, root, changed, newly_managed=newly_managed,
                      progress=lambda name: print("PRODUCTION installing:", name, flush=True))
        if removed:
            retire_files(ftp, target, removed)
            verify_inventory(ftp, target, files, removed)
        uploaded = state_bytes(target, release, artifact, "uploaded", files, current["release"])
        transitions.append("uploaded")
        publish_state(ftp, target, record_name(release), uploaded)
        installed = state_bytes(target, release, artifact, "installed", files, current["release"], transitions + ["installed"])
        transitions.append("installed")
        publish_state(ftp, target, record_name(release), installed)
        ftp.delete(OFFLINE)
        health_check(target.url)
        healthy = state_bytes(target, release, artifact, "healthy", files, current["release"], transitions + ["healthy"])
        publish_state(ftp, target, record_name(release), healthy)
        publish_state(ftp, target, HEALTHY, healthy)
        publish_state(ftp, target, CURRENT, healthy)
        return "verified healthy"
    except Exception:
        # Best effort: if FTPS itself is broken, the last written phase and marker
        # still tell operators the release must be inspected before recovery.
        try:
            ftp.cwd(target.root)
            if OFFLINE not in ftp.list():
                verified_put(ftp, OFFLINE, marker)
            failed = state_bytes(target, release, artifact, "failed", files, current["release"], transitions + ["failed"])
            publish_state(ftp, target, record_name(release), failed)
        except Exception:
            pass
        raise


def staging_deploy(ftp, target, root, release, *, health_check=staging_health,
                   maintenance_check=verify_maintenance, sleeper=time.sleep,
                   retirement_approval=None, recovery_artifact=None, evidence_sink=None,
                   expected_source_release=None, expected_source_artifact=None):
    """Fast staging install using the healthy manifest as the unchanged-file baseline."""
    if target.name != "staging":
        raise ValueError("Fast deployment is staging-only")
    files, artifact = package(root)
    current = inspect(ftp, target)
    if ((expected_source_release and current["release"] != expected_source_release)
            or (expected_source_artifact and current["artifact"] != expected_source_artifact)):
        raise RuntimeError("Hosted healthy source differs from approved source identity")
    if current["release"] == release and current["artifact"] == artifact and current["files"] == files:
        health_check(target.url)
        return "already healthy"
    if record_name(release) in ftp.list() or plan_name(release) in ftp.list():
        raise RuntimeError("Release ID already has history; refusing replay")
    removed, approval_digest = validate_approval(retirement_approval, target, current, release, artifact, files)
    if removed:
        verify_source_artifact(recovery_artifact, target, current)
        for name, digest in removed.items():
            if remote_hash_or_none(ftp, target, name) != digest:
                raise RuntimeError("Managed file changed before retirement: " + name)
    changed = {name: digest for name, digest in files.items() if current["files"].get(name) != digest}
    newly_managed = verify_new_paths(ftp, target, current["files"], files)
    print(f"STAGING: {len(files)} managed, {len(changed)} changed, {len(files)-len(changed)} unchanged", flush=True)
    plan = plan_bytes(target, current, release, artifact, files, removed, approval_digest)
    if removed and evidence_sink is not None:
        evidence_sink(plan)
    publish_state(ftp, target, plan_name(release), plan)
    marker = b"<html><body>POS deployment in progress</body></html>\n"
    transitions = []
    verified_put(ftp, OFFLINE, marker)
    try:
        maintenance_check(target.url, marker)
        sleeper(30)
        known_dirs = {str(PurePosixPath(name).parent) for name in current["files"]}
        install_files(ftp, target, root, changed, known_dirs=known_dirs, newly_managed=newly_managed,
                      progress=lambda name: print("STAGING installing:", name, flush=True))
        if removed:
            retire_files(ftp, target, removed)
            verify_inventory(ftp, target, files, removed)
        uploaded = state_bytes(target, release, artifact, "uploaded", files, current["release"])
        transitions.append("uploaded")
        publish_state(ftp, target, record_name(release), uploaded)
        installed = state_bytes(target, release, artifact, "installed", files, current["release"], transitions + ["installed"])
        transitions.append("installed")
        publish_state(ftp, target, record_name(release), installed)
        ftp.delete(OFFLINE)
        health_started = time.monotonic()
        try:
            health_check(target.url)
        finally:
            print(f"STAGING health: {time.monotonic() - health_started:.1f}s", flush=True)
        healthy = state_bytes(target, release, artifact, "healthy", files, current["release"], transitions + ["healthy"])
        publish_state(ftp, target, record_name(release), healthy)
        publish_state(ftp, target, HEALTHY, healthy)
        publish_state(ftp, target, CURRENT, healthy)
        return "verified healthy"
    except Exception:
        try:
            ftp.cwd(target.root)
            if OFFLINE not in ftp.list():
                verified_put(ftp, OFFLINE, marker)
            failed = state_bytes(target, release, artifact, "failed", files, current["release"], transitions + ["failed"])
            publish_state(ftp, target, record_name(release), failed)
        except Exception:
            pass
        raise


def staging_recover(ftp, target, root, expected_failed_release, *, health_check=staging_health,
                    maintenance_check=verify_maintenance, sleeper=time.sleep):
    """Restore the last healthy staging artifact without a per-deploy remote archive."""
    if target.name != "staging":
        raise ValueError("Artifact recovery is staging-only")
    files, artifact = package(root)
    ftp.cwd(target.root)
    names = set(ftp.list())
    if any(name.startswith(".anise-v2-") and name.endswith((".pending", ".previous")) for name in names):
        raise RuntimeError("Interrupted release-state publication requires review")
    has_plan = plan_name(expected_failed_release) in names
    has_record = record_name(expected_failed_release) in names
    if not has_plan and (OFFLINE not in names or not has_record):
        raise RuntimeError("Expected failed release and maintenance marker are absent")
    healthy_state = read_state(ftp, target, HEALTHY)
    current = read_state(ftp, target, CURRENT)
    if (current != healthy_state or record_name(healthy_state["release"]) not in names
            or read_state(ftp, target, record_name(healthy_state["release"])) != healthy_state
            or healthy_state["artifact"] != artifact or healthy_state["files"] != files):
        raise RuntimeError("Recovery artifact differs from the last verified healthy release")
    failed = read_state(ftp, target, record_name(expected_failed_release)) if has_record else None
    if failed is not None and failed["phase"] == "recovered":
        if OFFLINE in names:
            raise RuntimeError("Recovered release has an unexplained maintenance marker")
        verify_inventory(ftp, target, files, set(failed["files"]) - set(files))
        return "already recovered"
    if failed is not None and (failed["release"] != expected_failed_release
                               or failed["phase"] not in {"uploaded", "installed", "failed"}
                               or failed["previous_healthy"] != healthy_state["release"]):
        raise RuntimeError("Failed release does not point to the healthy source")
    if has_plan:
        plan = strict_json(ftp.get(plan_name(expected_failed_release)))
        target_files = plan.get("target_files")
        target_artifact = plan.get("target_artifact_sha256")
        parse_plan(ftp.get(plan_name(expected_failed_release)), target, healthy_state,
                   expected_failed_release, target_artifact, target_files)
        if failed is not None and (failed["files"] != target_files or failed["artifact"] != target_artifact):
            raise RuntimeError("Failed release differs from installation plan")
    else:
        target_files = failed["files"]
    added = sorted(set(target_files) - set(files))
    # Verify the entire observed state before restoring any source file. A short
    # or externally modified upload is not assumed to be the planned target.
    for name, digest in files.items():
        actual = remote_hash_or_none(ftp, target, name)
        permitted = {digest, target_files[name]} if name in target_files else {digest}
        if actual is None and (name not in target_files or target_files[name] != digest):
            continue  # planned overwrite or retirement may be absent
        if actual not in permitted:
            raise RuntimeError("Source managed file has unverifiable contents: " + name)
    for name in added:
        actual = remote_hash_or_none(ftp, target, name)
        if actual is not None and actual != target_files[name]:
            raise RuntimeError("Failed-release-only file changed; recovery refused: " + name)
    ftp.cwd(target.root)
    if OFFLINE not in names:
        if not has_plan:
            raise RuntimeError("Maintenance marker missing without installation plan")
        marker = b"<html><body>POS recovery in progress</body></html>\n"
        verified_put(ftp, OFFLINE, marker)
        maintenance_check(target.url, marker)
    sleeper(15)
    install_files(ftp, target, root, files, verified_existing={name: digest for name, digest in files.items()
                                                              if remote_hash_or_none(ftp, target, name) == digest},
                  newly_managed=set(files) - set(target_files))
    for name in added:
        actual = remote_hash_or_none(ftp, target, name)
        if actual is not None and actual != target_files[name]:
            raise RuntimeError("Failed-release-only file changed; recovery refused: " + name)
        if actual is not None:
            directory_for(ftp, target, name)
            ftp.delete(PurePosixPath(name).name)
    verify_inventory(ftp, target, files, added)
    ftp.cwd(target.root)
    ftp.delete(OFFLINE)
    try:
        health_check(target.url)
    except Exception:
        verified_put(ftp, OFFLINE, b"<html><body>POS recovery review required</body></html>\n")
        raise
    try:
        publish_state(ftp, target, CURRENT, state_bytes(target, healthy_state["release"], healthy_state["artifact"],
                                                  "healthy", files, healthy_state["previous_healthy"], healthy_state["history"]))
        if failed is not None:
            recovered = state_bytes(target, failed["release"], failed["artifact"], "recovered", failed["files"],
                                    failed["previous_healthy"], failed["history"] + ["recovered"])
        else:
            recovered = state_bytes(target, expected_failed_release, target_artifact, "recovered", target_files,
                                    healthy_state["release"])
        publish_state(ftp, target, record_name(expected_failed_release), recovered)
    except Exception:
        try:
            ftp.cwd(target.root)
            if OFFLINE not in ftp.list():
                verified_put(ftp, OFFLINE, b"<html><body>POS recovery review required</body></html>\n")
        except Exception:
            pass
        raise
    return "verified healthy after staging recovery"


def rollback(ftp, target, archive, expected_failed_release, *, health_check=health, sleeper=time.sleep):
    """Restore only an exact prior healthy application archive; never touch SQL/config."""
    ftp.cwd(target.root)
    names = set(ftp.list())
    if any(name.startswith(".anise-v2-") and name.endswith((".pending", ".previous")) for name in names):
        raise RuntimeError("Interrupted release-state publication requires review")
    has_plan = plan_name(expected_failed_release) in names
    has_record = record_name(expected_failed_release) in names
    if (OFFLINE not in names and not has_plan) or (not has_record and not has_plan):
        raise RuntimeError("Expected failed release and maintenance marker are absent")
    healthy_state = read_state(ftp, target, HEALTHY)
    current = read_state(ftp, target, CURRENT)
    if (current != healthy_state or record_name(healthy_state["release"]) not in names
            or read_state(ftp, target, record_name(healthy_state["release"])) != healthy_state):
        raise RuntimeError("Current and last healthy states differ before rollback")
    failed = read_state(ftp, target, record_name(expected_failed_release)) if has_record else None
    if has_plan:
        plan = strict_json(ftp.get(plan_name(expected_failed_release)))
        parse_plan(ftp.get(plan_name(expected_failed_release)), target, healthy_state,
                   expected_failed_release, plan.get("target_artifact_sha256"), plan.get("target_files"))
        if failed is None:
            failed = parse_state(state_bytes(target, expected_failed_release, plan["target_artifact_sha256"],
                                             "failed", plan["target_files"], healthy_state["release"]), target)
        elif failed["files"] != plan["target_files"] or failed["artifact"] != plan["target_artifact_sha256"]:
            raise RuntimeError("Failed release differs from installation plan")
    if failed["phase"] == "recovered" and OFFLINE not in names:
        verify_inventory(ftp, target, healthy_state["files"],
                         set(failed["files"]) - set(healthy_state["files"]))
        return "already recovered"
    if failed["phase"] not in {"uploaded", "installed", "failed"} or failed["previous_healthy"] != healthy_state["release"]:
        raise RuntimeError("Failed release does not point to the last verified healthy release")
    if Path(archive).is_dir():
        payloads = verify_source_artifact(archive, target, healthy_state)
    else:
        with zipfile.ZipFile(archive) as source:
            archive_state = parse_state(source.read("release-state.json"), target)
            if archive_state != healthy_state:
                raise RuntimeError("Recovery archive differs from last verified healthy release")
            payloads = {}
            if set(source.namelist()) != {"release-state.json"} | {"files/" + x for x in healthy_state["files"]}:
                raise RuntimeError("Recovery archive contains missing or unexpected files")
            for name, digest in healthy_state["files"].items():
                data = source.read("files/" + name)
                if sha256(data).hexdigest() != digest:
                    raise RuntimeError("Recovery archive checksum mismatch")
                payloads[name] = data
    added = sorted(set(failed["files"]) - set(healthy_state["files"]))
    for name, digest in healthy_state["files"].items():
        actual = remote_hash_or_none(ftp, target, name)
        permitted = {digest, failed["files"][name]} if name in failed["files"] else {digest}
        if actual is None and (name not in failed["files"] or failed["files"][name] != digest):
            continue
        if actual not in permitted:
            raise RuntimeError("Source managed file has unverifiable contents: " + name)
    for name in added:
        actual = remote_hash_or_none(ftp, target, name)
        if actual is not None and actual != failed["files"][name]:
            raise RuntimeError("Failed-release-only file changed; rollback refused: " + name)
    if OFFLINE not in names:
        verified_put(ftp, OFFLINE, b"<html><body>POS rollback recovery in progress</body></html>\n")
    sleeper(15)
    for name, data in sorted(payloads.items()):
        if name not in failed["files"] and remote_hash_or_none(ftp, target, name) is None:
            verify_new_paths(ftp, target, {}, {name: healthy_state["files"][name]})
        directory_for(ftp, target, name)
        verified_put(ftp, PurePosixPath(name).name, data)
    for name in added:
        actual = remote_hash_or_none(ftp, target, name)
        if actual is not None and actual != failed["files"][name]:
            raise RuntimeError("Failed-release-only file changed; rollback refused: " + name)
        if actual is not None:
            directory_for(ftp, target, name)
            ftp.delete(PurePosixPath(name).name)
    verify_inventory(ftp, target, healthy_state["files"], added)
    ftp.cwd(target.root)
    ftp.delete(OFFLINE)
    try:
        health_check(target.url)
    except Exception:
        verified_put(ftp, OFFLINE, b"<html><body>POS recovery review required</body></html>\n")
        raise
    # Keep the failed release record; current points back to the historical healthy one.
    try:
        publish_state(ftp, target, CURRENT, state_bytes(target, healthy_state["release"], healthy_state["artifact"],
                                                  "healthy", healthy_state["files"], healthy_state["previous_healthy"], healthy_state["history"]))
        publish_state(ftp, target, record_name(expected_failed_release),
                      state_bytes(target, failed["release"], failed["artifact"], "recovered", failed["files"],
                                  failed["previous_healthy"], failed["history"] + ["recovered"]))
    except Exception:
        try:
            ftp.cwd(target.root)
            if OFFLINE not in ftp.list():
                verified_put(ftp, OFFLINE, b"<html><body>POS recovery review required</body></html>\n")
        except Exception:
            pass
        raise
    return "verified healthy after rollback"


def rollback_healthy(ftp, target, recovery_artifact, expected_current_release,
                     retirement_approval, *, health_check=health,
                     maintenance_check=verify_maintenance, sleeper=time.sleep,
                     evidence_sink=None):
    """Restore the exact previous healthy artifact after a healthy framework upgrade."""
    ftp.cwd(target.root)
    names = set(ftp.list())
    if any(name.startswith(".anise-v2-") and name.endswith((".pending", ".previous")) for name in names):
        raise RuntimeError("Interrupted release-state publication requires review")
    current = read_state(ftp, target, CURRENT)
    healthy_state = read_state(ftp, target, HEALTHY)
    record = read_state(ftp, target, record_name(expected_current_release))
    if current != healthy_state or record != current or current["release"] != expected_current_release:
        if record["phase"] == "recovered" and current == healthy_state:
            verify_inventory(ftp, target, current["files"],
                             set(record["files"]) - set(current["files"]))
            return "already rolled back"
        raise RuntimeError("Current healthy release differs from rollback source")
    previous_release = current["previous_healthy"]
    if not previous_release or record_name(previous_release) not in names:
        raise RuntimeError("Previous healthy release history is absent")
    previous = read_state(ftp, target, record_name(previous_release))
    if previous["phase"] != "healthy":
        raise RuntimeError("Previous release is not verified healthy")
    payloads = verify_source_artifact(recovery_artifact, target, previous)
    removed, approval_digest = validate_approval(retirement_approval, target, current,
                                                 previous_release, previous["artifact"], previous["files"])
    plan_file = rollback_plan_name(expected_current_release)
    plan = plan_bytes(target, current, previous_release, previous["artifact"], previous["files"], removed, approval_digest)
    planned = plan_file in names
    newly_managed = set(previous["files"]) - set(current["files"])
    if not planned:
        verify_new_paths(ftp, target, current["files"], previous["files"])
    if planned:
        if ftp.get(plan_file) != plan:
            raise RuntimeError("Rollback plan differs from protected approval and artifacts")
    else:
        if OFFLINE in names:
            raise RuntimeError("Unexplained maintenance marker before rollback")
        verify_inventory(ftp, target, current["files"])
        if removed and evidence_sink is not None:
            evidence_sink(plan)
        publish_state(ftp, target, plan_file, plan)
    # A retry may encounter source bytes, target bytes, or an absent file at a
    # path the plan allowed to be overwritten/retired. Anything else blocks.
    for name, digest in previous["files"].items():
        actual = remote_hash_or_none(ftp, target, name)
        permitted = {digest, current["files"][name]} if name in current["files"] else {digest}
        if actual is None and (name not in current["files"] or current["files"][name] != digest):
            continue
        if actual not in permitted:
            raise RuntimeError("Rollback source path has unverifiable contents: " + name)
    for name, digest in removed.items():
        actual = remote_hash_or_none(ftp, target, name)
        if actual is not None and actual != digest:
            raise RuntimeError("Rollback-only file changed: " + name)
    ftp.cwd(target.root)
    marker = b"<html><body>POS rollback in progress</body></html>\n"
    if OFFLINE not in ftp.list():
        verified_put(ftp, OFFLINE, marker)
        if target.name == "staging":
            maintenance_check(target.url, marker)
    try:
        sleeper(30 if target.name == "staging" else 15)
        for name, digest in sorted(previous["files"].items()):
            if remote_hash_or_none(ftp, target, name) == digest:
                continue
            if name in newly_managed:
                verify_new_paths(ftp, target, {}, {name: digest})
            directory_for(ftp, target, name)
            verified_put(ftp, PurePosixPath(name).name, payloads[name])
        for name in sorted(removed):
            actual = remote_hash_or_none(ftp, target, name)
            if actual is None:
                continue
            if actual != removed[name]:
                raise RuntimeError("Rollback-only file changed: " + name)
            directory_for(ftp, target, name)
            ftp.delete(PurePosixPath(name).name)
        verify_inventory(ftp, target, previous["files"], removed)
        ftp.cwd(target.root)
        ftp.delete(OFFLINE)
        health_check(target.url)
        publish_state(ftp, target, HEALTHY, state_bytes(target, previous["release"], previous["artifact"],
                                                      "healthy", previous["files"], previous["previous_healthy"], previous["history"]))
        publish_state(ftp, target, CURRENT, state_bytes(target, previous["release"], previous["artifact"],
                                                      "healthy", previous["files"], previous["previous_healthy"], previous["history"]))
        rolled_back = state_bytes(target, current["release"], current["artifact"], "recovered", current["files"],
                                  current["previous_healthy"], current["history"] + ["recovered"])
        publish_state(ftp, target, record_name(expected_current_release), rolled_back)
        return "verified healthy after application-only rollback"
    except Exception:
        try:
            ftp.cwd(target.root)
            if OFFLINE not in ftp.list():
                verified_put(ftp, OFFLINE, marker)
        except Exception:
            pass
        raise
