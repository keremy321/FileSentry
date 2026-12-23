"""Verify the client release commit and the owner's deployment approval."""

import json
import os
import subprocess
import sys

REPOSITORY = "keremy321/FileSentry"
GITHUB_ACTIONS_APP_ID = 15368
CHECKS = {
    "ci.yml": {"Build and test", "Audit NuGet packages"},
    "codeql.yml": {"Analyze (C#)"},
    "security.yml": {"Gitleaks (full history)", "Trivy (configuration)", "Trivy (API container image)"},
}
SCANS = {("CodeQL", "/language:csharp"), ("Trivy", "trivy-config"), ("Trivy", "trivy-image")}


def api(path):
    return json.loads(subprocess.check_output(["gh", "api", f"repos/{REPOSITORY}/{path}"]))


def succeeded(item, sha):
    return item["head_sha"] == sha and item["status"] == "completed" and item["conclusion"] == "success"


def check_commit(sha, ref):
    # Both release tags must use the final tested commit. Stop if main advances
    # or the tag moves while waiting for review.
    for name in {"refs/heads/main", ref}:
        if api(f"commits/{name}")["sha"] != sha:
            raise SystemExit("Release must point to the current main commit.")

    # Stop on new requirements until we can tie them to the right workflow.
    known_checks = set.union(*CHECKS.values())
    for rule in api("rules/branches/main?per_page=100"):
        if rule["type"] == "required_status_checks":
            for check in rule["parameters"]["required_status_checks"]:
                if check["integration_id"] != GITHUB_ACTIONS_APP_ID or check["context"] not in known_checks:
                    raise SystemExit("Unrecognized required check on main. Review the release policy.")
        if rule["type"] == "code_scanning":
            for scanner in rule["parameters"]["code_scanning_tools"]:
                if scanner["tool"] not in {tool for tool, _ in SCANS}:
                    raise SystemExit("Unrecognized required scanner on main. Review the release policy.")

    # Bind each check to its actual workflow's main push, not a same-named PR
    # job or a successful build of another commit.
    for workflow, required in CHECKS.items():
        runs = api(f"actions/workflows/{workflow}/runs?branch=main&event=push&head_sha={sha}")["workflow_runs"]
        if len(runs) != 1 or not succeeded(runs[0], sha):
            raise SystemExit(f"Missing, ambiguous or unsuccessful main push for {workflow} at {sha}.")
        jobs = api(f"actions/runs/{runs[0]['id']}/jobs?filter=latest&per_page=100")["jobs"]
        passed = {job["name"] for job in jobs if succeeded(job, sha)}
        if not required <= passed:
            raise SystemExit(f"Required checks did not pass at {sha}: {sorted(required - passed)}")

    # Successful SARIF uploads alone do not prove the analyses are clean.
    pending = SCANS.copy()
    for analysis in api("code-scanning/analyses?ref=refs/heads/main&per_page=100"):
        key = (analysis["tool"]["name"], analysis["category"])
        if key in pending and analysis["commit_sha"] == sha:
            if analysis["error"] != "" or analysis["results_count"] != 0:
                raise SystemExit(f"Review code scanning results for {key} at {sha}.")
            pending.remove(key)
    if pending:
        raise SystemExit(f"Missing code scanning results at {sha}: {sorted(pending)}")
    print(f"Required main checks and scans passed at {sha}.")


def check_approval(run_id):
    # A missing environment can be auto-created without protection rules.
    for review in api(f"actions/runs/{run_id}/approvals"):
        if (review["state"].lower() == "approved" and review["user"]["login"] == "keremy321"
                and any(env["name"] == "nuget-preview" for env in review["environments"])):
            return
    raise SystemExit("Missing owner approval for nuget-preview.")


def main(arguments):
    if arguments == ["--approved"]:
        check_approval(os.environ["GITHUB_RUN_ID"])
    elif arguments:
        raise SystemExit("Unexpected arguments.")
    check_commit(os.environ["GITHUB_SHA"], os.environ["GITHUB_REF"])


if __name__ == "__main__":
    main(sys.argv[1:])
