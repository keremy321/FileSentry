"""Compares the results of scripts/benchmark.sh with the budgets and prints a Markdown table.

Every round gives one value per side. The change is the median of the changes within the rounds,
because both sides of a round are measured directly after each other. A few values need more files
than one round has. For them, the files of all rounds are compared at once. Exits with 1 when a
budget is broken or a value is missing. docs/performance.md gives the reason for each budget.

The worker of v1.1.0 looked for work every second. A newer version must need clearly less idle CPU time
than v1.1.0 (new-worker). Two copies with the same worker must need about the same (same-worker).

Usage: python3 -I scripts/lib/benchmark-report.py <results.tsv> full|short new-worker|same-worker
"""

import csv
import math
import sys
from collections import defaultdict
from statistics import median
from typing import Callable, NamedTuple

SIDES = ("baseline", "candidate")
CONTAINERS = {"api": "API", "clamav": "ClamAV", "postgresql": "PostgreSQL", "total": "all containers"}


def p95(values):
    return sorted(values)[math.ceil(0.95 * len(values)) - 1]


class Row(NamedTuple):
    metric: str
    name: str
    unit: str
    # The largest allowed change in a full run: a number in the unit of the value, or a text such as
    # "+10%". None only reports the value.
    budget: float | str | None = None
    # The same for a short run.
    short_budget: float | str | None = None
    # How the values of one round are summarized.
    summary: Callable = median
    # Compares all files of all rounds at once.
    pooled: bool = False
    # The limit is then the smallest allowed change.
    less_is_worse: bool = False


def per_container(metric, name, unit, **budgets):
    return [
        Row(f"{metric}.{container}", f"{name}, {title}", unit, *budgets.get(container, ()))
        for container, title in CONTAINERS.items()
    ]


ROWS = [
    Row("image.application", "Download size, application", "MB", 3.0, 3.0),
    Row("image.total", "Download size, complete API image", "MB", 10.0, 10.0),
    *per_container("idle.memory", "Memory, idle", "MiB",
                   api=(10.0, 10.0), postgresql=(5.0, 5.0), total=("+3%", "+3%")),
    *per_container("small.memory", "Memory, small files", "MiB",
                   api=(10.0, 10.0), postgresql=(5.0, 5.0), total=("+3%", "+3%")),
    *per_container("large.memory", "Memory, large files", "MiB",
                   api=(10.0, 10.0), postgresql=(5.0, 5.0), total=("+3%", "+3%")),
    *per_container("reload.peak", "Peak memory, signature reload", "MiB", total=("+3%", "+3%")),
    *per_container("idle.cpu", "CPU, idle", "% of a core", total=("-20%", "-15%")),
    *per_container("small.cpu", "CPU per small file", "ms", api=("+10%", "+15%"), total=("+10%", "+15%")),
    *per_container("large.cpu", "CPU per large file", "ms", api=("+20%", "+25%"), total=("+10%", "+15%")),
    *per_container("backlog.memory", "Memory, backlog", "MiB"),
    *per_container("backlog.cpu", "CPU per file, backlog", "ms"),
    Row("start", "Start of all containers", "s"),
    Row("restart", "Restart of the API until ready", "s", "+20%", "+25%"),
    Row("reload.seconds", "Signature reload", "s"),
    Row("single.upload", "Upload, one small file, median", "ms", pooled=True),
    Row("single.upload", "Upload, one small file, p95", "ms", summary=p95, pooled=True),
    Row("single.clean", "Upload until Clean, one small file, median", "ms", "+20%", pooled=True),
    Row("single.clean", "Upload until Clean, one small file, p95", "ms", "+20%", summary=p95, pooled=True),
    Row("small.upload", "Upload, 4 at once, small files, median", "ms", "+25%"),
    Row("small.upload", "Upload, 4 at once, small files, p95", "ms", summary=p95, pooled=True),
    Row("large.upload", "Upload, 4 at once, large files, median", "ms", "+30%"),
    Row("large.upload", "Upload, 4 at once, large files, p95", "ms", summary=p95, pooled=True),
    Row("small.scan", "Scan, small files, median", "ms", "+15%"),
    Row("small.scan", "Scan, small files, p95", "ms", summary=p95, pooled=True),
    Row("large.scan", "Scan, large files, median", "ms", "+10%"),
    Row("large.scan", "Scan, large files, p95", "ms", summary=p95, pooled=True),
    Row("small.throughput", "Throughput, small files", "files/s", "-15%", "-20%", less_is_worse=True),
    Row("large.throughput", "Throughput, large files", "files/s", "-10%", "-15%", less_is_worse=True),
    Row("backlog.throughput", "Throughput, backlog", "files/s"),
]


def number(value, sign=""):
    digits = 0 if abs(value) >= 100 else 1 if abs(value) >= 10 else 2
    return f"{value:{sign}.{digits}f}"


def with_range(values):
    return f"{number(median(values))} ({number(min(values))} to {number(max(values))})"


def main(path, mode, worker):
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
        if row.metric == "idle.cpu.total" and worker == "same-worker":
            budget = "+10%" if mode == "full" else "+15%"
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
        if row.pooled:
            all_old, all_new = ([x for n in rounds for x in values[side, row.metric, n]] for side in SIDES)
            change = 100 * (row.summary(all_new) / row.summary(all_old) - 1)
        verdict = limit = ""
        if budget is not None:
            allowed = float(budget.rstrip("%")) if relative else budget
            limit = f"{allowed:+g}{unit}"
            verdict = "ok"
            if (change < allowed) if row.less_is_worse else (change > allowed):
                verdict = "**broken**"
                broken.append(row.name)
        print(f"| {row.name} | {row.unit} | {with_range(old)} | {with_range(new)} "
              f"| {change:+.1f}{unit} | {limit} | {verdict} |")

    print("\n" + (f"**Broken budgets:** {', '.join(broken)}." if broken else "**All budgets are met.**"))
    return 1 if broken else 0


if __name__ == "__main__":
    if (len(sys.argv) != 4 or sys.argv[2] not in ("full", "short")
            or sys.argv[3] not in ("new-worker", "same-worker")):
        sys.exit(__doc__)
    sys.exit(main(*sys.argv[1:]))
