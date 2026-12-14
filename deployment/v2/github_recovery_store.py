"""Private, immutable GitHub Releases store for exact V2 application packages.

Tokens are supplied only at call time. The POS repository's GITHUB_TOKEN is not
assumed to have access to the separate private recovery repository.
"""
import argparse
from hashlib import sha256
import io
import json
import os
from pathlib import Path
import re
import tempfile
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlparse
from urllib.request import HTTPRedirectHandler, Request, build_opener
import zipfile

from .model import COMMIT, SHA, distinct_paths, package, safe_name, strict_json

REPOSITORY = "eric12810/anise-pos-recovery"
SOURCE_REPOSITORY = "eric12810/anise-pos"
API = "https://api.github.com/repos/" + REPOSITORY
ASSETS = ("application.zip", "manifest.json", "release-metadata.json", "checksums.sha256")
MAX_ASSET = 256 * 1024 * 1024


class GitHubStoreError(RuntimeError):
    def __init__(self, category, status=None):
        self.category = category
        self.status = status
        super().__init__("GitHub recovery store " + category + (f" (HTTP {status})" if status else ""))


class _SafeRedirects(HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, msg, headers, newurl):
        destination = urlparse(newurl)
        if destination.scheme != "https" or not (destination.hostname == "github.com"
                or destination.hostname == "api.github.com"
                or destination.hostname == "release-assets.githubusercontent.com"
                or destination.hostname == "objects.githubusercontent.com"
                or re.fullmatch(r"productionresults[a-z0-9-]+\.blob\.core\.windows\.net",
                                destination.hostname or "")):
            raise GitHubStoreError("unsafe asset redirect")
        redirected = super().redirect_request(request, fp, code, msg, headers, newurl)
        if redirected is not None and destination.hostname != urlparse(request.full_url).hostname:
            redirected.remove_header("Authorization")
            redirected.unredirected_hdrs.pop("Authorization", None)
        return redirected


class GitHubHTTP:
    def __init__(self):
        self.opener = build_opener(_SafeRedirects())

    def request(self, method, url, token, body=None, *, accept="application/vnd.github+json", content_type=None):
        if not token:
            raise GitHubStoreError("credential unavailable")
        parsed = urlparse(url)
        if parsed.scheme != "https" or parsed.hostname not in {"api.github.com", "uploads.github.com"}:
            raise GitHubStoreError("unexpected API endpoint")
        headers = {"Accept": accept, "Authorization": "Bearer " + token,
                   "X-GitHub-Api-Version": "2026-03-10", "User-Agent": "anise-pos-v2-recovery"}
        if content_type:
            headers["Content-Type"] = content_type
        request = Request(url, data=body, headers=headers, method=method)
        try:
            with self.opener.open(request, timeout=45) as response:
                data = response.read(MAX_ASSET + 1)
                if len(data) > MAX_ASSET:
                    raise GitHubStoreError("asset exceeds size limit")
                return response.status, data
        except HTTPError as error:
            category = "not found" if error.code == 404 else "rate limited" if error.code in {429, 403} and error.headers.get("Retry-After") else "API request failed"
            raise GitHubStoreError(category, error.code) from None
        except (OSError, URLError) as error:
            raise GitHubStoreError("connection failed") from None


def tag_name(environment, release, manifest):
    if environment not in {"staging", "production"} or not COMMIT.fullmatch(release) or not SHA.fullmatch(manifest):
        raise ValueError("Invalid recovery release identity")
    return f"{environment}-{release}-{manifest}"


def _json_bytes(value):
    return (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()


def _json(raw):
    try:
        return strict_json(raw)
    except (ValueError, UnicodeError) as error:
        raise GitHubStoreError("invalid release metadata") from error


def _assets(source, environment, release, original_archive=None):
    files, manifest = package(source)
    metadata = {"version": 1, "environment": environment, "source_repository": SOURCE_REPOSITORY,
                "source_commit": release, "manifest_sha256": manifest,
                "release_tag": tag_name(environment, release, manifest)}
    if original_archive is None:
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            archive.write(Path(source) / "release-manifest.sha256", "release-manifest.sha256")
            for name in sorted(files):
                archive.write(Path(source) / name, name)
        archive_bytes = buffer.getvalue()
    else:
        archive_bytes = Path(original_archive).read_bytes()
        if len(archive_bytes) > MAX_ASSET:
            raise GitHubStoreError("source archive exceeds size limit")
    assets = {"application.zip": archive_bytes,
              "manifest.json": _json_bytes({"version": 1, "files": files, "manifest_sha256": manifest}),
              "release-metadata.json": _json_bytes(metadata)}
    assets["checksums.sha256"] = ("".join(sha256(assets[name]).hexdigest() + "  " + name + "\n"
                                           for name in ASSETS[:-1])).encode()
    if original_archive is not None:
        with tempfile.TemporaryDirectory() as temporary:
            extracted = _unpack(assets, Path(temporary) / "package", environment, release, manifest)
            if package(extracted)[0] != files:
                raise GitHubStoreError("original archive differs from reviewed package")
    return assets, files, manifest


def _unpack(assets, destination, environment, release, expected_manifest):
    if set(assets) != set(ASSETS):
        raise GitHubStoreError("release asset set is incomplete")
    expected_checksums = "".join(sha256(assets[name]).hexdigest() + "  " + name + "\n" for name in ASSETS[:-1]).encode()
    if assets["checksums.sha256"] != expected_checksums:
        raise GitHubStoreError("asset checksum mismatch")
    metadata = _json(assets["release-metadata.json"])
    if metadata != {"version": 1, "environment": environment, "source_repository": SOURCE_REPOSITORY,
                    "source_commit": release, "manifest_sha256": expected_manifest,
                    "release_tag": tag_name(environment, release, expected_manifest)}:
        raise GitHubStoreError("release identity mismatch")
    manifest = _json(assets["manifest.json"])
    files = manifest.get("files") if isinstance(manifest, dict) else None
    if not isinstance(files, dict) or manifest != {"version": 1, "files": files,
                                                    "manifest_sha256": expected_manifest}:
        raise GitHubStoreError("manifest metadata mismatch")
    distinct_paths(files)
    if any(not isinstance(digest, str) or not SHA.fullmatch(digest) for digest in files.values()):
        raise GitHubStoreError("invalid managed-file checksum")
    destination = Path(destination)
    destination.mkdir(parents=True, exist_ok=True)
    if any(destination.iterdir()):
        raise GitHubStoreError("recovery destination is not empty")
    try:
        with zipfile.ZipFile(io.BytesIO(assets["application.zip"])) as archive:
            infos = archive.infolist()
            expected = set(files) | {"release-manifest.sha256"}
            if len(infos) != len(expected) or {item.filename for item in infos} != expected:
                raise GitHubStoreError("archive has missing or unexpected files")
            if sum(item.file_size for item in infos) > MAX_ASSET:
                raise GitHubStoreError("archive expands beyond size limit")
            for info in infos:
                if info.filename != "release-manifest.sha256":
                    safe_name(info.filename)
                if info.is_dir() or (info.external_attr >> 16) & 0o170000 == 0o120000:
                    raise GitHubStoreError("archive contains a link or directory entry")
                data = archive.read(info)
                path = destination / info.filename
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(data)
    except (zipfile.BadZipFile, OSError, RuntimeError) as error:
        raise GitHubStoreError("archive is corrupt or incomplete") from error
    verified_files, verified_manifest = package(destination)
    if verified_manifest != expected_manifest or verified_files != files:
        raise GitHubStoreError("recovered package differs from trusted manifest")
    return destination


class GitHubRecoveryStore:
    def __init__(self, token, transport=None):
        self.token = token
        self.http = transport or GitHubHTTP()

    def _call(self, method, url, body=None, **options):
        return self.http.request(method, url, self.token, body, **options)

    def _repo(self):
        _, data = self._call("GET", API)
        info = _json(data)
        if info.get("full_name") != REPOSITORY or info.get("private") is not True or info.get("visibility") != "private":
            raise GitHubStoreError("recovery repository is not verified private")
        return info

    def _release(self, tag):
        try:
            _, data = self._call("GET", API + "/releases/tags/" + quote(tag, safe=""))
            return _json(data)
        except GitHubStoreError as error:
            if error.status == 404:
                return None
            raise

    def _download_assets(self, release):
        listed = release.get("assets")
        if not isinstance(listed, list) or len(listed) != len(ASSETS):
            raise GitHubStoreError("release asset set is incomplete")
        by_name = {asset.get("name"): asset for asset in listed if isinstance(asset, dict)}
        if set(by_name) != set(ASSETS):
            raise GitHubStoreError("release asset names differ")
        result = {}
        for name in ASSETS:
            asset = by_name[name]
            if asset.get("state") != "uploaded" or not isinstance(asset.get("id"), int):
                raise GitHubStoreError("release asset unavailable")
            _, data = self._call("GET", API + "/releases/assets/" + str(asset["id"]),
                                 accept="application/octet-stream")
            if len(data) != asset.get("size"):
                raise GitHubStoreError("release asset size mismatch")
            digest = asset.get("digest")
            if digest is not None and digest != "sha256:" + sha256(data).hexdigest():
                raise GitHubStoreError("GitHub asset digest mismatch")
            result[name] = data
        return result

    def resolve(self, environment, release, manifest, destination):
        tag = tag_name(environment, release, manifest)
        self._repo()
        item = self._release(tag)
        if item is None:
            raise GitHubStoreError("release not found")
        if item.get("tag_name") != tag or item.get("draft") is not False or item.get("immutable") is not True:
            raise GitHubStoreError("release identity or immutability mismatch")
        return _unpack(self._download_assets(item), destination, environment, release, manifest)

    def retain(self, source, environment, release, original_archive=None):
        expected, _, manifest = _assets(source, environment, release, original_archive)
        tag = tag_name(environment, release, manifest)
        repo = self._repo()
        existing = self._release(tag)
        if existing is not None:
            with tempfile.TemporaryDirectory() as temporary:
                self.resolve(environment, release, manifest, Path(temporary) / "package")
            return tag
        body = _json_bytes({"tag_name": tag, "target_commitish": repo["default_branch"],
                            "name": tag, "body": "Exact Anise POS application recovery package",
                            "draft": True, "prerelease": True, "make_latest": "false"})
        _, response = self._call("POST", API + "/releases", body, content_type="application/json")
        draft = _json(response)
        if draft.get("tag_name") != tag or draft.get("draft") is not True or not isinstance(draft.get("id"), int):
            raise GitHubStoreError("draft release identity mismatch")
        for name in ASSETS:
            endpoint = ("https://uploads.github.com/repos/" + REPOSITORY + "/releases/"
                        + str(draft["id"]) + "/assets?name=" + quote(name, safe=""))
            _, uploaded = self._call("POST", endpoint, expected[name],
                                     content_type="application/octet-stream")
            if _json(uploaded).get("name") != name:
                raise GitHubStoreError("asset upload identity mismatch")
        downloaded = self._download_assets(self._get_release_by_id(draft["id"]))
        if downloaded != expected:
            raise GitHubStoreError("uploaded assets differ; draft retained for review")
        with tempfile.TemporaryDirectory() as temporary:
            _unpack(downloaded, Path(temporary) / "package", environment, release, manifest)
        _, published = self._call("PATCH", API + "/releases/" + str(draft["id"]),
                                  _json_bytes({"draft": False, "make_latest": "false"}),
                                  content_type="application/json")
        if _json(published).get("immutable") is not True:
            raise GitHubStoreError("published release is not immutable")
        with tempfile.TemporaryDirectory() as temporary:
            self.resolve(environment, release, manifest, Path(temporary) / "package")
        return tag

    def _get_release_by_id(self, release_id):
        _, data = self._call("GET", API + "/releases/" + str(release_id))
        return _json(data)

    def retain_evidence(self, environment, release, kind, content):
        """Publish an independent immutable evidence release; package releases stay sealed."""
        if (environment not in {"staging", "production"} or not COMMIT.fullmatch(release)
                or kind not in {"approval", "plan", "recovery"}
                or not isinstance(content, bytes) or not 0 < len(content) <= 256000):
            raise ValueError("Invalid recovery evidence")
        digest = sha256(content).hexdigest()
        tag = f"evidence-{environment}-{release}-{kind}-{digest}"
        repo = self._repo()
        existing = self._release(tag)
        if existing is None:
            _, response = self._call("POST", API + "/releases",
                                     _json_bytes({"tag_name": tag, "target_commitish": repo["default_branch"],
                                                  "name": tag, "body": "Anise POS protected recovery evidence",
                                                  "draft": True, "prerelease": True, "make_latest": "false"}),
                                     content_type="application/json")
            existing = _json(response)
            if existing.get("tag_name") != tag or existing.get("draft") is not True:
                raise GitHubStoreError("evidence draft identity mismatch")
            release_id = existing.get("id")
            if not isinstance(release_id, int):
                raise GitHubStoreError("evidence draft ID missing")
            _, uploaded = self._call("POST", "https://uploads.github.com/repos/" + REPOSITORY
                                     + f"/releases/{release_id}/assets?name=evidence.json", content,
                                     content_type="application/json")
            if _json(uploaded).get("name") != "evidence.json":
                raise GitHubStoreError("evidence upload identity mismatch")
            existing = self._get_release_by_id(release_id)
            self._verify_evidence_asset(existing, content)
            _, published = self._call("PATCH", API + "/releases/" + str(release_id),
                                      _json_bytes({"draft": False, "make_latest": "false"}),
                                      content_type="application/json")
            existing = _json(published)
        if existing.get("tag_name") != tag or existing.get("draft") is not False or existing.get("immutable") is not True:
            raise GitHubStoreError("evidence release is not immutable")
        self._verify_evidence_asset(existing, content)
        return tag

    def _verify_evidence_asset(self, release, content):
        assets = release.get("assets")
        if not isinstance(assets, list) or len(assets) != 1 or assets[0].get("name") != "evidence.json":
            raise GitHubStoreError("evidence asset set differs")
        asset = assets[0]
        if asset.get("state") != "uploaded" or not isinstance(asset.get("id"), int):
            raise GitHubStoreError("evidence asset unavailable")
        _, downloaded = self._call("GET", API + "/releases/assets/" + str(asset["id"]),
                                   accept="application/octet-stream")
        if downloaded != content or asset.get("size") != len(content):
            raise GitHubStoreError("evidence bytes differ")


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("operation", choices=("retain", "resolve", "download-actions-source"))
    parser.add_argument("--environment", choices=("staging", "production"))
    parser.add_argument("--release", default="")
    parser.add_argument("--manifest", default="")
    parser.add_argument("--package", default="artifacts/staging")
    parser.add_argument("--destination", default="recovery/package")
    parser.add_argument("--archive", default="")
    parser.add_argument("--archive-sha256", default="")
    parser.add_argument("--artifact-id", default="")
    args = parser.parse_args(argv)
    if args.operation == "download-actions-source":
        if not args.artifact_id.isdigit() or not SHA.fullmatch(args.archive_sha256):
            raise ValueError("Exact Actions artifact ID and archive checksum required")
        _, raw = GitHubHTTP().request(
            "GET", "https://api.github.com/repos/" + SOURCE_REPOSITORY
            + "/actions/artifacts/" + args.artifact_id + "/zip",
            os.environ.get("GITHUB_TOKEN"))
        if sha256(raw).hexdigest() != args.archive_sha256:
            raise GitHubStoreError("original Actions archive checksum mismatch")
        destination = Path(args.destination)
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(raw)
        print("Verified original Actions archive:", args.artifact_id, args.archive_sha256)
        return
    if not args.environment or not args.release:
        raise ValueError("Recovery environment and full release required")
    token = os.environ.get("V2_RECOVERY_WRITE_TOKEN" if args.operation == "retain" else "V2_RECOVERY_READ_TOKEN")
    store = GitHubRecoveryStore(token)
    if args.operation == "retain":
        _, manifest = package(args.package)
        if args.manifest and args.manifest != manifest:
            raise ValueError("Recovery package manifest differs from requested checksum")
        if bool(args.archive) != bool(args.archive_sha256):
            raise ValueError("Original archive and checksum must be supplied together")
        if args.archive and sha256(Path(args.archive).read_bytes()).hexdigest() != args.archive_sha256:
            raise GitHubStoreError("original archive checksum mismatch")
        print("Verified immutable recovery release:", store.retain(args.package, args.environment, args.release,
                                                                     args.archive or None))
    else:
        if not args.manifest:
            raise ValueError("Exact recovery manifest required")
        store.resolve(args.environment, args.release, args.manifest, args.destination)
        print("Verified exact recovery package:", args.environment, args.release, args.manifest)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print("GitHub recovery store stopped safely:", type(error).__name__, flush=True)
        raise SystemExit(1)
