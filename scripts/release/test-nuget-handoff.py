"""Exercise the candidate builder and readback guard with the locally packed libraries."""
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path
import runpy
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

SIGNING = Path(__file__).resolve().parents[2] / ".github/signing"
sys.path.insert(0, str(SIGNING))
import producer_batch_guard as batch

builder = runpy.run_path(str(SIGNING / "prepare-nuget.py"))
PROFILE = json.loads((SIGNING / "producer-profile.json").read_bytes())
REPO = PROFILE["repository"]
OWNER = PROFILE["repository_id"]
MANIFEST = "release-manifest.json"
SOURCE = dict(full_name=REPO, id=OWNER, default_branch="main", private=False, fork=False)


def archive(files):
    data = BytesIO()
    with ZipFile(data, "w") as bundle:
        for name, content in files.items():
            bundle.writestr(name, content)
    return data.getvalue()


class Handoff(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.packages = {p.name: p.read_bytes() for p in folder.glob("*.nupkg")}
        cls.revision = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
        cls.source_run = dict(id=123, head_sha=cls.revision, head_branch="main",
                              repository_id=OWNER, head_repository_id=OWNER)
        cls.env = dict(SIGNED_ONLY="true", GITHUB_REPOSITORY=REPO, GITHUB_REPOSITORY_ID=str(OWNER),
                       GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_RUN_ATTEMPT="1", GITHUB_RUN_ID="123",
                       GITHUB_REF="refs/heads/main", GITHUB_REF_PROTECTED="true", GITHUB_SHA=cls.revision,
                       GITHUB_WORKFLOW_REF=f"{REPO}/{PROFILE['workflow']}@refs/heads/main",
                       GITHUB_WORKFLOW_SHA=cls.revision)
        cls.sign_only = cls.build()
        cls.promotion = cls.build(public=True)

    @classmethod
    def build(cls, public=False, packages=None, **changes):
        data = archive(cls.packages if packages is None else packages)
        item = dict(id=456, name="qualified-packages", expired=False, workflow_run=cls.source_run,
                    size_in_bytes=len(data), digest="sha256:" + sha256(data).hexdigest())
        listing = json.dumps(dict(total_count=1, artifacts=[item])).encode()
        with TemporaryDirectory() as tmp:
            env = dict(cls.env, PROFILE="nuget-packages", RUNNER_TEMP=tmp, REQUESTED_VERSION=version,
                       BUILD_ARTIFACT=item["name"], SIGN_ONLY=str(not public).lower(), PROMOTION=str(public).lower(),
                       IDENTITIES=json.dumps([p["id"] for p in PROFILE["packages"]]))
            env.update(changes)
            with patch.dict(builder["ENV"], env, clear=True), patch.object(subprocess, "check_output", return_value=listing), \
                    patch.object(subprocess, "run", side_effect=lambda args, stdout, check: stdout.write(data)):
                builder["main"]()
            return {p.name: p.read_bytes() for p in (Path(tmp) / "candidate").iterdir()}

    def verify(self, files, public=False, *, inputs=None, env=None, record=None, profile=PROFILE, source=SOURCE):
        values = dict(version=version, sign_only=str(not public).lower(), request_signed_promotion=str(public).lower())
        values.update(inputs or {})
        event = dict(inputs=values, repository=source)
        data = archive(files)
        digest = sha256(data).hexdigest()
        context = dict(self.env, SOURCE_ARTIFACT="789", SOURCE_DIGEST=digest)
        context.update(env or {})
        item = dict(id=789, name="candidate-nuget-123-1", expired=False, workflow_run=self.source_run,
                    size_in_bytes=len(data), digest="sha256:" + digest)
        item.update(record or {})
        endpoint = f"repos/{REPO}/actions/artifacts/789"
        replies = {endpoint: json.dumps(item).encode(), endpoint + "/zip": data}
        with patch.object(batch.guard, "api", side_effect=replies.__getitem__):
            return batch.candidate(profile, event, context)

    def test_intent_and_payloads_survive_readback(self):
        for public, files in [(False, self.sign_only), (True, self.promotion)]:
            manifest = json.loads(files[MANIFEST])
            self.assertEqual({k: v for k, v in files.items() if k != MANIFEST}, self.packages)
            self.assertEqual(manifest["artifactMetadata"], {"publicationDestination": "public"} if public else {})
            self.assertEqual(self.verify(files, public), dict(
                mode="request-signed-promotion" if public else "sign-only",
                destination="public" if public else "sign-only", profile=batch.digest(PROFILE), version=version))

    def test_reject_ambiguous_builds(self):
        for change in [dict(SIGNED_ONLY="false"), dict(SIGN_ONLY="false"), dict(PROMOTION="true"),
                       dict(REQUESTED_VERSION="v" + version), dict(REQUESTED_VERSION="")]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.build(**change)
        incomplete = self.packages.copy()
        incomplete.popitem()
        for packages in [incomplete, {**self.packages, "extra.snupkg": b"other"}]:
            with self.assertRaises(ValueError):
                self.build(packages=packages)

    def test_reject_untrusted_dispatch_or_artifact(self):
        for key, value in [("SIGNED_ONLY", "false"), ("GITHUB_RUN_ATTEMPT", "2"), ("GITHUB_EVENT_NAME", "push"),
                           ("GITHUB_EVENT_NAME", "pull_request"), ("GITHUB_EVENT_NAME", "workflow_run"),
                           ("GITHUB_REF", "refs/tags/v" + version), ("GITHUB_REF", "refs/pull/1/merge"),
                           ("GITHUB_REF_PROTECTED", "false"), ("GITHUB_WORKFLOW_SHA", "0" * 40),
                           ("GITHUB_REPOSITORY_ID", "1"), ("SOURCE_DIGEST", "0" * 64)]:
            with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                self.verify(self.sign_only, env={key: value})
        for record in [dict(expired=True), dict(workflow_run=dict(self.source_run, id=124)), dict(id=790)]:
            with self.assertRaises(ValueError):
                self.verify(self.sign_only, record=record)
        with self.assertRaises(ValueError):
            self.verify(self.sign_only, profile=dict(PROFILE, packages=PROFILE["packages"][:-1]))

    def test_reject_forks_and_incomplete_repository_metadata(self):
        fork = dict(SOURCE, id=OWNER + 1, full_name="contributor/library", fork=True)
        with self.assertRaises(ValueError):
            self.verify(self.promotion, public=True, source=fork, env={
                "GITHUB_REPOSITORY": fork["full_name"], "GITHUB_REPOSITORY_ID": str(fork["id"]),
                "GITHUB_WORKFLOW_REF": f"{fork['full_name']}/{PROFILE['workflow']}@refs/heads/main",
            })
        for key in SOURCE:
            with self.subTest(missing=key), self.assertRaises((ValueError, KeyError)):
                self.verify(self.promotion, public=True, source={k: v for k, v in SOURCE.items() if k != key})
        for key in ("fork", "private"):
            for value in (True, None, "false", 0):
                with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                    self.verify(self.promotion, public=True, source={**SOURCE, key: value})

    def test_reject_foreign_or_stale_source_run(self):
        for change in (dict(head_repository_id=OWNER + 1), dict(repository_id=OWNER + 1),
                       dict(head_sha="0" * 40), dict(head_branch="other")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.verify(self.promotion, public=True, record=dict(workflow_run={**self.source_run, **change}))

    def test_reject_intent_changes(self):
        for change in [dict(sign_only="false"), dict(request_signed_promotion="true"),
                       dict(version=version + "-preview"), dict(version="v" + version)]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.verify(self.sign_only, inputs=change)
        with self.assertRaises(ValueError):
            self.verify(self.sign_only, public=True)
        with self.assertRaises(ValueError):
            self.verify(self.promotion)

    def test_reject_partial_and_substituted_packages(self):
        for name in self.packages:
            files = self.sign_only.copy()
            data = files.pop(name)
            with self.subTest(missing=name), self.assertRaises(ValueError):
                self.verify(files)
            files[name] = data + b"changed"
            with self.subTest(digest=name), self.assertRaisesRegex(ValueError, "digest"):
                self.verify(files)
            with ZipFile(BytesIO(data)) as package:
                files[name] = archive({n: package.read(n) for n in package.namelist() if not n.endswith(".dll")})
            manifest = json.loads(files[MANIFEST])
            item, = [i for i in manifest["artifacts"] if i["file"] == name]
            item["sha256"] = sha256(files[name]).hexdigest()
            files[MANIFEST] = json.dumps(manifest).encode()
            with self.subTest(assembly=name), self.assertRaisesRegex(ValueError, "assembly"):
                self.verify(files)


if __name__ == "__main__":
    folder, version = Path(sys.argv[1]), sys.argv[2]
    unittest.main(argv=sys.argv[:1], verbosity=2)
