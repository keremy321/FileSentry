import io
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

import client_package as package
import client_release as release

VERSION = "1.1.0-preview.1"
TAG = f"client-v{VERSION}"
EMPTY = {"totalHits": 0, "data": []}
LISTED = {"totalHits": 1, "data": [{"id": package.PACKAGE, "owners": ["Maintainer"]}]}
OLDER = {"versions": ["1.0.0"]}


class PackageTests(unittest.TestCase):
    def test_only_exact_preview_tag_matches(self):
        package.check_version(VERSION, TAG)
        for tag in ("v1.1.0", "client-v1.1.0-preview.2", TAG + "$(false)", TAG + "\n"):
            with self.subTest(tag=tag), self.assertRaises(SystemExit):
                package.check_version(VERSION, tag)
        with self.assertRaises(SystemExit):
            package.check_version("1.1.0", "client-v1.1.0")

    def test_free_requires_empty_search_and_index_404(self):
        response = io.BytesIO(b'{"totalHits":0,"data":[]}')
        response.status, response.url = 200, package.SEARCH
        missing = urllib.error.HTTPError(package.INDEX, 404, "", {}, None)
        with patch("urllib.request.urlopen", side_effect=[response, missing]):
            package.check_id(VERSION, "")

    def test_expected_owner_is_case_insensitive(self):
        with patch.object(package, "fetch", side_effect=[LISTED, OLDER]):
            package.check_id(VERSION, "maintainer")

    def test_foreign_or_unconfigured_owner(self):
        for owner, reason in [("other", "another owner"), ("", "NUGET_USER")]:
            with patch.object(package, "fetch", side_effect=[LISTED, OLDER]), self.assertRaisesRegex(SystemExit, reason):
                package.check_id(VERSION, owner)

    def test_existing_version_even_if_unlisted(self):
        for search in (EMPTY, LISTED):
            with patch.object(package, "fetch", side_effect=[search, {"versions": [VERSION.upper()]}]):
                with self.assertRaisesRegex(SystemExit, "already exists"):
                    package.check_id(VERSION, "Maintainer")

    def test_unknown_owner_inconsistent_or_failed_lookup(self):
        for responses in ([EMPTY, OLDER], [LISTED, None], [{}, None], [TimeoutError()],
                          [EMPTY, urllib.error.HTTPError(package.INDEX, 503, "", {}, None)],
                          [urllib.error.HTTPError(package.SEARCH, 404, "", {}, None)]):
            with patch.object(package, "fetch", side_effect=responses), self.assertRaisesRegex(SystemExit, "lookup failed"):
                package.check_id(VERSION, "Maintainer")

    def test_null_index_is_not_a_404(self):
        response = io.BytesIO(b"null")
        response.status, response.url = 200, package.INDEX
        with patch("urllib.request.urlopen", return_value=response), self.assertRaises(SystemExit):
            package.fetch(package.INDEX)

    def test_changed_package_or_symbols(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            main = directory / f"{package.PACKAGE}.{VERSION}.nupkg"
            symbols = main.with_suffix(".snupkg")
            for target in (main, symbols):
                main.write_bytes(b"package")
                symbols.write_bytes(b"symbols")
                hashes = package.sha256(main), package.sha256(symbols)
                package.verify_files(directory, VERSION, *hashes)
                target.write_bytes(b"changed")
                with self.assertRaisesRegex(SystemExit, "SHA-256 mismatch"):
                    package.verify_files(directory, VERSION, *hashes)


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.ref = "refs/tags/" + TAG
        self.responses = {"commits/refs/heads/main": {"sha": "abc"}, f"commits/{self.ref}": {"sha": "abc"}}
        self.responses["rules/branches/main?per_page=100"] = []
        success = {"status": "completed", "conclusion": "success", "head_sha": "abc"}
        for workflow, names in release.CHECKS.items():
            runs = f"actions/workflows/{workflow}/runs?branch=main&event=push&head_sha=abc"
            self.responses[runs] = {"workflow_runs": [dict(success, id=workflow)]}
            jobs = f"actions/runs/{workflow}/jobs?filter=latest&per_page=100"
            self.responses[jobs] = {"jobs": [dict(success, name=name) for name in names]}
        self.jobs = self.responses["actions/runs/ci.yml/jobs?filter=latest&per_page=100"]["jobs"]
        self.scans = [dict(tool={"name": tool}, category=category, commit_sha="abc", error="", results_count=0)
                      for tool, category in release.SCANS]
        self.responses["code-scanning/analyses?ref=refs/heads/main&per_page=100"] = self.scans
        self.enterContext(patch.object(release, "api", side_effect=self.responses.__getitem__))

    def test_exact_main_push_passes(self):
        release.check_commit("abc", self.ref)

    def test_not_on_main_or_tag_moved(self):
        for name in ("refs/heads/main", self.ref):
            with patch.dict(self.responses, {"commits/" + name: {"sha": "other"}}):
                with self.assertRaisesRegex(SystemExit, "main commit"):
                    release.check_commit("abc", self.ref)

    def test_required_job_must_succeed_on_this_commit(self):
        for change in ({"head_sha": "other"}, {"status": "queued"}, {"conclusion": "skipped"}, {"name": "other"}):
            with patch.dict(self.jobs[0], change), self.assertRaisesRegex(SystemExit, "Required checks"):
                release.check_commit("abc", self.ref)

    def test_unknown_required_check_blocks_release(self):
        check = {"context": "Additional review", "integration_id": release.GITHUB_ACTIONS_APP_ID}
        self.responses["rules/branches/main?per_page=100"].append(
            {"type": "required_status_checks", "parameters": {"required_status_checks": [check]}})
        with self.assertRaisesRegex(SystemExit, "Unrecognized required check"):
            release.check_commit("abc", self.ref)

    def test_require_clean_scans_for_this_commit(self):
        for change in ({"commit_sha": "other"}, {"error": "failed"}, {"results_count": 1}):
            with patch.dict(self.scans[0], change), self.assertRaises(SystemExit):
                release.check_commit("abc", self.ref)

    def test_only_owner_approval_of_this_environment(self):
        reviews = self.responses["actions/runs/123/approvals"] = []
        with self.assertRaises(SystemExit):
            release.check_approval(123)
        reviews.append(dict(state="approved", user={"login": "keremy321"}, environments=[{"name": "nuget-preview"}]))
        release.check_approval(123)
        for change in ({"user": {"login": "other"}}, {"state": "rejected"}, {"environments": [{"name": "other"}]}):
            with patch.dict(reviews[0], change), self.assertRaises(SystemExit):
                release.check_approval(123)
