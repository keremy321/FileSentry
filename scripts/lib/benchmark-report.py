"""Compares the results of scripts/benchmark.sh with the budgets and prints a Markdown table.

Every round gives one value per side. The change is the median of the changes within the rounds,
because both sides of a round are measured directly after each other. Exits with 1 when a budget is
broken or a value is missing. docs/performance.md gives the reason for each budget.

Usage: python3 -I scripts/lib/benchmark-report.py <results.tsv> full|short
"""

import csv
import math
import sys
from collections import defaultdict
from statistics import median
from typing import Callable, NamedTuple

CONTAINERS = {"api": "API", "clamav": "ClamAV", "postgresql": "PostgreSQL", "total": "all containers"}


def p95(values):
    return sorted(values)[math.ceil(0.95 * len(values)) - 1]


class Row(NamedTuple):
    metric: str
    name: str
    unit: str
    # The largest allowed change in a full run: a number in the unit of the value, or a text such as
    # "+10%". A negative limit means that less is worse. None only reports the value.
    budget: float | str | None = None
    # The same for a short run.
    short_budget: float | str | None = None
    # How the values of one round are summarized.
    summary: Callable = median


def per_container(metric, name, unit, **budgets):
    return [
        Row(f"{metric}.{container}", f"{name}, {title}", unit, *budgets.get(container, ()))
        for container, title in CONTAINERS.items()
    ]


ROWS = [
    Row("image.application", "Download size, application", "MB", 3.0, 3.0),
    Row("image.total", "Download size, complete API image", "MB", 10.0, 10.0),
    *per_container("idle.memory", "Memory, idle", "MiB"),
    *per_container("small.memory", "Memory, small files", "MiB"),
    *per_container("small.peak", "Peak memory, small files", "MiB"),
    *per_container("large.memory", "Memory, large files", "MiB"),
    *per_container("large.peak", "Peak memory, large files", "MiB"),
    *per_container("reload.peak", "Peak memory, signature reload", "MiB"),
    *per_container("idle.cpu", "CPU, idle", "% of a core"),
    *per_container("small.cpu", "CPU per small file", "ms"),
    *per_container("large.cpu", "CPU per large file", "ms"),
    *per_container("backlog.cpu", "CPU per file, backlog", "ms"),
    Row("start", "Start of all containers", "s"),
    Row("restart", "Restart of the API until ready", "s"),
    Row("reload.seconds", "Signature reload", "s"),
    Row("single.upload", "Upload, one small file, median", "ms"),
    Row("single.upload", "Upload, one small file, p95", "ms", summary=p95),
    Row("single.clean", "Upload until Clean, one small file, median", "ms"),
    Row("single.clean", "Upload until Clean, one small file, p95", "ms", summary=p95),
    *[
        Row(f"{size}.{step}", f"{title} {size} files, {name}", "ms", summary=summary)
        for step, title in (("upload", "Upload, 4 at once,"), ("scan", "Scan,"))
        for size in ("small", "large")
        for name, summary in (("median", median), ("p95", p95))
    ],
    Row("small.throughput", "Throughput, small files", "files/s"),
    Row("large.throughput", "Throughput, large files", "files/s"),
    Row("backlog.throughput", "Throughput, backlog", "files/s"),
]


def number(value, sign=""):
    digits = 0 if abs(value) >= 100 else 1 if abs(value) >= 10 else 2
    return f"{value:{sign}.{digits}f}"


def with_range(values):
    return f"{number(median(values))} ({number(min(values))} to {number(max(values))})"


def main(path, mode):
    values = defaultdict(list)
    with open(path, encoding="utf-8") as results:
        for side, round_number, metric, value in csv.reader(results, delimiter="\t"):
            values[side, metric, int(round_number)].append(float(value))

    broken = []
    print("Each value is the median of all rounds, with the lowest and the highest round.\n")
    print("| Value | Unit | Baseline | Candidate | Change | Budget | |")
    print("|---|---|---|---|---|---|---|")
    for row in ROWS:
        budget = row.budget if mode == "full" else row.short_budget
        rounds = sorted(n for side, metric, n in values if side == "baseline" and metric == row.metric)
        if not rounds:
            if budget is not None:
                broken.append(f"{row.name} (not measured)")
            continue
        old = [row.summary(values["baseline", row.metric, n]) for n in rounds]
        new = [row.summary(values["candidate", row.metric, n]) for n in rounds]
        relative = not isinstance(budget, float)
        changes = [100 * (b / a - 1) if relative else b - a for a, b in zip(old, new)]
        change, unit = median(changes), "%" if relative else f" {row.unit}"
        verdict = limit = ""
        if budget is not None:
            allowed = float(budget.rstrip("%")) if relative else budget
            limit = f"{allowed:+g}{unit}"
            verdict = "ok"
            if (change < allowed) if allowed < 0 else (change > allowed):
                verdict = "**broken**"
                broken.append(row.name)
        print(f"| {row.name} | {row.unit} | {with_range(old)} | {with_range(new)} "
              f"| {change:+.1f}{unit} | {limit} | {verdict} |")

    print("\n" + (f"**Broken budgets:** {', '.join(broken)}." if broken else "**All budgets are met.**"))
    return 1 if broken else 0


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[2] not in ("full", "short"):
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1], sys.argv[2]))
