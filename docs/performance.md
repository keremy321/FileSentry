# Performance and Resource Budgets

FileSentry should stay lightweight. This document says what the default deployment needs, how much a
change may add, and how that is measured. v1.1.0 is the reference.

- [Results](#results)
- [Budgets](#budgets)
- [How it is measured](#how-it-is-measured)
- [How to run it](#how-to-run-it)
- [Backlog of 1,000 files](#backlog-of-1000-files)
- [Low-resource profile](#low-resource-profile)
- [Limits of the method](#limits-of-the-method)

## Results

Measured on 2026-12-25 with a full run of `scripts/benchmark.sh`:

- Machine: a shared virtual server with an AMD EPYC processor, 6 cores, 12 GiB of memory, no swap, Linux
  6.8.0-155, Docker 29.10.2 (rootless). The load average was about 5 when the runs started, so the machine was
  not idle.
- Baseline: v1.1.0, `ghcr.io/keremy321/filesentry-api@sha256:92f6b7c112674ff324bf86f123b8f84b51efffdb56d41555516788c6c62d9ea6`,
  with the Compose files of its tag.
- Candidate: commit `ecdb80d`, which is `main` at `541e49d` (with #94) plus the benchmark, built locally.
- Both sides: `postgres:17.12@sha256:2c8b5bd9fc09bfde001dd6a6f7cd19294a20be098d555b64c945a1de8a233a49` and
  `clamav/clamav:1.4.7_base@sha256:6a9f4d117ac4a9714276effa0ef72e9569c70960c3c97a290d891832f02685c7`, with
  signature version 28221 of 2026-12-24.

What v1.1.0 needs:

| v1.1.0 | API | ClamAV | PostgreSQL | All containers |
|---|---|---|---|---|
| Memory, idle (MiB) | 77.8 | 946 | 24.0 | 1049 |
| Memory, small files (MiB) | 136 | 946 | 38.4 | 1120 |
| Memory, large files (MiB) | 136 | 956 | 39.1 | 1131 |
| Peak memory, signature reload (MiB) | 140 | 1899 | 40.2 | 2073 |
| CPU, idle (% of one core) | 7.78 | 0.41 | 2.98 | 11.3 |
| CPU per file of 100 KB (ms) | 98.3 | 25.4 | 35.5 | 160 |
| CPU per file of 8 MiB (ms) | 360 | 976 | 83.0 | 1416 |

The column for all containers is measured at the same moment, so it is not exactly the sum.

Compared with `main`:

| Value | Unit | v1.1.0 (lowest to highest round) | `main` with #94 | Change |
|---|---|---|---|---|
| Download size, application | MB | 3.36 (3.36 to 3.36) | 3.36 | +0.0 MB |
| Download size, complete API image | MB | 108 (108 to 108) | 102 | -6.3 MB |
| Memory, idle, API | MiB | 77.8 (75.7 to 80.4) | 79.0 | +2.1 MiB |
| Memory, idle, all containers | MiB | 1049 (1046 to 1051) | 1050 | +0.2% |
| Memory, small files, API | MiB | 136 (131 to 141) | 132 | -1.2 MiB |
| Memory, small files, all containers | MiB | 1120 (1116 to 1128) | 1116 | -0.2% |
| Memory, large files, API | MiB | 136 (129 to 139) | 132 | -0.7 MiB |
| Memory, large files, all containers | MiB | 1131 (1124 to 1136) | 1127 | -0.1% |
| Peak memory, signature reload, all containers | MiB | 2073 (2072 to 2075) | 2071 | -0.1% |
| CPU, idle, all containers | % of a core | 11.3 (10.2 to 12.0) | 10.7 | -3.1% |
| CPU per small file, all containers | ms | 160 (137 to 179) | 141 | +0.9% |
| CPU per large file, all containers | ms | 1416 (1386 to 1612) | 1487 | +2.0% |
| Start of all containers | s | 35.9 (33.2 to 36.9) | 37.7 | +4.1% |
| Restart of the API until ready | s | 4.20 (3.80 to 5.21) | 4.19 | -0.1% |
| Signature reload | s | 26.5 (25.8 to 27.2) | 28.4 | +7.0% |
| Upload, one small file, median | ms | 52.6 (44.7 to 63.5) | 52.0 | +6.2% |
| Upload, one small file, p95 | ms | 209 (127 to 266) | 144 | +47.9% |
| Upload until Clean, one small file, median | ms | 742 (644 to 808) | 628 | -12.0% |
| Upload until Clean, one small file, p95 | ms | 1214 (1080 to 1316) | 1140 | -4.1% |
| Upload, 4 at once, small files, median | ms | 69.1 (58.7 to 84.3) | 69.0 | +12.0% |
| Upload, 4 at once, small files, p95 | ms | 225 (161 to 286) | 220 | +9.4% |
| Upload, 4 at once, large files, median | ms | 235 (180 to 275) | 185 | -19.0% |
| Upload, 4 at once, large files, p95 | ms | 349 (269 to 391) | 237 | +5.6% |
| Scan, small files, median | ms | 46.4 (44.0 to 49.2) | 43.0 | -3.8% |
| Scan, small files, p95 | ms | 103 (76.1 to 140) | 77.9 | -6.6% |
| Scan, large files, median | ms | 972 (961 to 1089) | 984 | -0.0% |
| Scan, large files, p95 | ms | 1212 (1196 to 1251) | 1264 | -0.7% |
| Throughput, small files | files/s | 9.05 (7.65 to 10.5) | 10.1 | -0.2% |
| Throughput, large files | files/s | 0.91 (0.79 to 0.92) | 0.87 | -1.3% |
| Throughput, backlog | files/s | 9.84 (9.84 to 9.84) | 9.90 | +0.6% |

The change is not the difference of the two columns; see [how it is measured](#how-it-is-measured). `main` stays
within all budgets. Memory and CPU time differ by at most about 3%. Durations vary more, in both directions. The
complete image is smaller because the local build reused an older layer with Ubuntu updates.

ClamAV needs about 90% of the memory, and almost twice as much while it loads new signatures. The API and
PostgreSQL of v1.1.0 use about 11% of one core while nothing happens. One reason is the worker, which runs about five
queries every second. Since #87 it runs two every 10 seconds, see below.

The download sizes in the tables are computed in the same way on every machine and are about 4% below the real
download. The real downloads are 112 MB for the API, 41 MB for ClamAV, and 177 MB for PostgreSQL, plus the
signatures.

### Since the worker is woken by uploads

Issue #87 changed [when the worker looks for work](architecture.md#when-the-worker-looks-for-work). Measured on 2026-12-25
with full runs against v1.1.0, each on a GitHub machine with another processor:
[three with 800 small files](https://github.com/keremy321/FileSentry/actions/runs/51744577689), as the benchmark uses
now, and [four with 200](https://github.com/keremy321/FileSentry/actions/runs/51740722048), as it used before.

| Value | Change with 800 files, 3 runs | Change with 200 files, 4 runs | Budget |
|---|---|---|---|
| CPU, idle, all containers | -34.1 to -32.5% | -34.2 to -32.3% | -20%, new |
| CPU per small file, API | -10.0 to -7.9% | -9.5 to -6.5% | +10% |
| CPU per small file, all containers | -8.0 to -6.2% | -5.8 to -4.2% | +10% |
| Upload until Clean, one small file, median | -96.2 to -95.7% | -96.1 to -95.0%, from about 520 to 25 ms | +20% |
| Throughput, small files | +6.1 to +9.4% | -3.2 to +1.7% | -15% |
| Memory, large files, API | -2.7 to +0.5 MiB | +12.6 to +16.6 MiB, **over the budget** | +10 MiB |
| Upload, 4 at once, small files, median | +5.6 to +13.1% | +28.3 to +40.4%, **over the budget** | +25% |
| Upload, 4 at once, large files, median | +3.7 to +15.7% | +0.2 to +47.5%, **over the budget in one run** | +30% |

All budgets are met with 800 files. No budget was raised. The number of files was changed for this reason:

- **200 files did not compare the same thing.** The worker of v1.1.0 sleeps for up to one second before it sees the first
  file, and 200 uploads take only half a second. So most of its uploads ran alone, while the uploads of the new version
  share the machine with the scans. With 800 files, both versions scan during most of the uploads.
- **The effect on a short burst is real.** The first uploads after a pause, sent at the same time, take 3 to 4 ms longer than in
  v1.1.0. In return, their results come about half a second earlier.
- **The memory of the API** most likely depends on when the garbage collector of .NET runs. The process now allocates
  less, so it collects later. In a local test it had made 10 collections instead of 13 after 200 files and had 8 MiB more
  reserved, although its objects did not need more space. After more files the difference disappears.

Idle CPU time did not fall by half, as #87 had expected. In one local test the API used about as much CPU time as with
the worker switched off. So most of the rest is probably the .NET runtime and the health checks.

### Since the storage identity

Since #82 the API checks its [storage](architecture.md#storage-identity) before it accepts requests. Measured on 2026-12-25 with three full
runs each against v1.1.0 on GitHub machines, [before](https://github.com/keremy321/FileSentry/actions/runs/51799661946) and
[after](https://github.com/keremy321/FileSentry/actions/runs/51807716489) the correction of the start:

| Value | Before | After | Budget |
|---|---|---|---|
| Restart of the API until ready | +19.5 to +22.5%, **over the budget** | +4.0 to +7.3% | +20% |
| Upload, 4 at once, large files, median | +19.7 to +31.2%, **over the budget in one run** | +0.3 to +31.2%, median +28.3%, **over the budget in one run** | +30% |

- **Restart.** The check took its connection from Entity Framework, which first built its complete model. Everything else waited
  for this. Now the connection comes directly from the same pool, and the model is built after the start, as in v1.1.0. About
  half of the rest existed before the check. The other half is the check itself: a connection, the lock, and one query.
- **Large uploads.** Uploads themselves did not become slower. [With the worker switched off](https://github.com/keremy321/FileSentry/actions/runs/51802431728),
  the current version and v1.1.0 differ by 1 to 2% on a fast disk. The difference came with #87: scans now start at once and
  run during the uploads, most likely on the same processor cores. In v1.1.0 the worker still slept during most of the
  15 uploads, which take about 0.2 seconds. On the two measured machines with a slow disk the difference was small.
  The budget stays at +30%, as the owner confirmed on 2026-12-26. The median of the runs meets it, but a single run can reach +31%. Starting the scans
  later would hide this, but every result would come later too.

**The final comparison for v1.2.0**, three full runs of `17ec054`, met all budgets in every run. The restart needed -4.4 to +7.5%, median +5.9%, and the
4 large uploads at once +5.4 to +20.3%, median +5.6%. Three runs of `0ed3cf7` before that also met all budgets, with +6.6 to +7.3% and
+2.6 to +21.9%, median +19.4%. The [release notes](release-notes/v1.2.0.md#benchmark-against-v110) have all values.

**The published image of v1.2.0** also met all budgets in [three full runs](https://github.com/keremy321/FileSentry/actions/runs/51935522889). The restart needed
+5.7 to +7.5%, median +6.9%, and the 4 large uploads at once -0.8 to +29.2%, median +6.4%. The slowest scans of large files (95th
percentile) took 10 to 29% longer, which has no budget. The [release page](https://github.com/keremy321/FileSentry/releases/tag/v1.2.0) has all values.

### Since the check of the disk space for ClamAV

Since v1.2.4 the API measures the [disk space for ClamAV](architecture.md#disk-space-for-clamav) during every scan. Measured on 2026-12-29 on the
machine [above](#results), outside a container:

- One measurement takes about 3 microseconds.
- A scan needs about 1 millisecond more, mostly for the start of the thread that measures. With 20 measurements per second, this
  thread and the rest of the test process used about 5 milliseconds of CPU time per second of scan.

One short benchmark of `5e4d9c9` against v1.1.0 met all budgets. It had 4 rounds:

| Value | Change | Budget |
|---|---|---|
| CPU per file of 100 KB, API | +2.7% | +15% |
| CPU per file of 8 MiB, API | -9.9% | +25% |
| Throughput, small files | +2.0% | -20% |
| Throughput, large files | +7.6% | -15% |
| Memory with small files, API | +5.0 MiB | +10 MiB |
| Memory with large files, API | +6.4 MiB | +10 MiB |
| Memory with large files, PostgreSQL | +4.8 MiB, **close to the budget** | +5 MiB |

The check does not use the database, so it is not the reason for the last value. The changes are against v1.1.0 and include everything since then.

## Budgets

A budget is the largest allowed change against v1.1.0, measured on the same machine in the same run.
It applies to the default deployment. A value near its budget is measured in at
least three full runs, and the median of all of them counts, also of those over the budget. A change that breaks a
budget needs a fix or a new number that the owner approves, with the reason written down here. A budget never justifies weaker security: the
signatures, the scan limits, all flushes, and all hash checks stay.

**Checked on every pull request**, by `scripts/check-default-deployment.sh` in the job
`Build and test`. These checks measure no time.

| Value | Budget | Reason |
|---|---|---|
| Services | Exactly API, PostgreSQL, ClamAV, and the one-time migration | Every further service costs memory and maintenance. An optional service belongs in its own Compose file or behind a Compose profile |
| Telemetry | No endpoint is set by default | Without a decision of the operator, nothing is sent, and no exporter costs anything |
| Download size of the application | At most 3 MB more | This is what our own code and packages add. v1.1.0 has 3.4 MB. The packages planned for telemetry need about 0.7 MB |
| Download size of the complete API image | At most 10 MB more | See below |

The size of the complete image can change without a commit, because the Dockerfile installs the
Ubuntu updates of the day. Each update adds the new files to the old ones of the base image. So this
limit only catches large additions, such as a new system package. If it is reached:

1. Look at the size of each layer with `docker history <image>`.
2. If the layer with the updates has grown, update the digest of the base image in the Dockerfile. A
   newer base image already contains the updates.
3. If the base image itself has become larger, the owner approves a new limit.
4. Otherwise the change itself is too large.

**Checked by the benchmark:**

| Value | Full run | Short run | Equal versions, this machine | Equal versions, 6 runs on GitHub |
|---|---|---|---|---|
| Memory, idle, API | +10 MiB | +10 MiB | -0.0 MiB | -1.1 to +3.3 MiB |
| Memory, idle, all containers | +3% | +3% | -0.0% | -0.2 to +0.3% |
| Memory, small files, API | +10 MiB | +10 MiB | -0.8 MiB | -0.3 to +1.5 MiB |
| Memory, small files, all containers | +3% | +3% | -0.1% | -0.0 to +0.3% |
| Memory, large files, API | +10 MiB | +10 MiB | +0.3 MiB | -1.7 to +1.1 MiB |
| Memory, large files, all containers | +3% | +3% | +0.0% | -0.1 to +0.1% |
| Peak memory, signature reload, all containers | +3% | +3% | +0.1% | -0.0 to +0.5% |
| Memory, idle, PostgreSQL | +5 MiB | +5 MiB | -0.0 MiB | -0.2 to +0.4 MiB |
| Memory, small files, PostgreSQL | +5 MiB | +5 MiB | +0.2 MiB | -0.2 to +1.2 MiB |
| Memory, large files, PostgreSQL | +5 MiB | +5 MiB | +0.0 MiB | -0.1 to +1.2 MiB |
| CPU, idle, all containers | -20% | -15% | -2.4% | -1.2 to +3.1% |
| CPU per small file, all containers | +10% | +15% | +1.3% | -0.7 to +2.6% |
| CPU per small file, API | +10% | +15% | +2.0% | +0.1 to +1.8% |
| CPU per large file, API | +20% | +25% | +10.1% | -2.9 to +3.7% |
| CPU per large file, all containers | +10% | +15% | +2.4% | -1.5 to +3.6% |
| Restart of the API until ready | +20% | +25% | +8.4% | -1.3 to +1.2% |
| Upload until Clean, one small file, median | +20% | only reported | -12.2% | -6.5 to +9.0% |
| Upload until Clean, one small file, p95 | +20% | only reported | +2.7% | -2.2 to +4.0% |
| Upload, 4 at once, small files, median | +25% | only reported | -1.4% | -3.9 to +17.5% |
| Upload, 4 at once, large files, median | +30% | only reported | +9.6% | -6.8 to +0.9% |
| Scan, small files, median | +15% | only reported | -0.3% | -1.8 to +1.0% |
| Scan, large files, median | +10% | only reported | -1.7% | -2.9 to +3.8% |
| Throughput, small files | -15% | -20% | +0.4% | -2.7 to +3.5% |
| Throughput, large files | -10% | -15% | -0.9% | -0.9 to +1.7% |

The last two columns show the changes that were measured between two copies of v1.1.0, with 200 small files. They are the
noise of the method: one full run on the machine above, and 3 full and 3 short runs on GitHub machines with 4 cores. All 7 runs
stayed within all budgets of their kind. The benchmark uses the lower budget for the idle CPU time only for a newer
version against v1.1.0. If both sides have the same worker, the budget is +10%, and +15% in a short run.

With 800 files, as the benchmark uses now, two copies were compared twice, in
[this run](https://github.com/keremy321/FileSentry/actions/runs/51746992129). Both comparisons are within the budgets of
this document. Their jobs are marked as failed, because the script still used the budget of -20% for the idle CPU time.

`--fault` makes the API larger and slower, to show that budgets can break. It ran only on GitHub machines. The
full run with 200 files broke the budgets for both sizes, the memory of the API and of all containers, all CPU times, the
restart, and for small files the upload with 4 at once, the scan, and the throughput. The run with 800
files broke 19 budgets, also the one for the upload of large files with 4 at once. The budgets for the memory of PostgreSQL, for the
time until `Clean`, and for the scan and throughput of large files did not break in any run, so no run has shown yet
that they can fail.

The reports of the GitHub machines are attached to
[this workflow run](https://github.com/keremy321/FileSentry/actions/runs/51691852912) until March 2027. Some
budgets were added or made stricter after the runs, so the attached reports show other limits. All results were
checked again with the budgets of this document.

The reasons:

- **Memory** hardly varies, so its budgets are strict. ClamAV needs about 90% of it and does not
  change with our code. That is why the API and PostgreSQL have their own budgets: 10 MiB would not be
  visible in the sum.
- **The peak during a signature reload** decides how much memory a server needs. ClamAV keeps the old
  signatures until the new ones are loaded.
- **CPU time per file** is the best measure of the work for a file. It depends much less on other load on
  the machine than a duration does. The proposal was "not higher", but equal versions already differ by a
  few percent, and 10% leaves room for that. ClamAV needs most of the time for a large file, so the API
  has its own budget here too. It is wider for large files, because equal versions differed by up to 10%.
- **Durations** vary most, because they depend on the disk and on everything else on the machine. The
  proposal was 10% for latency and 5% for throughput. This machine cannot confirm such small
  differences, so the wider budgets only find a clear regression. More CPU work can show up in the CPU
  time per file, but added waiting time does not. See [what a passing run does not show](#limits-of-the-method).
- **Idle CPU time** must stay clearly below v1.1.0. #87 lowered it by 32% to 34% in full runs and by 27% in short
  runs, which measure earlier after the start. The budgets leave room for the noise.
- The **short run** checks sizes, memory, CPU time, the restart, and the throughput. It has fewer files, so
  it only reports the latencies.

These values are reported without a budget:

- the start of all containers: it moves in steps of 5 seconds, the interval of the ClamAV health check;
- the upload of one small file (median): it takes a few milliseconds on a fast disk, and equal versions differed
  by -22% to +15%;
- the slowest uploads and scans (p95): a few slow writes to the disk change them by up to 35% between equal
  versions, and by 48% in the comparison with `main`;
- the duration of a signature reload: only ClamAV does this work, and our code does not change it;
- the backlog: it takes minutes, so it is measured only once per version. Equal versions differed by 31%
  in one run;
- the other values of single containers: their budget is the sum.

### With metrics on

Exporting [metrics](metrics.md) is optional. With it, the API may use at most 30 MiB more memory and 5% more CPU time per file
than with metrics off. This also holds for a collector that does not answer. The exporter must not make uploads or scans
noticeably slower.

Measured on 2026-12-25 with full runs on GitHub machines, the same version with metrics off and on, before the metrics of FileSentry
itself existed:

| Value | OpenTelemetry Collector 0.167.0, 5 runs | Collector that never answers, 2 runs |
|---|---|---|
| Memory of the API, idle | -1.0 to +3.4 MiB | +2.9 to +3.7 MiB |
| Memory of the API, under load | +3.5 to +11.8 MiB | +4.0 to +8.8 MiB |
| CPU per file, API | -1.7 to +4.2% | -1.4 to +0.7% |
| Throughput, small files | -19.6 to +8.2%, median +1.5% | +0.7 to +1.6% |
| Throughput, large files | -0.9 to +1.0% | -1.0 to -0.2% |
| Restart of the API until ready | +7 to +15%, about 0.1 seconds | about 2 seconds more |

One run had a much lower throughput for small files. The four others did not repeat it. If the collector does not
answer, stopping the API waits 2 seconds for the last export. The memory of the collector is not included. The report of
`scripts/benchmark.sh` applies the budgets of the default deployment, so it can mark the API memory or the restart as broken
here.

## How it is measured

`scripts/benchmark.sh` starts two complete deployments in disposable Compose projects, the baseline and
the candidate, each with its own Compose files, database, and volumes. Both run all the time, and the
measurements alternate between them. So a slow phase of the machine hits both.

One full run has 4 rounds. Each round does this for both sides:

1. Remove the containers and start them again on the same volumes: the start time.
2. Restart the API: the restart time. After that, both APIs are equally old.
3. Wait 20 seconds, then measure 60 seconds without any request: idle memory and CPU time.
4. Upload 30 files of 100 KB, one every 1.4 seconds: the time from the upload to `Clean`. The worker of
   v1.1.0 looks for work once per second, and with this interval the uploads spread evenly over that second. The
   current worker starts at once.
5. Upload 800 files of 100 KB, 4 at once, and wait for all scans. Then the same with 15 files of 8 MiB.
   Uploads are faster than scans, so most files wait in the backlog.
6. In the first two rounds, reload the signatures.

At the end, each side scans one backlog of 1,000 files of 100 KB.

- **The order changes in every round.** The side that is measured second has a small disadvantage. The
  number of rounds is even, so the median cancels this.
- **The result is the median of the changes within the rounds.** The time until `Clean` and all p95 values
  use the files of all rounds together, because one round has too few files for them.
- **Memory and CPU time come from the cgroup files of the containers** and are read on the host, so reading
  them does not change them. Memory is what the system cannot take back: `anon`, `shmem`, `kernel`, and swap,
  without `slab_reclaimable`. The file cache is not included. Loaded memory is the median during the load.
  Every 0.2 seconds there is a sample.
- **The peak during a reload is the highest sample** of the sum of all containers. `memory.peak` is not used: it
  includes the file cache and cannot be reset on current kernels.
- **The files have random content** and a PNG header. They are new in every round, because ClamAV before
  v1.2.2 remembered files it had seen. Both sides get the same files.
- **The signatures are downloaded once and copied,** so both sides use the same version. The run fails if one side
  changes it in the middle.
- **The run also fails** if a scan fails or is repeated, if a container stops, or if one runs out of memory.

The configuration is the default, with these exceptions:

| Setting | Value | Reason |
|---|---|---|
| `UploadRateLimit__PermitLimit` | 1000 instead of 10 | The load needs more than 10 uploads per minute. The limit is only a number in memory |
| `FILESENTRY_IMAGE` | The image to test | With `docker-compose.published.yml`, as documented |
| `FILESENTRY_API_PORT` | 0 | Docker picks a free port |

A new user in each round keeps the load within the default storage quota.

## How to run it

It needs Docker on the same machine with cgroup v2, about 4 GB of free memory, 5 GB of free disk space, and the
Git tag `v1.1.0`. Nothing else should run on the machine.

```bash
# The last commit against v1.1.0. About 30 minutes on the machine above.
scripts/benchmark.sh

# An image, for example a release candidate.
scripts/benchmark.sh --candidate ghcr.io/keremy321/filesentry-api@<digest>

# The method itself: equal versions must stay within the budgets.
scripts/benchmark.sh --candidate v1.1.0

# A slower and larger candidate. This must fail.
scripts/benchmark.sh --fault

# The effect of a setting: the same version with and without one more Compose file.
scripts/benchmark.sh --baseline local --candidate-override profile.yml
```

`--short` takes about two thirds of the time. `--output <directory>` also saves the report and every single value. The workflow
`benchmark.yml` runs the short version every week and on demand. It blocks nothing; a failure creates work. The
report marks broken budgets, and the script then ends with an error.

The budgets are for the default deployment. With `--candidate-override`, read the numbers of the report and compare
them with the budget of that setup.

## Backlog of 1,000 files

Issue #85 limits the number of files that wait for a scan to 1,000. The worker scans one file after the
other, so the limit decides how long the last file waits. In the two full runs on the machine above:

| Backlog | Throughput | Time until the last file is scanned | Space for the files |
|---|---|---|---|
| 1,000 files of 100 KB | 6.7 to 9.9 files/s, measured with 1,000 files in 4 loads | 1.7 to 2.5 minutes | 0.1 GB |
| 1,000 files of 8 MiB | 0.79 to 0.96 files/s, measured with 15 files in 16 loads | 17 to 21 minutes | 7.8 GiB |
| 1,000 files of 10 MiB, the largest size | 0.63 to 0.77 files/s, calculated from the row above | 22 to 26 minutes | 9.8 GiB |

- The GitHub machines were about three times as fast for large files.
- With 1,000 waiting files, the throughput was 15% to 25% lower than with 200 on the GitHub machines. On the machine
  above the results were mixed. The cause is not known. The row for small files was measured with 1,000 files, so
  it includes this. The rows for large files are extrapolated from 15 files, so the real times may be longer.
- The API does not need more memory for 1,000 waiting files than for 200.
- The space is needed in quarantine, and the same bytes later in clean storage. While a file moves, it exists twice, but
  only one file moves at a time.
- With the default quota of 1 GiB per owner, 1,000 large files need at least 8 owners.

**Conclusion:** 1,000 files are a reasonable default. A burst of 1,000 small files is done after a few minutes, so a much
smaller limit would reject normal use. In the worst case the last file waits about 25 minutes. A larger limit would
make that longer without a benefit, because the worker does not become faster. The limit does not protect the
disk: 1,000 large files need up to 10 GiB, so the free-space minimum and the optional total cap stay necessary. On a
server with half the speed, the times double.

Issue #84 confirmed the number with 1 million records. Even 10,000 waiting files add only about 10 ms to an upload and 20 ms to
a scan, so the time and the space decide, not the database. The
[deployment guide](deployment.md#large-installations) has the numbers.

## Low-resource profile

Issue #89 asked whether the complete stack can stay below 2 GiB without weaker protection. It can, with the optional file
`deploy/docker-compose.low-resource.yml`. The [deployment guide](deployment.md#servers-with-less-memory) describes what
becomes worse.

**The peak of the default deployment is not only the reload.** Before new signatures are used, `freshclam` loads them
into its own memory to test them, while ClamAV still has the old ones. With the profile, ClamAV stops first, and the
new ClamAV is tested before the API can reach it. `scripts/test-low-resource.sh` measures real updates with uploads
during the whole time, among them documents that become 100 MB when ClamAV unpacks them:

| | Default, 3 rounds | Profile, 2 rounds |
|---|---|---|
| Highest memory of all containers, reload by hand (MiB) | 2,058 to 2,093 | 1,121 and 1,163 |
| Highest memory of all containers, daily update (MiB) | 2,080 to 2,101 | 1,146 and 1,163 |
| Highest memory of all containers, complete update (MiB) | 2,086 to 2,100 | 1,155 and 1,167 |
| Highest memory of ClamAV alone (MiB) | not recorded | 964 to 971 |
| The same with the file cache (MiB) | not recorded | 1,007 to 1,209 |
| Longest time without an answer of ClamAV, update | not recorded | 7.7 to 9.4 s |
| Longest time without an answer of ClamAV, reload by hand | not recorded | 16.5 and 17.8 s |
| Time from the start until the signatures are in use | 11 to 21 s | 12 to 18 s |
| Longest time from an upload to its result | 21 s | 44 s |

These are GitHub machines: [the default](https://github.com/keremy321/FileSentry/actions/runs/51754209487) and
[the profile](https://github.com/keremy321/FileSentry/actions/runs/52725000014). Memory is measured as [in the
benchmark](#how-it-is-measured), so the file cache is not included, except in the row that says so. All files were
scanned at the first attempt.

The values of the default are from before v1.2.2, and the ones of the profile have the rules of v1.2.4. Since v1.2.2 the
documents in this test need about twice as long to scan, so the longest time to a result can also be higher with the
default. The memory of ClamAV did not change with v1.2.3: 950 MiB after the start and at most 981 MiB during the scans
of a comparison, with the settings of v1.2.2 and of v1.2.3.

- "Daily update" downloads and loads the daily file. "Complete update" does it with all files. A reload by hand is
  `clamdscan --reload`.
- A file can wait longer than ClamAV is away, because the API asks a ClamAV that does not answer only every 15 seconds
  after a while.
- The test fails if ClamAV needs more than 1,050 MiB, if it does not answer for more than 60 seconds, or if the stack
  reaches 2 GiB. ClamAV needs more memory when the number of signatures grows.
- Real daily updates often download only the changes. The test uses the complete daily file, because the ClamAV
  servers allow only few downloads. ClamAV loads the same signatures in both cases. The memory that `freshclam` needs
  to apply the changes was not measured.
- Until v1.2.4 the profile still tested new signatures with `freshclam`, and the stack needed up to 1,792 MiB.

Each memory setting alone, one full run of the benchmark
[on GitHub machines](https://github.com/keremy321/FileSentry/actions/runs/51749281700), the same version on both sides:

| Setting | Effect | Decision |
|---|---|---|
| ClamAV `ConcurrentDatabaseReload no` | Peak of all containers during a reload from 2,045 to 1,107 MiB. A reload without load takes 29 instead of 11 seconds. Nothing else changes | Used |
| ClamAV `MaxThreads 3` instead of 10 | None. The API scans one file at a time | Left out |
| .NET workstation garbage collector (`DOTNET_gcServer=0`) | The API needs **more** memory under load: 183 instead of 116 MiB. The same with `DOTNET_GCConserveMemory=5` | Left out |
| PostgreSQL with 32 MB `shared_buffers`, 60 connections, 2 MB `work_mem` | 5 to 7 MiB less, below 1% of the stack | Left out. Fewer connections could also reject requests |
| Memory limits | Not needed for the goal. ClamAV grows with every signature update, so a limit becomes too low one day | Left out |

All four settings together had a peak of 1,112 MiB during a reload, so the others add nothing to the first one. An
update does not use this setting any more. It only matters for a reload by hand.

The profile also sets ClamAV `IdleTimeout 5` instead of 30, for a reload by hand too. ClamAV first waits until its unused
threads have ended. [Without this setting](https://github.com/keremy321/FileSentry/actions/runs/52167701076), it did not
answer for 41 seconds.

**When something goes wrong,** no file is released. The same script checks this:

- ClamAV is stopped for lack of memory: files wait. After ClamAV is started again, they are scanned, and an infected file
  is still found.
- ClamAV cannot load signatures after a reload by hand: it then has none, and answers every scan with an error. The
  health check of the profile notices this within about 10 seconds and ends the container, and Docker starts it again.
  ClamAV does not start with broken signatures, so files wait. After the repair they are scanned.

`SignatureUpdateTests` checks updates that go wrong: ClamAV then continues with the old signatures.

A smaller base image for the API would save download size, but no memory. It has no shell, and the backup and
restore commands need one. So this is only an idea for later.

`benchmark.yml` runs the script every week, together with the clean installation and the restore with this profile.

## Limits of the method

**A run within all budgets does not prove that nothing became slower.** It only makes changes unlikely that are
clearly larger than the budgets. Noise can hide a change somewhat above a budget, and the short run does not check
latencies at all. For example, these changes pass a full run:

- up to 20% more time from the upload to `Clean` than in v1.1.0. The current worker is about 20 times as fast there, so
  even a worker that waits for half a second again would pass. `ScannerWakeUpTests` checks that it does not wait;
- up to 20% more CPU time in the API for each large file, or 10% for each small file;
- more CPU time in PostgreSQL, as long as the sum of all containers stays within its budget;
- a few MiB in a single container, or slower p95 values of uploads and scans, which have no budget.

So read the whole report, also the rows without a budget, and compare several runs before drawing a conclusion from
a small difference.

- The numbers are only valid for comparisons on one machine. Never compare two reports from different machines.
- Loading an update is measured with `clamdscan --reload`. In the default deployment, a real update also tests the new
  signatures in a separate process before that, which needs memory too. `scripts/test-low-resource.sh --default`
  [measures this](#low-resource-profile).
- Random files are the simplest case for ClamAV. Large documents and archives with much content need more time.
- There are only a few thousand files, and the database is almost empty. `scripts/benchmark-large.sh` measures
  [large installations](deployment.md#large-installations).
- The hourly storage maintenance does not run during the measurements.
