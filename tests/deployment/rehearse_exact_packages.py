"""Offline V2 upgrade/recovery rehearsal using a downloaded exact source package."""
import argparse
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from deployment.v2 import engine, model
from test_retirement import MemoryFTPS, STAGING, approval, seed


def run(source, target, source_release, target_release):
    old_files, old_manifest = model.package(source)
    new_files, new_manifest = model.package(target)
    protected_names = ("web.config", "appsettings.Production.json", "data/protected.bin")
    ftp = MemoryFTPS()
    protected = {name: ftp.files[name] for name in protected_names}
    seed(ftp, source, source_release)
    proposal = approval(ftp, target, target_release)
    added = sorted(set(new_files) - set(old_files))
    if added:
        occupied = MemoryFTPS()
        seed(occupied, source, source_release)
        occupied.files[added[0]] = (Path(target) / added[0]).read_bytes()
        before = occupied.files.copy()
        try:
            engine.staging_deploy(occupied, STAGING, target, target_release,
                                  retirement_approval=approval(occupied, target, target_release),
                                  recovery_artifact=source, health_check=lambda _: None,
                                  maintenance_check=lambda *_: None, sleeper=lambda _: None)
            raise RuntimeError("Occupied new path was accepted")
        except RuntimeError as error:
            if "already occupied" not in str(error):
                raise
        if occupied.files != before:
            raise RuntimeError("Collision rejection changed remote files")
    engine.staging_deploy(ftp, STAGING, target, target_release,
                          retirement_approval=proposal, recovery_artifact=source,
                          health_check=lambda _: None, maintenance_check=lambda *_: None,
                          sleeper=lambda _: None)
    engine.verify_inventory(ftp, STAGING, new_files, set(old_files) - set(new_files))
    reverse = approval(ftp, source, source_release)
    engine.rollback_healthy(ftp, STAGING, source, target_release, reverse,
                            health_check=lambda _: None, maintenance_check=lambda *_: None,
                            sleeper=lambda _: None)
    engine.verify_inventory(ftp, STAGING, old_files, set(new_files) - set(old_files))
    if {name: ftp.files[name] for name in protected_names} != protected:
        raise RuntimeError("Protected or unmanaged file changed during rehearsal")

    interrupted = MemoryFTPS()
    seed(interrupted, source, source_release)
    proposal = approval(interrupted, target, target_release)
    interrupted.failure = lambda operation, name, _: operation == "put" and name == "AnisePOS.Api.dll"
    try:
        engine.staging_deploy(interrupted, STAGING, target, target_release,
                              retirement_approval=proposal, recovery_artifact=source,
                              health_check=lambda _: None, maintenance_check=lambda *_: None,
                              sleeper=lambda _: None)
        raise RuntimeError("Failure injection did not stop the upgrade")
    except RuntimeError as error:
        if not str(error).startswith("injected"):
            raise
    interrupted.failure = None
    engine.staging_recover(interrupted, STAGING, source, target_release,
                           health_check=lambda _: None, maintenance_check=lambda *_: None,
                           sleeper=lambda _: None)
    engine.verify_inventory(interrupted, STAGING, old_files, set(new_files) - set(old_files))
    if {name: interrupted.files[name] for name in protected_names} != protected:
        raise RuntimeError("Protected or unmanaged file changed during recovery")
    return {"source_release": source_release, "source_manifest": old_manifest, "source_files": len(old_files),
            "target_release": target_release, "target_manifest": new_manifest, "target_files": len(new_files),
            "upgrade_retired": len(set(old_files) - set(new_files)),
            "rollback_retired": len(set(new_files) - set(old_files)),
            "upgrade": "PASS", "rollback": "PASS", "interrupted_recovery": "PASS",
            "occupied_new_path_rejected": "PASS" if added else "NOT APPLICABLE",
            "protected_preserved": True, "health": "simulated"}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--target", type=Path, required=True)
    parser.add_argument("--source-release", required=True)
    parser.add_argument("--target-release", required=True)
    args = parser.parse_args()
    print(json.dumps(run(args.source, args.target, args.source_release, args.target_release), indent=2))


if __name__ == "__main__":
    main()
