#!/usr/bin/env python3
"""Fail-closed gate for `dotnet package list --vulnerable --include-transitive --format json`.

`dotnet package list --vulnerable` exits 0 even when vulnerable packages are found, so CI
evaluates its JSON report here. The gate fails when:

* the report cannot be read or parsed, or uses an unknown format version;
* the report contains no projects (nothing was audited);
* the vulnerability sources are not exactly nuget.org (a source without vulnerability
  data would report every package as clean);
* any project listed in the solution file is missing from the report;
* the report lists any problem (for example an unreachable source or unrestored project);
* any direct or transitive package has at least one advisory, regardless of severity.

Usage: check-nuget-vulnerabilities.py <report.json> <solution.slnx>
"""

from __future__ import annotations

import json
import sys
import xml.etree.ElementTree as ElementTree
from pathlib import Path

SUPPORTED_REPORT_VERSION = 1
EXPECTED_SOURCES = ["https://api.nuget.org/v3/index.json"]


def fail(message: str) -> int:
    print(f"::error title=NuGet vulnerability audit::{message}")
    return 1


def collect_problems(node: dict, location: str) -> list[str]:
    problems = []
    for problem in node.get("problems") or []:
        level = problem.get("level", "unknown")
        text = problem.get("text", "<no message>")
        problems.append(f"{location}: [{level}] {text}")
    return problems


def solution_projects(solution: Path) -> set[Path]:
    root = ElementTree.parse(solution).getroot()
    return {
        (solution.parent / element.attrib["Path"]).resolve()
        for element in root.iter("Project")
        if element.attrib.get("Path")
    }


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2

    try:
        expected_projects = solution_projects(Path(argv[2]))
    except (OSError, ElementTree.ParseError, KeyError) as error:
        return fail(f"Could not read the solution file: {error}")
    if not expected_projects:
        return fail("The solution file lists no projects; refusing to audit nothing.")

    try:
        report = json.loads(Path(argv[1]).read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        return fail(f"Could not read the audit report: {error}")

    if not isinstance(report, dict) or report.get("version") != SUPPORTED_REPORT_VERSION:
        return fail("Unexpected audit report format; refusing to treat it as clean.")

    if report.get("sources") != EXPECTED_SOURCES:
        return fail(
            f"Audit sources {report.get('sources')!r} differ from {EXPECTED_SOURCES!r}; "
            "the report cannot be trusted as vulnerability coverage."
        )

    projects = report.get("projects") or []
    if not projects:
        return fail("The audit report contains no projects; nothing was audited.")

    reported_projects = {Path(project.get("path", "")).resolve() for project in projects}
    missing_projects = sorted(str(path) for path in expected_projects - reported_projects)
    if missing_projects:
        return fail(f"Solution projects missing from the audit report: {missing_projects}")

    problems = collect_problems(report, "report")
    findings = []
    for project in projects:
        project_path = project.get("path", "<unknown project>")
        problems.extend(collect_problems(project, project_path))
        for framework in project.get("frameworks") or []:
            target = framework.get("framework", "<unknown framework>")
            for scope in ("topLevelPackages", "transitivePackages"):
                for package in framework.get(scope) or []:
                    for vulnerability in package.get("vulnerabilities") or []:
                        findings.append(
                            (
                                project_path,
                                target,
                                "direct" if scope == "topLevelPackages" else "transitive",
                                package.get("id", "<unknown>"),
                                package.get("resolvedVersion", "<unknown>"),
                                vulnerability.get("severity", "<unknown>"),
                                vulnerability.get("advisoryurl", "<no advisory url>"),
                            )
                        )

    for problem in problems:
        print(f"::error title=NuGet audit problem::{problem}")

    for project_path, target, kind, package_id, version, severity, url in findings:
        print(f"{severity:<9} {kind:<10} {package_id} {version} ({target}) {url} [{project_path}]")

    if findings:
        return fail(f"{len(findings)} vulnerable package advisory finding(s) across the solution.")
    if problems:
        return fail(f"{len(problems)} problem(s) prevented a trustworthy audit.")

    print(f"No known vulnerable direct or transitive packages in {len(projects)} project(s).")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
