"""Offline evidence that preparation cannot qualify as an installed release."""
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest import mock

from deployment.v2 import resolve


SHA = "a" * 40
WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/pos-v2-staging.yml"


class WorkflowSeparationTests(unittest.TestCase):
    def test_push_and_manual_jobs_are_separate(self):
        source = WORKFLOW.read_text()
        self.assertIn("github.event_name == 'push'", source)
        self.assertIn("github.event_name == 'workflow_dispatch' && inputs.operation == 'deploy'", source)
        self.assertIn("STAGING_RESOLVE_MODE: prepared", source)
        self.assertIn("github_recovery_store resolve", source)
        self.assertIn("--expected-source-manifest", source)
        self.assertNotIn("dotnet publish", source.split("  deploy:", 1)[1].split("  recover:", 1)[0])
        build = source.split("  build:", 1)[1].split("  retain:", 1)[0]
        self.assertNotIn("V2_STAGING_FTPS_PASSWORD", build)
        self.assertNotIn("staging-deploy", build)

    def test_resolver_rejects_prepare_only_and_accepts_verified_deploy(self):
        run = {"repository": {"full_name": "eric12810/anise-pos"}, "head_branch": "staging",
               "head_sha": SHA, "event": "push", "status": "completed", "conclusion": "success",
               "workflow_id": 1}
        artifact = {"name": "anise-pos-v2-" + SHA, "expired": False,
                    "workflow_run": {"id": 123}}
        responses = {
            "/actions/runs/123": run,
            "/actions/workflows/1": {"path": ".github/workflows/pos-v2-staging.yml"},
            "/actions/runs/123/jobs?per_page=100": {"jobs": [
                {"name": "Retain and verify staging package", "conclusion": "success"}]},
            "/actions/runs/123/artifacts?per_page=100": {"artifacts": [artifact]},
        }
        def urlopen(request, timeout):
            path = request.full_url.split("eric12810/anise-pos", 1)[1]
            return io.BytesIO(json.dumps(responses[path]).encode())
        with tempfile.TemporaryDirectory() as temp, mock.patch.dict(os.environ, {
                "GITHUB_REPOSITORY": "eric12810/anise-pos", "STAGING_RUN_ID": "123",
                "GITHUB_TOKEN": "test", "GITHUB_OUTPUT": str(Path(temp) / "out")}, clear=True), \
                mock.patch.object(resolve.urllib.request, "urlopen", side_effect=urlopen):
            with self.assertRaisesRegex(ValueError, "not a verified V2 staging deployment"):
                resolve.main()
            os.environ["STAGING_RESOLVE_MODE"] = "prepared"
            os.environ["STAGING_TARGET_RELEASE"] = SHA
            resolve.main()
            os.environ["STAGING_TARGET_RELEASE"] = "b" * 40
            with self.assertRaisesRegex(ValueError, "requested commit"):
                resolve.main()
            os.environ["STAGING_TARGET_RELEASE"] = SHA
            responses["/actions/runs/123/artifacts?per_page=100"]["artifacts"] = []
            with self.assertRaisesRegex(ValueError, "missing or expired"):
                resolve.main()
            responses["/actions/runs/123/artifacts?per_page=100"]["artifacts"] = [artifact]
            os.environ.pop("STAGING_RESOLVE_MODE")
            responses["/actions/runs/123"]["event"] = "workflow_dispatch"
            responses["/actions/runs/123/jobs?per_page=100"]["jobs"] = [
                {"name": "Deploy and verify staging", "conclusion": "success"}]
            resolve.main()
            self.assertIn("release=" + SHA, Path(temp, "out").read_text())


if __name__ == "__main__":
    unittest.main()
