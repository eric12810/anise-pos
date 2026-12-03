import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest import mock
from urllib.error import HTTPError
from zipfile import ZipFile

from deployment.v2 import cli, engine, model, preflight, transport

TARGET = model.Target("staging", "wsuk32.pronameserver.com", "stageposftp", "/stageposftp/wwwroot",
                      "https://pos-staging.loveanise.co.uk", "anisedb")
PROD = model.Target("production", "wsuk32.pronameserver.com", "liveposftp", "/wwwroot",
                    "https://pos.loveanise.co.uk", "anisedatabase")
OLD = "a" * 40
NEW = "b" * 40


class CliSeedGuards(unittest.TestCase):
    def run_seed(self, environment, *, activated="", approval=""):
        target = TARGET if environment == "staging" else PROD
        settings = {"V2_ACTIVATED": activated, "V2_SEED_APPROVAL": approval}
        with mock.patch.dict(os.environ, settings), \
             mock.patch.object(cli, "target_from_env", return_value=target), \
             mock.patch.object(cli, "package", return_value=({}, "digest")), \
             mock.patch.object(cli, "CurlFTPS") as ftps, \
             mock.patch.object(cli, "seed") as seed, \
             mock.patch.object(cli, "validate_evidence"):
            args = ["seed", "--environment", environment, "--release", OLD]
            if environment == "production":
                args += ["--evidence", __file__]
            try:
                cli.main(args)
                error = None
            except ValueError as exc:
                error = exc
            return error, ftps.called, seed.called

    def test_unapproved_staging_seed_is_rejected_before_ftps(self):
        error, ftps, seed = self.run_seed("staging")
        self.assertIsNotNone(error)
        self.assertFalse(ftps)
        self.assertFalse(seed)

    def test_approved_staging_seed_allowed_before_activation(self):
        error, ftps, seed = self.run_seed("staging", approval="SEED POS V2 BASELINE")
        self.assertIsNone(error)
        self.assertTrue(ftps)
        self.assertTrue(seed)

    def test_production_seed_still_requires_activation_and_approval(self):
        self.assertFalse(self.run_seed("production", approval="SEED POS V2 BASELINE")[2])
        self.assertFalse(self.run_seed("production", activated="yes")[2])
        self.assertTrue(self.run_seed("production", activated="yes", approval="SEED POS V2 BASELINE")[2])

    def test_deploy_still_requires_activation(self):
        with mock.patch.dict(os.environ, {"V2_ACTIVATED": ""}), \
             mock.patch.object(cli, "target_from_env", return_value=TARGET), \
             mock.patch.object(cli, "package", return_value=({}, "digest")), \
             mock.patch.object(cli, "CurlFTPS") as ftps:
            with self.assertRaisesRegex(ValueError, "dormant"):
                cli.main(["deploy", "--environment", "staging", "--release", OLD])
            ftps.assert_not_called()

    def test_fast_commands_reject_production_before_ftps(self):
        for command in ("staging-deploy", "staging-recover"):
            with self.subTest(command=command), mock.patch.object(cli, "target_from_env", return_value=PROD), \
                 mock.patch.object(cli, "CurlFTPS") as ftps:
                with self.assertRaisesRegex(ValueError, "staging target"):
                    cli.main([command, "--environment", "production", "--release", OLD])
                ftps.assert_not_called()

    def test_production_rollback_still_requires_activation(self):
        with mock.patch.dict(os.environ, {"V2_ACTIVATED": "", "V2_ROLLBACK_APPROVAL": "ROLLBACK POS PRODUCTION"}), \
             mock.patch.object(cli, "target_from_env", return_value=PROD), \
             mock.patch.object(cli, "CurlFTPS") as ftps:
            with self.assertRaisesRegex(ValueError, "rollback approval"):
                cli.main(["rollback", "--environment", "production", "--release", OLD, "--archive", "backup.zip"])
            ftps.assert_not_called()


class CallerIdOneReleaseOverride(unittest.TestCase):
    def test_override_requires_exact_run_artifact_and_command(self):
        settings = {
            "V2_CALLER_ID_PREFLIGHT_OVERRIDE": "CALLER ID PRODUCTION RELEASE",
            "STAGING_RUN_ID": cli.CALLER_ID_STAGING_RUN,
        }
        with mock.patch.dict(os.environ, settings):
            for command in ("preflight", "backup", "deploy"):
                self.assertTrue(cli.caller_id_preflight_override(PROD, cli.CALLER_ID_ARTIFACT_SHA256, command))
            self.assertFalse(cli.caller_id_preflight_override(PROD, "0" * 64, "deploy"))
            self.assertFalse(cli.caller_id_preflight_override(TARGET, cli.CALLER_ID_ARTIFACT_SHA256, "deploy"))
            self.assertFalse(cli.caller_id_preflight_override(PROD, cli.CALLER_ID_ARTIFACT_SHA256, "seed"))
        with mock.patch.dict(os.environ, {**settings, "STAGING_RUN_ID": "47131159227"}):
            self.assertFalse(cli.caller_id_preflight_override(PROD, cli.CALLER_ID_ARTIFACT_SHA256, "deploy"))
        with mock.patch.dict(os.environ, {**settings, "V2_CALLER_ID_PREFLIGHT_OVERRIDE": ""}):
            self.assertFalse(cli.caller_id_preflight_override(PROD, cli.CALLER_ID_ARTIFACT_SHA256, "deploy"))


class FakeFTP:
    def __init__(self, target=TARGET):
        self.target = target
        self.path = target.root
        self.files = {"web.config": b"hosted config"}
        self.dirs = {"wwwroot"}
        self.fail_put = None

    def cwd(self, path):
        if path == self.target.root:
            self.path = path
        elif path in self.dirs:
            self.path = self.target.root + "/" + path
        else:
            raise ValueError("Unknown directory")

    def _name(self, name):
        prefix = self.path.removeprefix(self.target.root).strip("/")
        return (prefix + "/" if prefix else "") + name

    def list(self):
        prefix = self.path.removeprefix(self.target.root).strip("/")
        if prefix:
            prefix += "/"
        return [x[len(prefix):] for x in self.files if x.startswith(prefix) and "/" not in x[len(prefix):]] + [
            x for x in self.dirs if "/" not in x and not prefix]

    def get(self, name):
        return self.files[self._name(name)]

    def put(self, name, data):
        if self.fail_put == name:
            raise OSError("simulated upload failure")
        self.files[self._name(name)] = data

    def delete(self, name):
        del self.files[self._name(name)]

    def rename(self, source, destination):
        self.files[self._name(destination)] = self.files.pop(self._name(source))

    def mkdir(self, name):
        self.dirs.add(name)


def artifact(tmp, dll=b"old"):
    root = Path(tmp)
    (root / "wwwroot").mkdir(parents=True, exist_ok=True)
    (root / "AnisePOS.Api.dll").write_bytes(dll)
    (root / "wwwroot/pos.html").write_bytes(b"pos")
    rows = []
    for name in ("AnisePOS.Api.dll", "wwwroot/pos.html"):
        rows.append(hashlib.sha256((root / name).read_bytes()).hexdigest() + "  " + name)
    (root / "release-manifest.sha256").write_text("\n".join(rows) + "\n")
    return root


def baseline(ftp, root, release=OLD):
    files, digest = model.package(root)
    ftp.files.update({name: (root / name).read_bytes() for name in files})
    raw = model.state_bytes(ftp.target, release, digest, "healthy", files)
    for name in (engine.CURRENT, engine.HEALTHY, engine.record_name(release)):
        ftp.files[name] = raw


class V2Tests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = artifact(Path(self.temp.name) / "package")

    def test_package_rejects_config_and_unlisted_files(self):
        model.package(self.root)
        (self.root / "appsettings.Production.json").write_text("{}")
        with self.assertRaises(ValueError):
            model.package(self.root)
        (self.root / "appsettings.Production.json").unlink()
        (self.root / "release-manifest.sha256").write_text("0" * 64 + "  web.config\n")
        with self.assertRaises(ValueError):
            model.package(self.root)

    def test_package_rejects_unlisted_symlink(self):
        (self.root / "wwwroot/linked").symlink_to(self.root / "AnisePOS.Api.dll")
        with self.assertRaises(ValueError):
            model.package(self.root)

    def test_seed_verifies_live_bytes_and_health_before_writing_state(self):
        ftp = FakeFTP()
        with self.assertRaises(RuntimeError):
            engine.seed(ftp, TARGET, self.root, OLD, health_check=lambda _: None)
        self.assertNotIn(engine.CURRENT, ftp.files)
        for name in model.package(self.root)[0]:
            ftp.files[name] = (self.root / name).read_bytes()
        engine.seed(ftp, TARGET, self.root, OLD, health_check=lambda _: None)
        self.assertEqual(model.parse_state(ftp.files[engine.CURRENT], TARGET)["phase"], "healthy")

    def test_seed_rejects_other_pending_release_before_writing(self):
        ftp = FakeFTP()
        for name in model.package(self.root)[0]:
            ftp.files[name] = (self.root / name).read_bytes()
        ftp.files[engine.record_name(NEW) + ".pending"] = b"interrupted"
        with self.assertRaisesRegex(RuntimeError, "clean, unseeded"):
            engine.seed(ftp, TARGET, self.root, OLD, health_check=lambda _: None)
        self.assertNotIn(engine.CURRENT, ftp.files)

    def test_upload_failure_keeps_maintenance_and_healthy_pointer(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        new = artifact(Path(self.temp.name) / "new", b"new")
        ftp.fail_put = "AnisePOS.Api.dll"
        with self.assertRaises(OSError):
            engine.deploy(ftp, TARGET, new, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, ftp.files)
        self.assertEqual(model.parse_state(ftp.files[engine.HEALTHY], TARGET)["release"], OLD)
        self.assertEqual(model.parse_state(ftp.files[engine.record_name(NEW)], TARGET)["phase"], "failed")

    def test_deploy_skips_only_preverified_unchanged_files(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        with mock.patch.object(ftp, "put", wraps=ftp.put) as put:
            engine.deploy(ftp, TARGET, replacement, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        uploaded = [call.args[0] for call in put.call_args_list]
        self.assertIn("AnisePOS.Api.dll", uploaded)
        self.assertNotIn("pos.html", uploaded)
        self.assertEqual(ftp.files["wwwroot/pos.html"], b"pos")

    def test_deploy_rejects_drift_before_skipping_unchanged_file(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        ftp.files["wwwroot/pos.html"] = b"unexpected change"
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        with mock.patch.object(ftp, "put", wraps=ftp.put) as put:
            with self.assertRaisesRegex(RuntimeError, "changed since healthy baseline"):
                engine.deploy(ftp, TARGET, replacement, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        put.assert_not_called()

    def test_staging_deploy_reads_no_unchanged_application_files(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        with mock.patch.object(ftp, "get", wraps=ftp.get) as get:
            engine.staging_deploy(ftp, TARGET, replacement, NEW, health_check=lambda _: None,
                                  maintenance_check=lambda *_: None, sleeper=lambda _: None)
        downloaded = [call.args[0] for call in get.call_args_list]
        self.assertNotIn("wwwroot/pos.html", downloaded)
        self.assertEqual(ftp.files["AnisePOS.Api.dll"], b"new")
        self.assertEqual(ftp.files["wwwroot/pos.html"], b"pos")

    def test_verified_upload_retries_four_times_with_staging_backoff(self):
        ftp = FakeFTP()
        real_put = ftp.put
        attempts = 0
        def flaky_put(name, content):
            nonlocal attempts
            attempts += 1
            if attempts <= 4:
                raise RuntimeError("FTPS operation failed (curl exit 18)")
            real_put(name, content)
        with mock.patch.object(ftp, "put", side_effect=flaky_put), mock.patch.object(engine.time, "sleep") as sleep:
            engine.verified_put(ftp, "retry.txt", b"verified")
        self.assertEqual(attempts, 5)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [5, 10, 20, 30])
        self.assertEqual(ftp.files["retry.txt"], b"verified")

    def test_verified_upload_exhausts_staging_attempts_without_weakening_checks(self):
        ftp = FakeFTP()
        with mock.patch.object(ftp, "put", side_effect=RuntimeError("FTPS operation failed (curl exit 25)")) as put, \
             mock.patch.object(engine.time, "sleep") as sleep:
            with self.assertRaisesRegex(RuntimeError, "curl exit 25"):
                engine.verified_put(ftp, "retry.txt", b"verified")
        self.assertEqual(put.call_count, 5)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [5, 10, 20, 30])

        ftp = FakeFTP(PROD)
        with mock.patch.object(ftp, "put", side_effect=RuntimeError("FTPS operation failed (curl exit 25)")) as put, \
             mock.patch.object(engine.time, "sleep") as sleep:
            with self.assertRaisesRegex(RuntimeError, "curl exit 25"):
                engine.verified_put(ftp, "retry.txt", b"verified")
        put.assert_called_once()
        sleep.assert_not_called()

    def test_verified_upload_keeps_retry_eligibility_and_hash_verification(self):
        ftp = FakeFTP()
        with mock.patch.object(ftp, "put", side_effect=RuntimeError("Unrelated failure")) as put, \
             mock.patch.object(engine.time, "sleep") as sleep:
            with self.assertRaisesRegex(RuntimeError, "Unrelated failure"):
                engine.verified_put(ftp, "retry.txt", b"verified")
        put.assert_called_once()
        sleep.assert_not_called()

        real_get = ftp.get
        reads = 0
        def corrupted_first_read(name):
            nonlocal reads
            reads += 1
            return b"corrupt" if reads == 1 else real_get(name)
        with mock.patch.object(ftp, "get", side_effect=corrupted_first_read), \
             mock.patch.object(engine.time, "sleep") as sleep:
            engine.verified_put(ftp, "retry.txt", b"verified")
        self.assertEqual(reads, 2)
        sleep.assert_called_once_with(5)

    def test_maintenance_poll_accepts_exact_offline_body_on_http_503(self):
        marker = b"<html><body>POS deployment in progress</body></html>\n"
        requests = []
        def opener(request, *, timeout):
            requests.append((request, timeout))
            if len(requests) == 1:
                return io.BytesIO(b'{"status":"ok","database":"ok"}')
            raise HTTPError(request.full_url, 503, "Service Unavailable", {}, io.BytesIO(marker))
        sleeps = []
        engine.verify_maintenance(TARGET.url, marker, attempts=3, opener=opener, sleeper=sleeps.append)
        self.assertEqual(sleeps, [5])
        self.assertEqual([timeout for _, timeout in requests], [5, 5])
        self.assertNotEqual(requests[0][0].full_url, requests[1][0].full_url)
        self.assertEqual(requests[0][0].get_header("Cache-control"), "no-store")

    def test_maintenance_poll_is_bounded_and_requires_matching_body(self):
        sleeps = []
        with self.assertRaisesRegex(RuntimeError, "maintenance mode"):
            engine.verify_maintenance(TARGET.url, b"offline", attempts=3,
                                      opener=lambda *_args, **_kwargs: io.BytesIO(b"unrelated 503 page"),
                                      sleeper=sleeps.append)
        self.assertEqual(sleeps, [5, 5])

    def test_staging_deploy_confirms_maintenance_then_waits_30_seconds_before_upload(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        events = []
        real_put = ftp.put
        def traced_put(name, content):
            events.append(("put", name))
            real_put(name, content)
        with mock.patch.object(ftp, "put", side_effect=traced_put):
            engine.staging_deploy(ftp, TARGET, replacement, NEW, health_check=lambda _: None,
                                  maintenance_check=lambda url, marker: events.append(("maintenance", url, marker)),
                                  sleeper=lambda seconds: events.append(("sleep", seconds)))
        self.assertLess(events.index(("put", engine.OFFLINE)), next(i for i, event in enumerate(events) if event[0] == "maintenance"))
        self.assertLess(next(i for i, event in enumerate(events) if event[0] == "maintenance"), events.index(("sleep", 30)))
        self.assertLess(events.index(("sleep", 30)), events.index(("put", "AnisePOS.Api.dll")))
        self.assertEqual(ftp.files["AnisePOS.Api.dll"], b"new")

    def test_staging_deploy_stops_safely_when_maintenance_is_unconfirmed(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        with mock.patch.object(ftp, "put", wraps=ftp.put) as put:
            with self.assertRaisesRegex(RuntimeError, "maintenance mode"):
                engine.staging_deploy(ftp, TARGET, replacement, NEW, health_check=lambda _: None,
                                      maintenance_check=lambda *_: (_ for _ in ()).throw(RuntimeError("maintenance mode")),
                                      sleeper=lambda _: self.fail("IIS grace wait should not run"))
        self.assertNotIn("AnisePOS.Api.dll", [call.args[0] for call in put.call_args_list])
        self.assertIn(engine.OFFLINE, ftp.files)
        self.assertEqual(model.parse_state(ftp.files[engine.HEALTHY], TARGET)["release"], OLD)
        self.assertEqual(model.parse_state(ftp.files[engine.record_name(NEW)], TARGET)["phase"], "failed")

    def test_staging_health_extends_retries_without_changing_database_requirement(self):
        with mock.patch.object(engine, "health") as health:
            engine.staging_health(TARGET.url)
        health.assert_called_once_with(TARGET.url, attempts=30, interval=10)
        responses = [io.BytesIO(b'{"status":"ok","database":"unavailable"}'),
                     io.BytesIO(b'{"status":"ok","database":"ok"}')]
        for response in responses:
            response.status = 200
        sleeps = []
        engine.health(TARGET.url, attempts=2, opener=lambda *_args, **_kwargs: responses.pop(0), sleeper=sleeps.append)
        self.assertEqual(sleeps, [10])

    def test_staging_recovery_uses_exact_last_healthy_artifact(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        replacement = artifact(Path(self.temp.name) / "replacement", b"new")
        with self.assertRaises(RuntimeError):
            engine.staging_deploy(ftp, TARGET, replacement, NEW,
                                  health_check=lambda _: (_ for _ in ()).throw(RuntimeError("500.30")),
                                  maintenance_check=lambda *_: None, sleeper=lambda _: None)
        with self.assertRaisesRegex(RuntimeError, "Recovery artifact differs"):
            engine.staging_recover(ftp, TARGET, replacement, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        self.assertEqual(engine.staging_recover(ftp, TARGET, self.root, NEW,
                                                health_check=lambda _: None, sleeper=lambda _: None),
                         "verified healthy after staging recovery")
        self.assertNotIn(engine.OFFLINE, ftp.files)
        self.assertEqual(ftp.files["AnisePOS.Api.dll"], b"old")
        self.assertEqual(model.parse_state(ftp.files[engine.CURRENT], TARGET)["release"], OLD)

    def test_disposable_staging_ftps_probe_cleans_up(self):
        ftp = FakeFTP()
        result = engine.disposable_ftps_probe(ftp, TARGET)
        self.assertIn("verified", result)
        self.assertEqual(ftp.files, {"web.config": b"hosted config"})
        with self.assertRaises(ValueError):
            engine.disposable_ftps_probe(FakeFTP(PROD), PROD)

    def test_health_failure_is_not_recorded_as_success_and_rollback_recovers(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        archive = Path(self.temp.name) / "backup.zip"
        engine.backup_current(ftp, TARGET, archive)
        new = artifact(Path(self.temp.name) / "new", b"new")
        with self.assertRaises(RuntimeError):
            engine.deploy(ftp, TARGET, new, NEW, health_check=lambda _: (_ for _ in ()).throw(RuntimeError("500.30")), sleeper=lambda _: None)
        self.assertIn(engine.OFFLINE, ftp.files)
        self.assertEqual(model.parse_state(ftp.files[engine.HEALTHY], TARGET)["release"], OLD)
        self.assertEqual(model.parse_state(ftp.files[engine.record_name(NEW)], TARGET)["history"],
                         ["uploaded", "installed", "failed"])
        self.assertEqual(engine.rollback(ftp, TARGET, archive, NEW, health_check=lambda _: None, sleeper=lambda _: None),
                         "verified healthy after rollback")
        self.assertNotIn(engine.OFFLINE, ftp.files)
        self.assertEqual(ftp.files["AnisePOS.Api.dll"], b"old")

    def test_backups_refuse_live_drift(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        ftp.files["AnisePOS.Api.dll"] = b"changed outside deploy"
        with self.assertRaises(RuntimeError):
            engine.backup_current(ftp, TARGET, Path(self.temp.name) / "backup.zip")

    def test_rollback_removes_only_verified_failed_release_addition(self):
        ftp = FakeFTP()
        baseline(ftp, self.root)
        archive = Path(self.temp.name) / "backup.zip"
        engine.backup_current(ftp, TARGET, archive)
        new = artifact(Path(self.temp.name) / "new", b"new")
        (new / "wwwroot/extra.js").write_bytes(b"new asset")
        with (new / "release-manifest.sha256").open("a") as manifest:
            manifest.write(hashlib.sha256(b"new asset").hexdigest() + "  wwwroot/extra.js\n")
        with self.assertRaises(RuntimeError):
            engine.deploy(ftp, TARGET, new, NEW,
                          health_check=lambda _: (_ for _ in ()).throw(RuntimeError("500.30")), sleeper=lambda _: None)
        ftp.files["wwwroot/extra.js"] = b"unexpected edit"
        with self.assertRaises(RuntimeError):
            engine.rollback(ftp, TARGET, archive, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        ftp.files["wwwroot/extra.js"] = b"new asset"
        engine.rollback(ftp, TARGET, archive, NEW, health_check=lambda _: None, sleeper=lambda _: None)
        self.assertNotIn("wwwroot/extra.js", ftp.files)
        self.assertEqual(ftp.files["web.config"], b"hosted config")

    def test_production_preflight_requires_independent_evidence_and_backups(self):
        digest = model.package(self.root)[1]
        evidence = dict(checked_at="2026-11-14T18:00:00Z", environment="production", site=PROD.url,
                        ftps_host=PROD.host, ftps_root=PROD.root, ftps_user=PROD.user,
                        sql_database=PROD.database, sql_server="mssqluk20.prosql.net",
                        artifact_sha256=digest, effective_iis_config_checked=True,
                        sql_preflight={"checked_at": "2026-11-14T18:00:00Z", "method": "authorised_sql_session",
                                       "query_read_only": True, "database": PROD.database,
                                       "server": "mssqluk20.prosql.net", "schema_compatible": True},
                        schema_compatible=True,
                        runtime_compatible=True,
                        pending_sql_migrations=[], backups={
                            "application": {"reference": "private/app/backup-123", "restorable": True, "retained": True},
                            "database": {"reference": "private/sql/backup-123", "restorable": True, "retained": True}})
        from datetime import datetime, timezone
        now = datetime(2026, 11, 14, 19, tzinfo=timezone.utc)
        self.assertTrue(preflight.validate_evidence(json.dumps(evidence), PROD, digest, now=now))
        evidence["sql_database"] = "anisedb"
        with self.assertRaises(ValueError):
            preflight.validate_evidence(json.dumps(evidence), PROD, digest, now=now)
        evidence["sql_database"] = PROD.database
        evidence["sql_preflight"]["checked_at"] = "2026-11-12T18:00:00Z"
        with self.assertRaises(ValueError):
            preflight.validate_evidence(json.dumps(evidence), PROD, digest, now=now)

    def test_curl_transport_preserves_winserve_rename_and_secret_handling(self):
        ftp = transport.CurlFTPS(PROD, "private-password")
        with mock.patch.object(ftp, "_run") as run:
            ftp.rename("before", "after")
        run.assert_called_once_with("/wwwroot", listing=True, commands=("+RNFR before", "+RNTO after"))
        with mock.patch.object(transport.subprocess, "run") as run:
            run.return_value.returncode = 0
            run.return_value.stdout = b""
            ftp._run("/wwwroot", listing=True)
        args, kwargs = run.call_args
        self.assertIn("--ssl-reqd", args[0])
        self.assertIn("multicwd", args[0])
        self.assertNotIn("private-password", " ".join(args[0]))
        self.assertIn(b"private-password", kwargs["input"])


if __name__ == "__main__":
    unittest.main()
