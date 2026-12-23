import contextlib
import io
import os
import tempfile
import unittest
import urllib.error
import zipfile
from pathlib import Path
from unittest.mock import patch

import client_package as package
import client_release as release

VERSION = "1.1.0-preview.1"
TAG = f"client-v{VERSION}"
EMPTY = {"totalHits": 0, "data": []}
LISTED = {"totalHits": 1, "data": [{"id": package.PACKAGE, "owners": ["Maintainer"]}]}
OLDER = {"versions": ["1.0.0"]}


class IsolatedTests(unittest.TestCase):
    # The tests also run inside a workflow. Its event, tag and settings must not change the results,
    # and simulated notices must not appear as its annotations.
    def setUp(self):
        kept = {name: value for name, value in os.environ.items() if not name.startswith(("GITHUB_", "NUGET_"))}
        self.enterContext(patch.dict(os.environ, kept, clear=True))
        self.enterContext(contextlib.redirect_stdout(io.StringIO()))


class PackageTests(IsolatedTests):
    @staticmethod
    def stop(message):
        raise SystemExit(message)

    def test_only_exact_preview_tag_matches(self):
        package.check_version(VERSION, TAG)
        for tag in ("v1.1.0", "client-v1.1.0-preview.2", TAG + "$(false)", TAG + "\n"):
            with self.subTest(tag=tag), self.assertRaises(SystemExit):
                package.check_version(VERSION, tag)
        for version in ("1.1.0", VERSION + "x", VERSION + "\n"):
            with self.subTest(version=version), self.assertRaisesRegex(SystemExit, "numeric preview"):
                package.check_version(version, f"client-v{version}")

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

    # Through the real fetch: only a 404 from the version index itself means "free".
    def test_only_a_404_from_the_index_means_free(self):
        def answer(body, status=200, url=package.SEARCH):
            response = io.BytesIO(body)
            response.status, response.url = status, url
            return response

        empty = b'{"totalHits":0,"data":[]}'
        elsewhere = "https://example.invalid/index.json"
        for responses in ([answer(empty), urllib.error.HTTPError(package.INDEX, 503, "", {}, None)],
                          [answer(empty), urllib.error.HTTPError(elsewhere, 404, "", {}, None)],
                          [answer(empty, status=206)],
                          [answer(empty, url=elsewhere)]):
            with self.subTest(responses=responses), patch("urllib.request.urlopen", side_effect=responses):
                with self.assertRaises(SystemExit):
                    package.check_id(VERSION, "")

    def test_published_version_blocks_everything_but_pull_requests(self):
        published = {"versions": [VERSION]}
        for event in ("push", "workflow_dispatch", ""):
            with patch.dict(os.environ, GITHUB_EVENT_NAME=event), \
                    patch.object(package, "fetch", side_effect=[LISTED, published]), \
                    self.assertRaisesRegex(SystemExit, "already exists"):
                package.check_id(VERSION, "Maintainer")
        with patch.dict(os.environ, GITHUB_EVENT_NAME="pull_request"):
            with patch.object(package, "fetch", side_effect=[LISTED, published]):
                package.check_id(VERSION, "Maintainer")
            with patch.object(package, "fetch", side_effect=[LISTED, published]), \
                    self.assertRaisesRegex(SystemExit, "another owner"):
                package.check_id(VERSION, "other")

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

    def test_additional_or_linked_files(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp) / "feed"
            directory.mkdir()
            main = directory / f"{package.PACKAGE}.{VERSION}.nupkg"
            main.write_bytes(b"package")
            symbols = main.with_suffix(".snupkg")
            symbols.write_bytes(b"symbols")
            hashes = package.sha256(main), package.sha256(symbols)
            extra = directory / "other.nupkg"
            extra.write_bytes(b"other")
            with self.assertRaisesRegex(SystemExit, "Unexpected or missing"):
                package.verify_files(directory, VERSION, *hashes)
            extra.unlink()
            symbols.rename(Path(temp) / "symbols")
            symbols.symlink_to(Path(temp) / "symbols")
            with self.assertRaisesRegex(SystemExit, "SHA-256 mismatch"):
                package.verify_files(directory, VERSION, *hashes)

    def test_inspect_checks_metadata_dependencies_and_commit(self):
        def write(directory, **changes):
            values = dict(id=package.PACKAGE, version=VERSION, license="MIT", commit="abc",
                          source="abc", dependencies="", readme=None) | changes
            main = Path(directory) / f"{package.PACKAGE}.{VERSION}.nupkg"
            with zipfile.ZipFile(main, "w") as archive:
                archive.writestr(f"{package.PACKAGE}.nuspec", f"""<package xmlns="urn:test"><metadata>
<id>{values['id']}</id><version>{values['version']}</version><license>{values['license']}</license>
<readme>README.md</readme><repository commit="{values['commit']}" />{values['dependencies']}
</metadata></package>""")
                archive.writestr("README.md", values["readme"] or (package.PROJECT / "README.md").read_bytes())
                for suffix in ("dll", "xml"):
                    archive.writestr(f"lib/net10.0/{package.PACKAGE}.{suffix}", "content")
            url = f"https://raw.githubusercontent.com/keremy321/FileSentry/{values['source']}/*"
            with zipfile.ZipFile(main.with_suffix(".snupkg"), "w") as archive:
                archive.writestr(f"lib/net10.0/{package.PACKAGE}.pdb", "BSJB" + url)
            return main

        with tempfile.TemporaryDirectory() as temp:
            package.inspect(write(temp), VERSION, "abc")
            for change in (dict(id="Other"), dict(version="1.0.0"), dict(license="other"), dict(commit="other"),
                           dict(source="other"), dict(readme="other"),
                           dict(dependencies='<dependencies><dependency id="Other" /></dependencies>')):
                with self.subTest(change=change), self.assertRaises(SystemExit):
                    package.inspect(write(temp, **change), VERSION, "abc")

    def test_pushed_tag_must_match_the_project_version(self):
        version = package.ET.parse(package.PROJECT / f"{package.PACKAGE}.csproj").findtext("PropertyGroup/Version")
        for tag, reason in (("client-v9.9.9-preview.1", "does not match"), (f"client-v{version}", "reached")):
            with patch.dict(os.environ, GITHUB_REF_TYPE="tag", GITHUB_EVENT_NAME="push", GITHUB_REF_NAME=tag), \
                    patch.object(package, "check_id", side_effect=SystemExit("reached")), \
                    self.assertRaisesRegex(SystemExit, reason):
                package.main("pack", Path("unused"))

    def test_final_verification_needs_an_owner_and_rechecks_the_id(self):
        environment = dict(GITHUB_REF_TYPE="", GITHUB_EVENT_NAME="", PACKAGE_SHA256="a", SYMBOLS_SHA256="b")
        for owner, reason in (("", "Set NUGET_USER"), ("Maintainer", "checked Maintainer")):
            with patch.dict(os.environ, environment, NUGET_USER=owner), \
                    patch.object(package, "verify_files"), \
                    patch.object(package, "check_id", side_effect=lambda _, name: self.stop(f"checked {name}")), \
                    self.assertRaisesRegex(SystemExit, reason):
                package.main("verify", Path("unused"))


class ReleaseTests(IsolatedTests):
    def setUp(self):
        super().setUp()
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

    def test_unknown_required_check_or_scanner_blocks_release(self):
        rules = self.responses["rules/branches/main?per_page=100"]
        known = {"context": "Build and test", "integration_id": release.GITHUB_ACTIONS_APP_ID}
        for check in (known | {"context": "Additional review"}, known | {"integration_id": 1}):
            rules[:] = [{"type": "required_status_checks", "parameters": {"required_status_checks": [check]}}]
            with self.assertRaisesRegex(SystemExit, "Unrecognized required check"):
                release.check_commit("abc", self.ref)
        for tool, accepted in (("CodeQL", True), ("Other", False)):
            rules[:] = [{"type": "code_scanning", "parameters": {"code_scanning_tools": [{"tool": tool}]}}]
            if accepted:
                release.check_commit("abc", self.ref)
                continue
            with self.assertRaisesRegex(SystemExit, "Unrecognized required scanner"):
                release.check_commit("abc", self.ref)

    def test_workflow_run_must_be_the_only_successful_one_for_this_commit(self):
        runs = self.responses["actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=abc"]["workflow_runs"]
        good = runs[0]
        for bad in ([], [good, good], [good | {"conclusion": "failure"}], [good | {"head_sha": "other"}]):
            runs[:] = bad
            with self.subTest(bad=bad), self.assertRaisesRegex(SystemExit, "Missing, ambiguous or unsuccessful"):
                release.check_commit("abc", self.ref)

    # The publish job has no other protection if GitHub created the environment itself.
    def test_approved_option_requires_the_approval(self):
        reviews = self.responses["actions/runs/123/approvals"] = []
        with patch.dict(os.environ, GITHUB_RUN_ID="123", GITHUB_SHA="abc", GITHUB_REF=self.ref):
            release.main([])
            with self.assertRaisesRegex(SystemExit, "Missing owner approval"):
                release.main(["--approved"])
            with self.assertRaisesRegex(SystemExit, "Unexpected arguments"):
                release.main(["--other"])
            reviews.append(dict(state="approved", user={"login": "keremy321"}, environments=[{"name": "nuget-preview"}]))
            release.main(["--approved"])
            with patch.dict(self.responses, {"commits/refs/heads/main": {"sha": "other"}}), \
                    self.assertRaisesRegex(SystemExit, "main commit"):
                release.main(["--approved"])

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
