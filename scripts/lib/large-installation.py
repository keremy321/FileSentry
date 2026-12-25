"""Creates the data of scripts/benchmark-large.sh, walks through a file list, and prints the report.

  records|attempts|events|files <count> <first> <end> <owner>   one table as CSV, or the stored files as tar
  owners                                                        the other owners as CSV
  walk <base URL> <header file>                                 milliseconds of every page of the list
  report <results.tsv> <records of small> <records of large>    a table in Markdown

The same arguments always give the same data, so the tables and the files fit together. <end> is the time of
the newest file in seconds since 1970, and <owner> the ID of the user who owns every second file. With
<first> = 0 the files are finished and spread over a year. Otherwise they wait for a scan and are new.
"""

import csv
import hashlib
import http.client
import io
import sys
import tarfile
import time
from collections import defaultdict
from datetime import datetime, timezone
from statistics import median
from typing import NamedTuple
from urllib.parse import urlsplit
from uuid import UUID

FILE_BYTES = 1000  # one block of the disk
OTHER_OWNERS = 1000
YEAR = 365 * 24 * 3600
SCANNER = "ClamAV 1.4.7/28221/Thu Dec 24 07:25:00 2026"


def make_id(*parts):
    digest = hashlib.sha256("/".join(map(str, parts)).encode()).digest()
    return UUID(bytes=digest[:16], version=4), digest


class File(NamedTuple):
    id: UUID
    owner: str
    status: str
    created: float

    @property
    def content(self):
        # Every file is different, because ClamAV remembers files it has seen.
        return b"\x89PNG\r\n\x1a\n" + hashlib.shake_128(self.id.bytes).digest(FILE_BYTES - 8)

    @property
    def storage_name(self):
        return f"{self.id.hex}.quarantine"

    @property
    def storage_state(self):
        return {"Clean": "Clean", "ScanFailed": "Quarantine", "PendingScan": "Quarantine"}.get(self.status, "Deleted")

    # The attempts and what each of them found.
    @property
    def results(self):
        return {"Clean": ["Clean"], "Deleted": ["Clean"], "Infected": ["Infected"],
                "ScanFailed": ["Failed"] * 3, "PendingScan": []}[self.status]


def create_files(count, first, end, main_owner):
    period = YEAR if first == 0 else 60
    for number in range(first, first + count):
        file_id, digest = make_id("file", number)
        # Of 100 files, 90 are clean, 8 deleted, 1 infected, and 1 failed.
        kind = int.from_bytes(digest[16:20]) % 100
        status = ("PendingScan" if first else "Clean" if kind < 90 else "Deleted" if kind < 98
                  else "Infected" if kind == 98 else "ScanFailed")
        other = int.from_bytes(digest[20:24]) % OTHER_OWNERS
        owner = main_owner if digest[24] % 2 == 0 else str(make_id("owner", other)[0])
        yield File(file_id, owner, status, end - period * (first + count - number) / count)


def timestamp(seconds):
    return datetime.fromtimestamp(seconds, timezone.utc).isoformat()


def correlation(file):
    return file.id.hex[::-1]


def record_rows(files):
    for file in files:
        scanned = timestamp(file.created + 2) if file.results else None
        yield (
            file.id, file.owner, f"document-{file.id.hex[:8]}.png", file.storage_name, file.storage_state, FILE_BYTES,
            hashlib.sha256(file.content).hexdigest(), "image/png", "image/png", correlation(file), file.status,
            len(file.results), scanned, "Win.Test.EICAR_HDB-1" if file.status == "Infected" else None,
            SCANNER if file.results else None, "Timeout" if file.status == "ScanFailed" else None,
            timestamp(file.created), scanned or timestamp(file.created))


def attempt_rows(files):
    for file in files:
        for number, result in enumerate(file.results, 1):
            failed = result == "Failed"
            yield (
                make_id("attempt", file.id, number)[0], file.id, number, timestamp(file.created + 1),
                timestamp(file.created + 2), result, "Timeout" if failed else None, failed,
                "Win.Test.EICAR_HDB-1" if result == "Infected" else None, None if failed else SCANNER)


def event_rows(files):
    for file in files:
        rows = [(file.owner, "UploadAccepted", None, "PendingScan", None, None)]
        for result in file.results:
            event, status = {"Clean": ("ScanClean", "Clean"), "Infected": ("MalwareDetected", "Infected"),
                             "Failed": ("ScanFailed", "ScanFailed")}[result]
            rows.append((None, "ScanStarted", "PendingScan", "Scanning", None, None))
            rows.append((None, event, "Scanning", status, "Timeout" if result == "Failed" else None, 1000))
        if file.status == "Deleted":
            rows.append((file.owner, "FileDeleted", "Clean", "Deleted", None, None))
        for number, (actor, event, before, after, failure, duration) in enumerate(rows):
            yield (make_id("event", file.id, number)[0], actor, file.id, event, timestamp(file.created + number),
                   correlation(file), before, after, failure, duration)


def write_tar(files):
    with tarfile.open(fileobj=sys.stdout.buffer, mode="w|", format=tarfile.USTAR_FORMAT) as archive:
        for file in files:
            if file.storage_state == "Deleted":
                continue
            entry = tarfile.TarInfo(f"{file.storage_state.lower()}/{file.storage_name}")
            entry.size, entry.mode, entry.mtime = FILE_BYTES, 0o600, int(file.created)
            archive.addfile(entry, io.BytesIO(file.content))


def write_owners():
    for number in range(OTHER_OWNERS):
        name = f"owner-{number}@example.test"
        yield make_id("owner", number)[0], "2025-01-01T00:00:00Z", name, name.upper(), name, name.upper(), *([False] * 4), 0


# One connection, so that the times show the API and the database, not the start of a client.
def walk(base_url, header_file):
    name, value = open(header_file).read().strip().split(": ", 1)
    connection = http.client.HTTPConnection(urlsplit(base_url).netloc, timeout=60)
    path = "/api/v1/files?limit=100"
    cursor = ""
    while cursor is not None:
        start = time.perf_counter()
        connection.request("GET", path + cursor, headers={name: value})
        response = connection.getresponse()
        response.read()
        print(round((time.perf_counter() - start) * 1000, 3))
        if response.status != 200:
            sys.exit(f"The list returned HTTP {response.status}.")
        cursor = response.getheader("X-Next-Cursor")
        cursor = f"&cursor={cursor}" if cursor else None


CONTAINERS = {"api": "API", "postgresql": "PostgreSQL", "clamav": "ClamAV"}


# Metric, name, unit. In the metrics, {n} is a number of waiting files.
def report_rows(waiting):
    yield "size.database", "Size of the database", "MiB"
    yield "size.files", "Disk space of the stored files", "MiB"
    yield "restart", "Start of the API until ready", "s"
    yield "maintenance.seconds", "Maintenance, report mode, time", "s"
    for container in ("api", "postgresql"):
        yield f"maintenance.cpu.{container}", f"Maintenance, CPU time, {CONTAINERS[container]}", "s"
        yield f"maintenance.peak.{container}", f"Maintenance, peak memory, {CONTAINERS[container]}", "MiB"
    for container in ("api", "postgresql"):
        yield f"idle.cpu.{container}", f"Idle, CPU, {CONTAINERS[container]}", "% of a core"
        yield f"idle.memory.{container}", f"Idle, memory, {CONTAINERS[container]}", "MiB"
    yield "idle.next_due", "Idle, search for due work, query", "ms"
    for kind, name in ("cold", "nothing cached"), ("warm", "cached"):
        yield f"sampler.{kind}.backlog", f"Sampler, backlog, query, {name}", "ms"
        yield f"sampler.{kind}.status", f"Sampler, files by status, query, {name}", "ms"
        yield f"sampler.{kind}.bytes", f"Sampler, stored bytes, query, {name}", "ms"
    yield "sampler.peak.api", "Sampler, peak memory, API", "MiB"
    yield "list.first", "File list, one of the first 50 pages of 100", "ms"
    yield "list.deep", "File list, one of the last 50 pages of 100", "ms"
    yield "walk.peak.api", "File list, all pages, peak memory, API", "MiB"
    yield "list.full", "File list without paging, half of all files", "ms"
    yield "full.peak.api", "File list without paging, peak memory, API", "MiB"
    yield "usage", "Quota usage of the largest owner", "ms"
    for owner, name in ("other", "small owner"), ("main", "largest owner"):
        yield f"upload.{owner}.single", f"Upload, {name}", "ms"
        yield f"upload.{owner}.parallel", f"Upload, 4 at once, {name}", "ms"
    yield "upload.peak.api", "Uploads, peak memory, API", "MiB"
    yield "cap.first", "Total limit on: first upload after the start", "ms"
    yield "cap.upload.single", "Total limit on: upload", "ms"
    yield "cap.upload.parallel", "Total limit on: upload, 4 at once", "ms"
    yield "cap.sum", "Total limit on: sum of all files, query", "ms"
    yield "cap.peak.api", "Total limit on: peak memory, API", "MiB"
    for n in waiting:
        name = f"{int(n):,} waiting"
        yield f"backlog.{n}.upload.single", f"{name}: upload", "ms"
        yield f"backlog.{n}.upload.parallel", f"{name}: upload, 4 at once", "ms"
        if n != "0":
            yield f"backlog.{n}.close", f"{name}: upload, 4 at once, close to the limit", "ms"
            yield f"backlog.{n}.rejected", f"{name}: rejected upload", "ms"
        yield f"backlog.{n}.early_check", f"{name}: check before the body, query", "ms"
        yield f"backlog.{n}.shared_check", f"{name}: check at the commit, query", "ms"
        yield f"scan.{n}.claim", f"{name}: claim of the next file, query", "ms"
        if n != "0":
            yield f"scan.{n}.throughput", f"{name}: scans", "files/s"
            yield f"scan.{n}.cpu.api", f"{name}: CPU per scan, API", "ms"
            yield f"scan.{n}.cpu.postgresql", f"{name}: CPU per scan, PostgreSQL", "ms"
        yield f"scan.{n}.peak.api", f"{name}: scans, peak memory, API", "MiB"


def number(value):
    return f"{value:,.0f}" if value >= 100 else f"{value:.3g}"


# A round counts with its median, and the table shows the median of the rounds with their range.
def report(path, small, large):
    values = defaultdict(lambda: defaultdict(list))
    with open(path, newline="") as file:
        for side, round_number, metric, value in csv.reader(file, delimiter="\t"):
            values[side, metric][round_number].append(float(value))
    waiting = sorted({m.split(".")[1] for _, m in values if m.startswith("backlog.")}, key=int)

    def describe(side, metric):
        rounds = [median(round_values) for round_values in values[side, metric].values()]
        text = number(median(rounds))
        if len(rounds) > 1:
            text += f" ({number(min(rounds))} to {number(max(rounds))})"
        return median(rounds), text

    print(f"| Value | Unit | {int(small):,} records | {int(large):,} records | Factor |")
    print("|---|---|---|---|---|")
    for metric, name, unit in report_rows(waiting):
        if ("small", metric) not in values or ("large", metric) not in values:
            continue
        (small_value, small_text), (large_value, large_text) = describe("small", metric), describe("large", metric)
        factor = f"{large_value / small_value:.1f}" if small_value else "-"
        print(f"| {name} | {unit} | {small_text} | {large_text} | {factor} |")


def main():
    command, *arguments = sys.argv[1:]
    if command == "walk":
        walk(*arguments)
        return
    if command == "report":
        report(*arguments)
        return
    if command == "owners":
        rows = write_owners()
    else:
        count, first, end, owner = arguments
        files = create_files(int(count), int(first), float(end), owner)
        if command == "files":
            write_tar(files)
            return
        rows = {"records": record_rows, "attempts": attempt_rows, "events": event_rows}[command](files)
    csv.writer(sys.stdout, lineterminator="\n").writerows(rows)


if __name__ == "__main__":
    main()
