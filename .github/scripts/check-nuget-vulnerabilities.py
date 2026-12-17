#!/usr/bin/env python3
"""Fail-closed gate for `dotnet package list --vulnerable --include-transitive --format json`.

`dotnet package list --vulnerable` exits 0 even when vulnerable packages are found, so CI
evaluates its JSON report here. The gate fails when:

* the report cannot be read or parsed, or uses an unknown format version;
* the report contains no projects (nothing was audited);
* the report lists any problem (for example an unreachable source or unrestored project);
* any direct or transitive package has at least one advisory, regardless of severity.

Usage: check-nuget-vulnerabilities.py <report.json>
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

SUPPORTED_REPORT_VERSION = 1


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


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2

    try:
        report = json.loads(Path(argv[1]).read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        return fail(f"Could not read the audit report: {error}")

    if not isinstance(report, dict) or report.get("version") != SUPPORTED_REPORT_VERSION:
        return fail("Unexpected audit report format; refusing to treat it as clean.")

    projects = report.get("projects") or []
    if not projects:
        return fail("The audit report contains no projects; nothing was audited.")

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
