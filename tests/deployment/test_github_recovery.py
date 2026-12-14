"""Mocked private GitHub Release storage and Actions-expiry recovery tests."""
from hashlib import sha256
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock
from urllib.parse import unquote, urlparse
from urllib.request import Request
import zipfile

from deployment.v2 import github_recovery_store as github, model, engine, cli
from test_retirement import MemoryFTPS, STAGING, PRODUCTION, artifact, approval, seed

OLD = "a" * 40
NEW = "b" * 40


class FakeGitHub:
    def __init__(self):
        self.releases = {}
        self.asset_data = {}
        self.next_release = 1
        self.next_asset = 100
        self.calls = []
        self.fail = None
        self.visibility = "private"
        self.immutable = True

    def request(self, method, url, token, body=None, *, accept=None, content_type=None):
        path = urlparse(url).path
        self.calls.append((method, path))
        if token not in {"reader", "writer"}:
            raise github.GitHubStoreError("invalid credential", 401)
        if method != "GET" and token != "writer":
            raise github.GitHubStoreError("insufficient permissions", 403)
        failure = self.fail(method, path, len(self.calls)) if self.fail else None
        if failure:
            status = failure if type(failure) is int else 503
            raise github.GitHubStoreError("rate limited" if status == 429 else "temporary API failure", status)
        base = "/repos/" + github.REPOSITORY
        if path == base and method == "GET":
            return 200, self._encode({"full_name": github.REPOSITORY,
                                       "private": self.visibility == "private",
                                       "visibility": self.visibility, "default_branch": "main"})
        if path.startswith(base + "/releases/tags/") and method == "GET":
            tag = unquote(path.removeprefix(base + "/releases/tags/"))
            release = self.releases.get(tag)
            if release is None or release["draft"]:
                raise github.GitHubStoreError("not found", 404)
            return 200, self._encode(release)
        if path == base + "/releases" and method == "POST":
            fields = json.loads(body)
            tag = fields["tag_name"]
            if tag in self.releases:
                raise github.GitHubStoreError("release exists", 422)
            release = {"id": self.next_release, "tag_name": tag, "draft": True,
                       "immutable": False, "assets": []}
            self.next_release += 1
            self.releases[tag] = release
            return 201, self._encode(release)
        if path.startswith(base + "/releases/") and path.endswith("/assets") and method == "POST":
            release_id = int(path.split("/")[-2])
            release = self._by_id(release_id)
            name = urlparse(url).query.removeprefix("name=")
            if any(asset["name"] == name for asset in release["assets"]):
                raise github.GitHubStoreError("asset exists", 422)
            asset = {"id": self.next_asset, "name": name, "state": "uploaded",
                     "size": len(body), "digest": "sha256:" + sha256(body).hexdigest()}
            self.next_asset += 1
            release["assets"].append(asset)
            self.asset_data[asset["id"]] = body
            return 201, self._encode(asset)
        if path.startswith(base + "/releases/assets/") and method == "GET":
            asset_id = int(path.rsplit("/", 1)[-1])
            if asset_id not in self.asset_data:
                raise github.GitHubStoreError("asset missing", 404)
            return 200, self.asset_data[asset_id]
        if path.startswith(base + "/releases/") and method == "GET":
            return 200, self._encode(self._by_id(int(path.rsplit("/", 1)[-1])))
        if path.startswith(base + "/releases/") and method == "PATCH":
            release = self._by_id(int(path.rsplit("/", 1)[-1]))
            if not release["draft"]:
                raise github.GitHubStoreError("immutable", 422)
            release["draft"] = False
            release["immutable"] = self.immutable
            return 200, self._encode(release)
        raise AssertionError((method, url))

    def _by_id(self, release_id):
        for release in self.releases.values():
            if release["id"] == release_id:
                return release
        raise github.GitHubStoreError("release missing", 404)

    @staticmethod
    def _encode(value):
        return json.dumps(value).encode()


class GitHubRecoveryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.source = artifact(Path(self.temp.name) / "source",
                               {"AnisePOS.Api.dll": b"old", "wwwroot/pos.html": b"page",
                                "old.dll": b"legacy"})
        self.target = artifact(Path(self.temp.name) / "target",
                               {"AnisePOS.Api.dll": b"new", "wwwroot/pos.html": b"page",
                                "new.dll": b"new"})
        self.fake = FakeGitHub()
        self.writer = github.GitHubRecoveryStore("writer", self.fake)
        self.reader = github.GitHubRecoveryStore("reader", self.fake)
        self.source_hash = model.package(self.source)[1]
        self.target_hash = model.package(self.target)[1]

    def retained(self, source=None, environment="staging", release=OLD):
        return self.writer.retain(source or self.source, environment, release)

    def resolve(self, environment="staging", release=OLD, manifest=None):
        destination = Path(self.temp.name) / ("resolved-" + str(len(list(Path(self.temp.name).glob("resolved-*")))))
        return self.reader.resolve(environment, release, manifest or self.source_hash, destination)

    def test_create_upload_verify_and_retrieve_exact_private_immutable_release(self):
        tag = self.retained()
        self.assertEqual(tag, github.tag_name("staging", OLD, self.source_hash))
        self.assertEqual(model.package(self.resolve()), model.package(self.source))
        self.assertEqual(len(self.fake.releases[tag]["assets"]), 4)
        self.assertTrue(self.fake.releases[tag]["immutable"])

    def test_original_actions_archive_bytes_are_preserved_exactly(self):
        original = Path(self.temp.name) / "original.zip"
        with zipfile.ZipFile(original, "w", zipfile.ZIP_DEFLATED) as archive:
            for path in sorted(self.source.rglob("*")):
                if path.is_file():
                    archive.write(path, path.relative_to(self.source).as_posix())
        tag = self.writer.retain(self.source, "staging", OLD, original)
        asset = next(x for x in self.fake.releases[tag]["assets"] if x["name"] == "application.zip")
        self.assertEqual(self.fake.asset_data[asset["id"]], original.read_bytes())
        self.assertEqual(model.package(self.resolve()), model.package(self.source))
        original.write_bytes(b"wrong archive")
        with self.assertRaises((github.GitHubStoreError, ValueError)):
            self.writer.retain(self.source, "staging", OLD, original)

    def test_identical_existing_release_is_read_and_never_replaced(self):
        self.retained()
        before = len([x for x in self.fake.calls if x[0] == "POST"])
        self.assertEqual(self.retained(), github.tag_name("staging", OLD, self.source_hash))
        self.assertEqual(before, len([x for x in self.fake.calls if x[0] == "POST"]))

    def test_missing_release_asset_and_wrong_identity_fail(self):
        with self.assertRaises(github.GitHubStoreError):
            self.resolve()
        tag = self.retained()
        with self.assertRaises(github.GitHubStoreError):
            self.resolve("production")
        with self.assertRaises(github.GitHubStoreError):
            self.resolve(manifest="0" * 64)
        self.fake.releases[tag]["assets"].pop()
        with self.assertRaises(github.GitHubStoreError):
            self.resolve()

    def test_existing_conflicting_release_is_rejected_without_overwrite(self):
        tag = self.retained()
        asset = self.fake.releases[tag]["assets"][0]
        self.fake.asset_data[asset["id"]] = b"changed"
        before = len([x for x in self.fake.calls if x[0] == "POST"])
        with self.assertRaises(github.GitHubStoreError):
            self.retained()
        self.assertEqual(before, len([x for x in self.fake.calls if x[0] == "POST"]))

    def test_archive_manifest_checksum_and_missing_file_rejected(self):
        assets, _, _ = github._assets(self.source, "staging", OLD)
        for change in ("bad archive", "missing file", "wrong manifest"):
            changed = dict(assets)
            if change == "bad archive":
                changed["application.zip"] = b"not a zip"
            elif change == "wrong manifest":
                manifest = json.loads(changed["manifest.json"])
                manifest["files"]["old.dll"] = "0" * 64
                changed["manifest.json"] = github._json_bytes(manifest)
            else:
                buffer = io.BytesIO()
                with zipfile.ZipFile(buffer, "w") as archive:
                    archive.write(self.source / "release-manifest.sha256", "release-manifest.sha256")
                    archive.write(self.source / "AnisePOS.Api.dll", "AnisePOS.Api.dll")
                    archive.write(self.source / "wwwroot/pos.html", "wwwroot/pos.html")
                changed["application.zip"] = buffer.getvalue()
            changed["checksums.sha256"] = "".join(
                sha256(changed[name]).hexdigest() + "  " + name + "\n" for name in github.ASSETS[:-1]).encode()
            with self.subTest(change=change), self.assertRaises((github.GitHubStoreError, ValueError)):
                github._unpack(changed, Path(self.temp.name) / change.replace(" ", "-"),
                               "staging", OLD, self.source_hash)

    def test_archive_traversal_and_cross_environment_metadata_rejected(self):
        assets, _, _ = github._assets(self.source, "staging", OLD)
        altered = dict(assets)
        archive_buffer = io.BytesIO()
        with zipfile.ZipFile(archive_buffer, "w") as archive:
            archive.writestr("../escape", b"wrong")
            for name in ("release-manifest.sha256", "AnisePOS.Api.dll", "wwwroot/pos.html", "old.dll"):
                archive.write(self.source / name, name)
        altered["application.zip"] = archive_buffer.getvalue()
        altered["checksums.sha256"] = "".join(
            sha256(altered[name]).hexdigest() + "  " + name + "\n" for name in github.ASSETS[:-1]).encode()
        with self.assertRaises(github.GitHubStoreError):
            github._unpack(altered, Path(self.temp.name) / "unsafe", "staging", OLD, self.source_hash)
        with self.assertRaises(github.GitHubStoreError):
            github._unpack(assets, Path(self.temp.name) / "wrong-environment", "production", OLD,
                           self.source_hash)

    def test_asset_redirect_drops_authorization_on_new_host(self):
        request = Request("https://api.github.com/repos/eric12810/anise-pos-recovery/releases/assets/1",
                          headers={"Authorization": "Bearer test-only"})
        redirected = github._SafeRedirects().redirect_request(
            request, None, 302, "Found", {}, "https://release-assets.githubusercontent.com/test")
        self.assertNotIn("Authorization", redirected.headers)
        actions_redirect = github._SafeRedirects().redirect_request(
            request, None, 302, "Found", {}, "https://productionresultssa8.blob.core.windows.net/test")
        self.assertNotIn("Authorization", actions_redirect.headers)
        with self.assertRaises(github.GitHubStoreError):
            github._SafeRedirects().redirect_request(request, None, 302, "Found", {}, "https://example.org/test")

    def test_private_visibility_immutability_and_permissions_required(self):
        self.fake.visibility = "public"
        with self.assertRaises(github.GitHubStoreError):
            self.retained()
        self.fake.visibility = "private"
        with self.assertRaises(github.GitHubStoreError):
            github.GitHubRecoveryStore("reader", self.fake).retain(self.source, "staging", OLD)
        with self.assertRaises(github.GitHubStoreError):
            github.GitHubRecoveryStore("expired", self.fake).retain(self.source, "staging", OLD)
        self.fake.immutable = False
        with self.assertRaises(github.GitHubStoreError):
            self.retained()

    def test_interrupted_upload_download_and_rate_failure_stop(self):
        self.fake.fail = lambda method, path, _: method == "POST" and path.endswith("/assets")
        with self.assertRaises(github.GitHubStoreError):
            self.retained()
        self.fake.fail = None
        with self.assertRaises(github.GitHubStoreError):
            self.retained()  # unresolved draft cannot be silently overwritten
        self.fake = FakeGitHub()
        self.writer = github.GitHubRecoveryStore("writer", self.fake)
        self.reader = github.GitHubRecoveryStore("reader", self.fake)
        self.retained()
        self.fake.fail = lambda method, path, _: method == "GET" and "/assets/" in path
        with self.assertRaises(github.GitHubStoreError):
            self.resolve()
        self.fake.fail = lambda method, path, _: 429 if method == "GET" and "/releases/tags/" in path else None
        with self.assertRaises(github.GitHubStoreError) as limited:
            self.resolve()
        self.assertEqual(limited.exception.status, 429)
        self.fake.fail = lambda method, path, _: method == "GET" and path.endswith("/releases/tags/" + github.tag_name("staging", OLD, self.source_hash))
        with self.assertRaises(github.GitHubStoreError):
            self.resolve()

    def test_evidence_release_is_separate_and_immutable(self):
        self.retained()
        content = b'{"approved":true}\n'
        tag = self.writer.retain_evidence("staging", NEW, "approval", content)
        self.assertTrue(self.fake.releases[tag]["immutable"])
        self.assertEqual(self.writer.retain_evidence("staging", NEW, "approval", content), tag)
        self.fake.asset_data[self.fake.releases[tag]["assets"][0]["id"]] = b"tampered"
        with self.assertRaises(github.GitHubStoreError):
            self.writer.retain_evidence("staging", NEW, "approval", content)

    def test_recovery_uses_release_with_actions_artifact_absent(self):
        self.retained()
        recovered_source = self.resolve()
        ftp = MemoryFTPS()
        seed(ftp, recovered_source)
        approved = approval(ftp, self.target, NEW)
        self.writer.retain(self.target, "staging", NEW)
        engine.staging_deploy(ftp, STAGING, self.target, NEW,
                              retirement_approval=approved, recovery_artifact=recovered_source,
                              health_check=lambda _: None, maintenance_check=lambda *_: None,
                              sleeper=lambda _: None)
        engine.verify_inventory(ftp, STAGING, model.package(self.target)[0], ("old.dll",))
        reverse = approval(ftp, recovered_source, OLD)
        engine.rollback_healthy(ftp, STAGING, recovered_source, NEW, reverse,
                                health_check=lambda _: None, maintenance_check=lambda *_: None,
                                sleeper=lambda _: None)
        engine.verify_inventory(ftp, STAGING, model.package(self.source)[0], ("new.dll",))
        self.assertEqual(ftp.files["web.config"], b"private IIS configuration")

    def test_cli_requires_durable_target_before_ftps(self):
        environment = {"V2_STAGING_FTPS_HOST": "offline.invalid", "V2_STAGING_FTPS_USER": "stageposftp",
                       "V2_STAGING_FTPS_ROOT": "/stageposftp/wwwroot",
                       "V2_STAGING_SITE_URL": "https://pos-staging.loveanise.co.uk",
                       "V2_STAGING_DATABASE": "anisedb", "V2_ACTIVATED": "yes",
                       "V2_RECOVERY_STORE_PROVIDER": "github"}
        with mock.patch.dict("os.environ", environment, clear=True), \
             mock.patch.object(cli, "github_recovery_path", side_effect=github.GitHubStoreError("release not found")), \
             mock.patch.object(cli, "CurlFTPS") as ftp:
            with self.assertRaises(github.GitHubStoreError):
                cli.main(["staging-deploy", "--environment", "staging", "--release", NEW,
                          "--artifact", str(self.target)])
            ftp.assert_not_called()

    def test_production_failed_release_recovers_from_package_without_actions_archive(self):
        self.writer.retain(self.source, "production", OLD)
        source = self.resolve("production")
        ftp = MemoryFTPS(PRODUCTION)
        seed(ftp, source)
        proposed = approval(ftp, self.target, NEW)
        with self.assertRaises(RuntimeError):
            engine.deploy(ftp, PRODUCTION, self.target, NEW,
                          retirement_approval=proposed, recovery_artifact=source,
                          health_check=lambda _: (_ for _ in ()).throw(RuntimeError("health failed")),
                          sleeper=lambda _: None)
        engine.rollback(ftp, PRODUCTION, source, NEW, health_check=lambda _: None,
                        sleeper=lambda _: None)
        engine.verify_inventory(ftp, PRODUCTION, model.package(self.source)[0], ("new.dll",))


if __name__ == "__main__":
    unittest.main()
