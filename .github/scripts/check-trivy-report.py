#!/usr/bin/env python3
"""Fail-closed policy gate for Trivy JSON reports.

Trivy's own exit code proves only that no finding matched its filters; it does not prove
that anything was scanned. This gate evaluates the JSON report and also requires the
expected scan coverage, so an excluded target or an empty scan cannot pass silently.

config mode fails when:
* the report cannot be parsed;
* the expected Dockerfile target is missing or executed no checks;
* any misconfiguration check failed, at any severity.

image mode fails when:
* the report cannot be parsed or has no detected operating system;
* no OS package result or no FileSentry.Api .NET dependency result is present;
* any HIGH or CRITICAL vulnerability with a fixed version is reported (the scan runs with
  --ignore-unfixed);
* any embedded secret is reported, at any severity.

Usage: check-trivy-report.py config <report.json> <expected-dockerfile-target>
       check-trivy-report.py image <report.json>
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

BLOCKING_VULNERABILITY_SEVERITIES = {"HIGH", "CRITICAL"}
APPLICATION_DEPS_FILE = "FileSentry.Api.deps.json"


def fail(message: str) -> int:
    print(f"::error title=Trivy policy::{message}")
    return 1


def load(path: str) -> dict | None:
    try:
        report = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        print(f"::error title=Trivy policy::Could not read the report: {error}")
        return None
    return report if isinstance(report, dict) else None


def check_config(report: dict, expected_target: str) -> int:
    results = report.get("Results") or []
    target = next((result for result in results if result.get("Target") == expected_target), None)
    if target is None:
        return fail(f"Expected configuration target '{expected_target}' was not scanned.")

    summary = target.get("MisconfSummary") or {}
    executed = int(summary.get("Successes", 0)) + int(summary.get("Failures", 0))
    if executed < 1:
        return fail(f"No configuration checks ran against '{expected_target}'.")

    failures = [
        (result.get("Target", "<unknown>"), misconfiguration)
        for result in results
        for misconfiguration in result.get("Misconfigurations") or []
        if misconfiguration.get("Status") == "FAIL"
    ]
    for target_name, misconfiguration in failures:
        print(
            f"{misconfiguration.get('Severity', '?'):<9} {misconfiguration.get('ID', '?')} "
            f"{misconfiguration.get('Title', '')} [{target_name}]"
        )
    if failures:
        return fail(f"{len(failures)} misconfiguration finding(s).")

    print(f"{executed} configuration check(s) ran against '{expected_target}' without failures.")
    return 0


def check_image(report: dict) -> int:
    if not (report.get("Metadata") or {}).get("OS"):
        return fail("No operating system was detected in the image; the scan is incomplete.")

    results = report.get("Results") or []
    if not any(result.get("Class") == "os-pkgs" for result in results):
        return fail("No OS package result is present; the scan is incomplete.")
    if not any(
        result.get("Type") == "dotnet-core"
        and str(result.get("Target", "")).endswith(APPLICATION_DEPS_FILE)
        for result in results
    ):
        return fail(f"No {APPLICATION_DEPS_FILE} result is present; the scan is incomplete.")

    blocking = []
    secrets = []
    for result in results:
        target = result.get("Target", "<unknown>")
        for vulnerability in result.get("Vulnerabilities") or []:
            if vulnerability.get("Severity") in BLOCKING_VULNERABILITY_SEVERITIES:
                blocking.append((target, vulnerability))
        for secret in result.get("Secrets") or []:
            secrets.append((target, secret))

    for target, vulnerability in blocking:
        print(
            f"{vulnerability.get('Severity'):<9} {vulnerability.get('VulnerabilityID')} "
            f"{vulnerability.get('PkgName')} {vulnerability.get('InstalledVersion')} -> "
            f"{vulnerability.get('FixedVersion')} [{target}]"
        )
    for target, secret in secrets:
        # Never print the matched secret itself.
        print(f"{secret.get('Severity', '?'):<9} secret {secret.get('RuleID')} [{target}]")

    if blocking or secrets:
        return fail(
            f"{len(blocking)} fixable HIGH/CRITICAL vulnerability finding(s) and "
            f"{len(secrets)} embedded secret finding(s)."
        )

    print("No fixable HIGH/CRITICAL vulnerabilities or embedded secrets in the image.")
    return 0


def main(argv: list[str]) -> int:
    if len(argv) == 4 and argv[1] == "config":
        report = load(argv[2])
        return fail("Unreadable configuration report.") if report is None else check_config(report, argv[3])
    if len(argv) == 3 and argv[1] == "image":
        report = load(argv[2])
        return fail("Unreadable image report.") if report is None else check_image(report)
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
