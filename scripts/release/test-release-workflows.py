"""Check the job boundaries before building packages or requesting an attestation."""
import json
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2] / ".github"
PROFILE = json.loads((ROOT / "signing/producer-profile.json").read_bytes())
REPO = PROFILE["repository"]
REPO_ID = PROFILE["repository_id"]
SCOPE = [
    f"github.repository_id == '{REPO_ID}'",
    f"github.repository_owner == '{REPO.split('/')[0]}'",
    f"github.repository == '{REPO}'",
    f"toJSON(github.event.repository.id) == '{REPO_ID}'",
    f"github.event.repository.full_name == '{REPO}'",
    "toJSON(github.event.repository.fork) == 'false'",
    "toJSON(github.event.repository.private) == 'false'",
    "github.event.repository.visibility == 'public'",
    "github.ref == 'refs/heads/main'",
    "toJSON(github.ref_protected) == 'true'",
    "github.sha != ''",
    "github.workflow_sha == github.sha",
]
FIRST = SCOPE + ["github.run_attempt == '1'"]


def workflow(name):
    return (ROOT / "workflows" / name).read_text(encoding="utf-8")


def jobs(text):
    parts = re.split(r"^  ([\w-]+):\n", text.split("\njobs:\n", 1)[1], flags=re.M)
    return dict(zip(parts[1::2], parts[2::2], strict=True))


def condition(body, indent=4):
    match = re.search(rf"^{' ' * indent}if: >-\n((?:{' ' * (indent + 2)}.+\n)+)", body, re.M)
    if not match:
        raise AssertionError("Missing workflow condition")
    return " ".join(match[1].split())


class ReleaseWorkflows(unittest.TestCase):
    def test_read_only_ci_keeps_contributor_builds_and_limits_comparison_artifacts(self):
        ci = workflow("ci.yml")
        self.assertIn("  pull_request:", ci)
        for text in (ci, workflow("library-fast-quality.yml")):
            self.assertIn("permissions:\n  contents: read\n\njobs:", text)
            self.assertNotRegex(text, r"secrets\.|:\s*write\b|id-token:|environment:")
        build = jobs(ci)["build-and-test"]
        self.assertNotRegex(build, r"(?m)^    if:")
        self.assertIn("run-blocking-tests.ps1", build)
        # A scheduled review can also use a refreshed main push comparison.
        for name in ("Use the last release version", "Retain main packages"):
            step = build.split("      - name: " + name, 1)[1].split("      - name:", 1)[0]
            self.assertEqual(condition(step, 8), " && ".join(SCOPE + ["github.event_name == 'push'"]))

    def test_automatic_release_and_tagging_share_the_same_event_boundary(self):
        text = workflow("automatic-release.yml")
        self.assertIn("permissions: {}", text)
        self.assertIn("workflows: [CI]", text)
        release = jobs(text)
        self.assertEqual(set(release), {"release", "tag"})
        event = (
            "(github.event_name == 'schedule' || github.event_name == 'workflow_dispatch' || "
            "(github.event_name == 'workflow_run' && github.event.action == 'completed' && "
            "github.event.workflow_run.name == 'CI' && github.event.workflow_run.path == '.github/workflows/ci.yml' && "
            "github.event.workflow_run.event == 'push' && github.event.workflow_run.conclusion == 'success' && "
            "github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.head_sha == github.sha && "
            "toJSON(github.event.workflow_run.run_attempt) == '1' && "
            f"toJSON(github.event.workflow_run.head_repository.id) == '{REPO_ID}' && "
            f"github.event.workflow_run.head_repository.full_name == '{REPO}' && "
            "toJSON(github.event.workflow_run.head_repository.fork) == 'false' && "
            "toJSON(github.event.workflow_run.head_repository.private) == 'false'))"
        )
        boundary = " && ".join(FIRST + [event])
        self.assertEqual(condition(release["release"]), boundary)
        tag = release["tag"]
        self.assertIn("needs: release", tag)
        self.assertIn("environment: release-tags", tag)
        self.assertEqual(condition(tag), boundary + " && needs.release.result == 'success' && "
                         "(needs.release.outputs.action == 'tag' || needs.release.outputs.action == 'notes') && "
                         "needs.release.outputs.commit != '' && needs.release.outputs.version != ''")
        self.assertIn("needs.release.outputs.action == 'tag' && secrets.RELEASE_TAG_KEY || ''", tag)

    def test_all_producer_jobs_require_protected_dispatch(self):
        text = workflow("publish-nuget-packages.yml")
        self.assertIn("permissions: {}", text)
        producer = jobs(text)
        self.assertEqual(set(producer), {"publish", "construct-nuget", "request-signed-promotion"})
        boundary = " && ".join(FIRST + ["github.event_name == 'workflow_dispatch'",
                                        "(inputs.expected_commit == '' || inputs.expected_commit == github.sha)",
                                        "inputs.version != ''"])
        self.assertEqual(condition(producer["publish"]), boundary + " && "
                         "(toJSON(inputs.sign_only) == 'false' || toJSON(inputs.sign_only) == 'true') && "
                         "(toJSON(inputs.request_signed_promotion) == 'false' || toJSON(inputs.request_signed_promotion) == 'true') && "
                         "!(inputs.sign_only && inputs.request_signed_promotion)")
        self.assertNotIn(": write", producer["publish"])
        for name, predecessor in (("construct-nuget", "publish"), ("request-signed-promotion", "construct-nuget")):
            with self.subTest(name=name):
                self.assertIn(f"needs: {predecessor}", producer[name])
                guard = condition(producer[name])
                self.assertTrue(guard.startswith(boundary + f" && needs.{predecessor}.result == 'success' && "
                                                 "vars.SIGNED_RELEASES_ONLY == 'true' && "))
        self.assertIn("needs.construct-nuget.outputs.destination == 'public'", condition(producer["request-signed-promotion"]))


if __name__ == "__main__":
    unittest.main(verbosity=2)
