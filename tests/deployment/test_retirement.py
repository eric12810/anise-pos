"""Offline managed-file retirement and partial-install recovery checks."""
import hashlib
import json
from pathlib import Path, PurePosixPath
import tempfile
import unittest
from unittest import mock

from deployment.v2 import cli, engine, model, recovery_store

STAGING = model.Target("staging", "offline.invalid", "stageposftp", "/stageposftp/wwwroot",
                       "https://pos-staging.loveanise.co.uk", "anisedb")
PRODUCTION = model.Target("production", "offline.invalid", "liveposftp", "/wwwroot",
                          "https://pos.loveanise.co.uk", "anisedatabase")
OLD = "a" * 40
NEW = "b" * 40


class MemoryFTPS:
    """A hierarchy-aware fake with the same relative cwd/list semantics as FTPS."""
    def __init__(self, target=STAGING):
        self.target = target
        self.path = target.root
        self.files = {"web.config": b"private IIS configuration", "appsettings.Production.json": b"private settings",
                      "data/protected.bin": b"persistent data"}
        self.dirs = {"", "data"}
        self.events = []
        self.failure = None

    def _event(self, operation, name):
        self.events.append((operation, name))
        if self.failure and self.failure(operation, name, self.events):
            raise RuntimeError("injected " + operation + " failure")

    def cwd(self, path):
        if path == self.target.root:
            relative = ""
        elif path.startswith(self.target.root + "/"):
            relative = path[len(self.target.root) + 1:]
        else:
            base = self.path.removeprefix(self.target.root).strip("/")
            relative = str(PurePosixPath(base) / path) if base else path
        if relative not in self.dirs:
            raise RuntimeError("Unknown fake directory: " + relative)
        self.path = self.target.root + ("/" + relative if relative else "")

    def _name(self, name):
        base = self.path.removeprefix(self.target.root).strip("/")
        return (base + "/" if base else "") + name

    def list(self):
        self._event("list", self.path)
        base = self.path.removeprefix(self.target.root).strip("/")
        prefix = base + "/" if base else ""
        names = {name[len(prefix):] for name in self.files if name.startswith(prefix)
                 and "/" not in name[len(prefix):]}
        names |= {name[len(prefix):] for name in self.dirs if name.startswith(prefix)
                  and name != base and "/" not in name[len(prefix):]}
        return sorted(names)

    def get(self, name):
        key = self._name(name)
        self._event("get", key)
        return self.files[key]

    def put(self, name, data):
        key = self._name(name)
        self._event("put", key)
        self.files[key] = data

    def delete(self, name):
        key = self._name(name)
        self._event("delete", key)
        del self.files[key]

    def rename(self, source, destination):
        old, new = self._name(source), self._name(destination)
        self._event("rename", old + " -> " + new)
        self.files[new] = self.files.pop(old)

    def mkdir(self, name):
        key = self._name(name)
        self._event("mkdir", key)
        self.dirs.add(key)

    def install_artifact(self, root):
        files, _ = model.package(root)
        for name in files:
            self.files[name] = (Path(root) / name).read_bytes()
            parts = PurePosixPath(name).parts
            for length in range(1, len(parts)):
                self.dirs.add("/".join(parts[:length]))


def artifact(root, contents):
    root = Path(root)
    for name, data in contents.items():
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
    rows = [hashlib.sha256(data).hexdigest() + "  " + name for name, data in sorted(contents.items())]
    (root / "release-manifest.sha256").write_text("\n".join(rows) + "\n")
    model.package(root)
    return root


def seed(ftp, root, release=OLD):
    ftp.install_artifact(root)
    engine.seed(ftp, ftp.target, root, release, health_check=lambda _: None)


def approval(ftp, root, release=NEW):
    current = engine.read_state(ftp, ftp.target, engine.CURRENT)
    files, digest = model.package(root)
    removed = {k: v for k, v in current["files"].items() if k not in files}
    return json.dumps({"version": 1, "environment": ftp.target.name,
                       "source_release": current["release"], "source_artifact_sha256": current["artifact"],
                       "target_release": release, "target_artifact_sha256": digest,
                       "retired_files": removed}, sort_keys=True)


class RetirementTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        base = Path(self.temp.name)
        self.old = artifact(base / "old", {"AnisePOS.Api.dll": b"old api", "wwwroot/pos.html": b"pos",
                                           "legacy-a.dll": b"old a", "legacy-b.dll": b"old b"})
        self.new = artifact(base / "new", {"AnisePOS.Api.dll": b"new api", "wwwroot/pos.html": b"pos",
                                           "new.dll": b"new dependency"})
        self.ftp = MemoryFTPS()
        seed(self.ftp, self.old)
        self.approval = approval(self.ftp, self.new)

    def deploy(self, *, ftp=None, target=None, root=None, release=NEW, approval_text=None,
               source=None, health_check=None):
        ftp = ftp or self.ftp
        target = target or ftp.target
        return engine.staging_deploy(ftp, target, root or self.new, release,
                                     retirement_approval=self.approval if approval_text is None else approval_text,
                                     recovery_artifact=self.old if source is None else source,
                                     health_check=health_check or (lambda _: None),
                                     maintenance_check=lambda *_: None, sleeper=lambda _: None)

    def test_combined_upgrade_and_healthy_rollback_preserve_protected_files(self):
        protected = {k: self.ftp.files[k] for k in ("web.config", "appsettings.Production.json", "data/protected.bin")}
        self.assertEqual(self.deploy(), "verified healthy")
        files, _ = model.package(self.new)
        engine.verify_inventory(self.ftp, STAGING, files, ("legacy-a.dll", "legacy-b.dll"))
        self.assertEqual({k: self.ftp.files[k] for k in protected}, protected)
        reverse = approval(self.ftp, self.old, OLD)
        self.assertIn("verified healthy", engine.rollback_healthy(
            self.ftp, STAGING, self.old, NEW, reverse, health_check=lambda _: None,
            maintenance_check=lambda *_: None, sleeper=lambda _: None))
        old_files, _ = model.package(self.old)
        engine.verify_inventory(self.ftp, STAGING, old_files, ("new.dll",))
        self.assertEqual({k: self.ftp.files[k] for k in protected}, protected)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.CURRENT)["release"], OLD)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.record_name(NEW))["phase"], "recovered")

    def test_approval_must_match_every_release_and_path_field(self):
        original = json.loads(self.approval)
        for field, changed in (("environment", "production"), ("source_release", "c" * 40),
                               ("source_artifact_sha256", "0" * 64), ("target_release", "d" * 40),
                               ("target_artifact_sha256", "0" * 64)):
            with self.subTest(field=field):
                altered = original | {field: changed}
                with self.assertRaises(ValueError):
                    engine.validate_approval(json.dumps(altered), STAGING,
                                             engine.read_state(self.ftp, STAGING, engine.CURRENT),
                                             NEW, model.package(self.new)[1], model.package(self.new)[0])
        for retired in ({}, {"legacy-a.dll": original["retired_files"]["legacy-a.dll"]},
                        original["retired_files"] | {"web.config": "0" * 64},
                        original["retired_files"] | {"../escape": "0" * 64},
                        original["retired_files"] | {"LEGACY-A.DLL": "0" * 64},
                        original["retired_files"] | {"data/protected.bin": "0" * 64},
                        original["retired_files"] | {"unmanaged.dll": "0" * 64},
                        original["retired_files"] | {"legacy-a.dll": "0" * 64}):
            with self.subTest(retired=retired):
                altered = original | {"retired_files": retired}
                with self.assertRaises(ValueError):
                    engine.validate_approval(json.dumps(altered), STAGING,
                                             engine.read_state(self.ftp, STAGING, engine.CURRENT),
                                             NEW, model.package(self.new)[1], model.package(self.new)[0])

    def test_missing_approval_or_source_artifact_stops_before_remote_changes(self):
        before = self.ftp.files.copy()
        with self.assertRaises(ValueError):
            engine.staging_deploy(self.ftp, STAGING, self.new, NEW, health_check=lambda _: None)
        self.assertEqual(self.ftp.files, before)
        for source in ("/missing/artifact", self.new):
            with self.subTest(source=source), self.assertRaises(ValueError):
                self.deploy(source=source)
            self.assertEqual(self.ftp.files, before)
        corrupt = Path(self.temp.name) / "corrupt"
        artifact(corrupt, {"AnisePOS.Api.dll": b"not the old package", "wwwroot/pos.html": b"pos"})
        with self.assertRaises(ValueError):
            self.deploy(source=corrupt)
        self.assertEqual(self.ftp.files, before)

    def test_unmanaged_new_file_even_identical_blocks_before_plan(self):
        for content in (b"unmanaged", b"new dependency"):
            with self.subTest(content=content):
                self.ftp.files["new.dll"] = content
                before = self.ftp.files.copy()
                self.ftp.events.clear()
                with self.assertRaisesRegex(RuntimeError, "already occupied"):
                    self.deploy()
                self.assertEqual(self.ftp.files, before)
                self.assertFalse(any(op in {"put", "delete", "rename", "mkdir"}
                                     for op, _ in self.ftp.events))
                del self.ftp.files["new.dll"]

    def test_case_and_directory_collisions_block_before_plan(self):
        for path, content, directory in (("NEW.dll", b"other", False),
                                          ("New.dll", b"other", False),
                                          ("new.dll", None, True)):
            with self.subTest(path=path):
                (self.ftp.dirs.add(path) if directory else self.ftp.files.__setitem__(path, content))
                before = self.ftp.files.copy()
                with self.assertRaisesRegex(RuntimeError, "collision|occupied"):
                    self.deploy()
                self.assertEqual(self.ftp.files, before)
                (self.ftp.dirs.remove(path) if directory else self.ftp.files.pop(path))
        nested = artifact(Path(self.temp.name) / "nested", {"AnisePOS.Api.dll": b"new",
            "wwwroot/pos.html": b"pos", "newdir/child.dll": b"child",
            "legacy-a.dll": b"old a", "legacy-b.dll": b"old b"})
        self.ftp.dirs.add("NEWDIR")
        with self.assertRaisesRegex(RuntimeError, "Case-insensitive"):
            engine.staging_deploy(self.ftp, STAGING, nested, NEW, health_check=lambda _: None)

    def test_source_target_case_only_rename_and_windows_alias_rejected(self):
        renamed = artifact(Path(self.temp.name) / "renamed", {"AnisePOS.Api.dll": b"new",
            "wwwroot/pos.html": b"pos", "LEGACY-A.DLL": b"same", "legacy-b.dll": b"old b"})
        with self.assertRaisesRegex(ValueError, "Case-insensitive"):
            engine.verify_new_paths(self.ftp, STAGING, model.package(self.old)[0], model.package(renamed)[0])
        for name in ("CON.dll", "nul.txt", "LPT1", "COM9.config", "file~1.dll", "foo."):
            with self.subTest(name=name), self.assertRaises(ValueError):
                model.safe_name(name)
        self.ftp.files["NEW~1.DLL"] = b"alias"
        with self.assertRaisesRegex(RuntimeError, "Ambiguous"):
            self.deploy()

    def test_remote_listing_failure_and_late_collision_stop_safely(self):
        before = self.ftp.files.copy()
        self.ftp.failure = lambda op, name, _: op == "list" and name == STAGING.root
        with self.assertRaisesRegex(RuntimeError, "injected list"):
            self.deploy()
        self.assertEqual(self.ftp.files, before)
        self.ftp.failure = None
        def inject(*_):
            self.ftp.files["new.dll"] = b"late unmanaged"
        with self.assertRaisesRegex(RuntimeError, "already occupied"):
            engine.staging_deploy(self.ftp, STAGING, self.new, NEW,
                retirement_approval=self.approval, recovery_artifact=self.old,
                health_check=lambda _: None, maintenance_check=inject, sleeper=lambda _: None)
        self.assertEqual(self.ftp.files["new.dll"], b"late unmanaged")
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertIn("legacy-a.dll", self.ftp.files)

    def test_wrong_hosted_source_identity_stops_before_plan(self):
        before = self.ftp.files.copy()
        with self.assertRaisesRegex(RuntimeError, "Hosted healthy source"):
            engine.staging_deploy(self.ftp, STAGING, self.new, NEW,
                retirement_approval=self.approval, recovery_artifact=self.old,
                expected_source_release="c" * 40, expected_source_artifact="0" * 64)
        self.assertEqual(self.ftp.files, before)

    def test_remote_retired_hash_must_match_before_offline_marker(self):
        self.ftp.files["legacy-a.dll"] = b"external change"
        before = self.ftp.files.copy()
        with self.assertRaisesRegex(RuntimeError, "changed before retirement"):
            self.deploy()
        self.assertEqual(self.ftp.files, before)

    def test_case_collisions_rejected_by_package_and_state(self):
        with self.assertRaisesRegex(ValueError, "Case-insensitive"):
            model.distinct_paths(("A.dll", "a.dll"))
        state = json.loads(model.state_bytes(STAGING, OLD, "0" * 64, "healthy",
                                            {"A.dll": "0" * 64, "a.dll": "1" * 64}))
        with self.assertRaisesRegex(ValueError, "Case-insensitive"):
            model.parse_state(json.dumps(state).encode(), STAGING)

    def test_missing_target_only_file_is_recoverable_after_failed_upload(self):
        self.ftp.failure = lambda op, name, _: op == "put" and name == "new.dll"
        with self.assertRaisesRegex(RuntimeError, "injected"):
            self.deploy()
        self.ftp.failure = None
        self.assertNotIn("new.dll", self.ftp.files)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertIn("verified healthy", engine.staging_recover(
            self.ftp, STAGING, self.old, NEW, health_check=lambda _: None, sleeper=lambda _: None))
        engine.verify_inventory(self.ftp, STAGING, model.package(self.old)[0], ("new.dll",))
        self.assertEqual(engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                               health_check=lambda _: None, sleeper=lambda _: None), "already recovered")

    def test_partial_retirement_recovers_all_source_dependencies(self):
        self.ftp.failure = lambda op, name, _: op == "delete" and name == "legacy-b.dll"
        with self.assertRaisesRegex(RuntimeError, "injected"):
            self.deploy()
        self.assertNotIn("legacy-a.dll", self.ftp.files)
        self.ftp.failure = None
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, sleeper=lambda _: None)
        engine.verify_inventory(self.ftp, STAGING, model.package(self.old)[0], ("new.dll",))

    def test_unexpected_target_only_or_source_bytes_block_recovery(self):
        self.ftp.failure = lambda op, name, _: op == "put" and name == "new.dll"
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.ftp.failure = None
        self.ftp.files["new.dll"] = b"untrusted"
        with self.assertRaisesRegex(RuntimeError, "Failed-release-only file changed"):
            engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                   health_check=lambda _: None, sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.ftp.files.pop("new.dll")
        self.ftp.files["AnisePOS.Api.dll"] = b"untrusted"
        with self.assertRaisesRegex(RuntimeError, "unverifiable contents"):
            engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                   health_check=lambda _: None, sleeper=lambda _: None)

    def test_failed_health_keeps_source_pointer_and_recovers(self):
        with self.assertRaisesRegex(RuntimeError, "startup failed"):
            self.deploy(health_check=lambda _: (_ for _ in ()).throw(RuntimeError("startup failed")))
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], OLD)
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, sleeper=lambda _: None)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.CURRENT)["release"], OLD)

    def test_production_upgrade_and_healthy_rollback_require_archive_and_approval(self):
        ftp = MemoryFTPS(PRODUCTION)
        seed(ftp, self.old)
        archive = Path(self.temp.name) / "production-before.zip"
        engine.backup_current(ftp, PRODUCTION, archive)
        signed = approval(ftp, self.new)
        self.assertEqual(engine.deploy(ftp, PRODUCTION, self.new, NEW, retirement_approval=signed,
                                       recovery_artifact=archive, health_check=lambda _: None,
                                       sleeper=lambda _: None), "verified healthy")
        reverse = approval(ftp, self.old, OLD)
        engine.rollback_healthy(ftp, PRODUCTION, archive, NEW, reverse,
                                health_check=lambda _: None, sleeper=lambda _: None)
        engine.verify_inventory(ftp, PRODUCTION, model.package(self.old)[0], ("new.dll",))
        self.assertEqual(ftp.files["web.config"], b"private IIS configuration")

    def test_corrupt_archive_is_rejected_before_change(self):
        ftp = MemoryFTPS(PRODUCTION)
        seed(ftp, self.old)
        archive = Path(self.temp.name) / "production-before.zip"
        engine.backup_current(ftp, PRODUCTION, archive)
        archive.write_bytes(archive.read_bytes()[:-20])
        before = ftp.files.copy()
        with self.assertRaises(ValueError):
            engine.deploy(ftp, PRODUCTION, self.new, NEW,
                          retirement_approval=approval(ftp, self.new),
                          recovery_artifact=archive, health_check=lambda _: None)
        self.assertEqual(ftp.files, before)

    def test_persistent_store_retains_exact_package_and_rejects_corruption(self):
        store = Path(self.temp.name) / "protected-store"
        store.mkdir()
        digest = model.package(self.old)[1]
        retained = recovery_store.retain(store, self.old, "staging", OLD)
        self.assertEqual(retained, recovery_store.resolve(store, "staging", OLD, digest))
        self.assertEqual(retained, recovery_store.retain(store, self.old, "staging", OLD))
        with self.assertRaises(ValueError):
            recovery_store.resolve(store, "production", OLD, digest)
        with self.assertRaises(ValueError):
            recovery_store.resolve(store, "staging", NEW, digest)
        (retained / "legacy-a.dll").write_bytes(b"corrupt")
        with self.assertRaises(ValueError):
            recovery_store.resolve(store, "staging", OLD, digest)

    def test_cli_requires_protected_persistent_store_for_retirement(self):
        with mock.patch.dict("os.environ", {}, clear=True):
            with self.assertRaisesRegex(ValueError, "persistent recovery store"):
                cli.protected_recovery_path("staging", self.approval)
        store = Path(self.temp.name) / "protected-store"
        store.mkdir()
        recovery_store.retain(store, self.old, "staging", OLD)
        recovery_store.retain(store, self.new, "staging", NEW)
        with mock.patch.dict("os.environ", {"V2_STAGING_RECOVERY_STORE_ROOT": str(store)}):
            self.assertEqual(cli.protected_recovery_path("staging", self.approval),
                             recovery_store.resolve(store, "staging", OLD, model.package(self.old)[1]))
            with self.assertRaises(ValueError):
                cli.protected_recovery_path("production", self.approval)

    def test_cli_passes_only_verified_store_artifact_to_staging_engine(self):
        store = Path(self.temp.name) / "protected-store"
        store.mkdir()
        retained = recovery_store.retain(store, self.old, "staging", OLD)
        recovery_store.retain(store, self.new, "staging", NEW)
        signed = Path(self.temp.name) / "protected-approval.json"
        signed.write_text(self.approval)
        settings = {"V2_ACTIVATED": "yes", "V2_STAGING_RECOVERY_STORE_ROOT": str(store)}
        with mock.patch.dict("os.environ", settings), mock.patch.object(cli, "target_from_env", return_value=STAGING), \
             mock.patch.object(cli, "CurlFTPS") as ftps, mock.patch.object(cli, "staging_deploy", return_value="verified healthy") as deploy:
            cli.main(["staging-deploy", "--environment", "staging", "--artifact", str(self.new),
                      "--release", NEW, "--retirement-approval", str(signed)])
        self.assertTrue(ftps.called)
        self.assertEqual(deploy.call_args.kwargs["recovery_artifact"], retained)
        self.assertEqual(deploy.call_args.kwargs["retirement_approval"], self.approval)
        sink = deploy.call_args.kwargs["evidence_sink"]
        sink(b'{"plan":"verified"}\n')
        evidence = list((store / recovery_store.entry_name("staging", NEW, model.package(self.new)[1]) /
                         "evidence").glob("*.json"))
        self.assertEqual(len(evidence), 2)  # protected approval and installation plan
        with mock.patch.dict("os.environ", {"V2_ACTIVATED": "yes"}, clear=True), \
             mock.patch.object(cli, "target_from_env", return_value=STAGING), \
             mock.patch.object(cli, "CurlFTPS") as ftps:
            with self.assertRaisesRegex(ValueError, "persistent recovery store"):
                cli.main(["staging-deploy", "--environment", "staging", "--artifact", str(self.new),
                          "--release", NEW, "--retirement-approval", str(signed)])
            ftps.assert_not_called()

    def test_duplicate_json_keys_and_noncanonical_paths_are_rejected(self):
        with self.assertRaisesRegex(ValueError, "Duplicate JSON key"):
            model.strict_json('{"retired_files":{"a.dll":"0","a.dll":"1"}}')
        for path in ("a//b.dll", "a/./b.dll", "a/../b.dll", "web.config", "data/key.bin"):
            with self.subTest(path=path), self.assertRaises(ValueError):
                model.safe_name(path)
        collision = Path(self.temp.name) / "case-collision"
        artifact(collision, {"AnisePOS.Api.dll": b"api", "wwwroot/pos.html": b"pos", "A.dll": b"same"})
        (collision / "a.dll").write_bytes(b"same")
        with (collision / "release-manifest.sha256").open("a") as manifest:
            manifest.write(hashlib.sha256(b"same").hexdigest() + "  a.dll\n")
        with self.assertRaisesRegex(ValueError, "Case-insensitive"):
            model.package(collision)

    def test_recovery_can_resume_after_partial_restore(self):
        self.ftp.failure = lambda op, name, _: op == "delete" and name == "legacy-b.dll"
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.ftp.failure = lambda op, name, _: op == "put" and name == "legacy-a.dll"
        with self.assertRaises(RuntimeError):
            engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                   health_check=lambda _: None, sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.ftp.failure = None
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, sleeper=lambda _: None)
        engine.verify_inventory(self.ftp, STAGING, model.package(self.old)[0], ("new.dll",))

    def test_state_publication_interruption_keeps_site_blocked(self):
        self.ftp.failure = lambda op, name, _: op == "rename" and engine.record_name(NEW) in name
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], OLD)
        self.ftp.failure = None
        with self.assertRaisesRegex(RuntimeError, "release-state publication"):
            engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                   health_check=lambda _: None, sleeper=lambda _: None)

    def test_final_inventory_failure_keeps_offline_marker(self):
        # The final readback is the first download of an unchanged file after
        # retirement; corrupt only that read, never the underlying fake bytes.
        real_get = self.ftp.get
        def changed_read(name):
            value = real_get(name)
            if self.ftp._name(name) == "wwwroot/pos.html" and "legacy-b.dll" not in self.ftp.files:
                return b"incorrect download"
            return value
        with mock.patch.object(self.ftp, "get", side_effect=changed_read):
            with self.assertRaisesRegex(RuntimeError, "Installed managed file"):
                self.deploy()
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], OLD)

    def test_health_failure_after_healthy_rollback_keeps_marker_and_pointer(self):
        self.deploy()
        reverse = approval(self.ftp, self.old, OLD)
        with self.assertRaisesRegex(RuntimeError, "rollback health"):
            engine.rollback_healthy(self.ftp, STAGING, self.old, NEW, reverse,
                                    health_check=lambda _: (_ for _ in ()).throw(RuntimeError("rollback health")),
                                    maintenance_check=lambda *_: None, sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], NEW)
        engine.rollback_healthy(self.ftp, STAGING, self.old, NEW, reverse,
                                health_check=lambda _: None, maintenance_check=lambda *_: None,
                                sleeper=lambda _: None)
        engine.verify_inventory(self.ftp, STAGING, model.package(self.old)[0], ("new.dll",))

    def test_removed_only_release_still_requires_exact_approval(self):
        reduced = artifact(Path(self.temp.name) / "reduced", {
            "AnisePOS.Api.dll": b"old api", "wwwroot/pos.html": b"pos", "legacy-b.dll": b"old b"})
        approved = approval(self.ftp, reduced)
        self.assertEqual(self.deploy(root=reduced, approval_text=approved), "verified healthy")
        engine.verify_inventory(self.ftp, STAGING, model.package(reduced)[0], ("legacy-a.dll",))

    def test_approval_for_one_artifact_cannot_authorize_another(self):
        altered = artifact(Path(self.temp.name) / "altered", {
            "AnisePOS.Api.dll": b"another api", "wwwroot/pos.html": b"pos", "new.dll": b"new dependency"})
        before = self.ftp.files.copy()
        with self.assertRaises(ValueError):
            self.deploy(root=altered)
        self.assertEqual(self.ftp.files, before)

    def test_plan_upload_failure_precedes_application_changes(self):
        self.ftp.failure = lambda op, name, _: op == "put" and name == engine.plan_name(NEW) + ".pending"
        before = self.ftp.files.copy()
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.assertEqual(self.ftp.files, before)
        self.assertNotIn(engine.OFFLINE, self.ftp.files)

    def test_unconfirmed_maintenance_keeps_marker_and_healthy_source(self):
        with self.assertRaisesRegex(RuntimeError, "maintenance unavailable"):
            engine.staging_deploy(self.ftp, STAGING, self.new, NEW,
                                  retirement_approval=self.approval, recovery_artifact=self.old,
                                  health_check=lambda _: None,
                                  maintenance_check=lambda *_: (_ for _ in ()).throw(RuntimeError("maintenance unavailable")),
                                  sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], OLD)

    def test_failed_upload_of_overwritten_file_recovers_original(self):
        self.ftp.failure = lambda op, name, _: op == "put" and name == "AnisePOS.Api.dll"
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.ftp.failure = None
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, sleeper=lambda _: None)
        self.assertEqual(self.ftp.files["AnisePOS.Api.dll"], b"old api")

    def test_repeated_deployment_of_recovered_release_is_rejected(self):
        self.ftp.failure = lambda op, name, _: op == "put" and name == "new.dll"
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.ftp.failure = None
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, sleeper=lambda _: None)
        with self.assertRaisesRegex(RuntimeError, "history"):
            self.deploy()

    def test_production_failed_retirement_rolls_back_from_verified_archive(self):
        ftp = MemoryFTPS(PRODUCTION)
        seed(ftp, self.old)
        archive = Path(self.temp.name) / "production-before.zip"
        engine.backup_current(ftp, PRODUCTION, archive)
        with self.assertRaisesRegex(RuntimeError, "startup failure"):
            engine.deploy(ftp, PRODUCTION, self.new, NEW,
                          retirement_approval=approval(ftp, self.new), recovery_artifact=archive,
                          health_check=lambda _: (_ for _ in ()).throw(RuntimeError("startup failure")),
                          sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, ftp.files)
        engine.rollback(ftp, PRODUCTION, archive, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        engine.verify_inventory(ftp, PRODUCTION, model.package(self.old)[0], ("new.dll",))

    def test_lost_listing_during_retirement_keeps_offline_marker(self):
        self.ftp.failure = lambda op, name, events: op == "list" and "legacy-a.dll" not in self.ftp.files
        with self.assertRaises(RuntimeError):
            self.deploy()
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.HEALTHY)["release"], OLD)

    def test_staging_recovers_plan_only_process_termination(self):
        source = engine.read_state(self.ftp, STAGING, engine.CURRENT)
        files, digest = model.package(self.new)
        removed, approval_digest = engine.validate_approval(self.approval, STAGING, source, NEW, digest, files)
        self.ftp.files[engine.plan_name(NEW)] = engine.plan_bytes(STAGING, source, NEW, digest, files,
                                                                  removed, approval_digest)
        self.ftp.files["AnisePOS.Api.dll"] = b"new api"  # upload completed; state record never published
        # Process died after marker removal but before health/state publication.
        engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                               health_check=lambda _: None, maintenance_check=lambda *_: None,
                               sleeper=lambda _: None)
        engine.verify_inventory(self.ftp, STAGING, model.package(self.old)[0], ("new.dll",))
        self.assertEqual(engine.read_state(self.ftp, STAGING, engine.record_name(NEW))["phase"], "recovered")

    def test_production_recovers_plan_only_process_termination(self):
        ftp = MemoryFTPS(PRODUCTION)
        seed(ftp, self.old)
        archive = Path(self.temp.name) / "production-before.zip"
        engine.backup_current(ftp, PRODUCTION, archive)
        source = engine.read_state(ftp, PRODUCTION, engine.CURRENT)
        files, digest = model.package(self.new)
        signed = approval(ftp, self.new)
        removed, approval_digest = engine.validate_approval(signed, PRODUCTION, source, NEW, digest, files)
        ftp.files[engine.plan_name(NEW)] = engine.plan_bytes(PRODUCTION, source, NEW, digest, files,
                                                             removed, approval_digest)
        ftp.files["AnisePOS.Api.dll"] = b"new api"
        engine.rollback(ftp, PRODUCTION, archive, NEW, health_check=lambda _: None,
                        sleeper=lambda _: None)
        engine.verify_inventory(ftp, PRODUCTION, model.package(self.old)[0], ("new.dll",))
        self.assertEqual(engine.read_state(ftp, PRODUCTION, engine.record_name(NEW))["phase"], "recovered")

    def test_recovery_state_publication_failure_restores_marker(self):
        with self.assertRaises(RuntimeError):
            self.deploy(health_check=lambda _: (_ for _ in ()).throw(RuntimeError("health failed")))
        self.ftp.failure = lambda op, name, _: op == "rename" and engine.CURRENT in name
        with self.assertRaises(RuntimeError):
            engine.staging_recover(self.ftp, STAGING, self.old, NEW,
                                   health_check=lambda _: None, sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)

    def test_healthy_rollback_state_failure_blocks_normal_deploy(self):
        self.deploy()
        reverse = approval(self.ftp, self.old, OLD)
        self.ftp.failure = lambda op, name, _: op == "rename" and engine.CURRENT in name
        with self.assertRaises(RuntimeError):
            engine.rollback_healthy(self.ftp, STAGING, self.old, NEW, reverse,
                                    health_check=lambda _: None, maintenance_check=lambda *_: None,
                                    sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, self.ftp.files)
        self.ftp.failure = None
        with self.assertRaises(RuntimeError):
            engine.inspect(self.ftp, STAGING)


if __name__ == "__main__":
    unittest.main()
