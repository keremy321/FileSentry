# Monitoring and Alerts

This guide adds [Prometheus](https://prometheus.io/) to a FileSentry installation. It collects the
[metrics](metrics.md) of the API and shows an alert if something needs your attention.

This is optional. The default deployment does not start Prometheus and sends no metrics. Grafana is not needed.
Every other system that accepts OTLP works as well; see [Another monitoring system](#another-monitoring-system).

```text
API --metrics, once a minute--> Prometheus <--only reading-- small proxy <--127.0.0.1:9090-- you
```

## Start

**This needs Docker 28 or newer. Check it before you start:**

```bash
docker version --format '{{.Server.Version}}'
```

Docker 27 refuses to start this example. Docker 26 and older start it without a warning, but do not keep other programs on the host away
from Prometheus. Update Docker first. [Security](#security) explains the reason.

Follow the [deployment guide](deployment.md) first. All commands run in the repository directory, with its two variables
`COMPOSE_ENV_FILES` and `COMPOSE_FILE`. Append the file for monitoring to the second one, and start the stack again:

```bash
export COMPOSE_FILE=$COMPOSE_FILE:deploy/docker-compose.monitoring.yml
docker compose up --detach
docker compose ps
```

This starts the API again, and it starts two new containers, `prometheus` and `prometheus-proxy`. Use the same `COMPOSE_FILE` for every later command.
The file also sets all `FILESENTRY_OTLP_*` settings, so your own values have no effect while you use it.

`deploy/nginx/prometheus.conf` and the files in `deploy/prometheus` must be readable for all users of the host, because the two containers
do not run as root. Otherwise they stop with `permission denied` in `docker compose logs prometheus prometheus-proxy`.

If port 9090 is in use, set another one with `FILESENTRY_PROMETHEUS_PORT` in `deploy/.env`.

After two minutes, this command must show three values. If it shows nothing, see [FileSentryNoMetrics](#filesentrynometrics):

```bash
docker compose exec prometheus promtool query instant http://localhost:9090 filesentry_sample_age_seconds
```

The command that finds the [address for `FILESENTRY_TRUSTED_PROXIES`](deployment.md#client-ip-addresses-behind-the-proxy) now also
prints `invalid IP` or an empty line for the new network, which has no gateway. Ignore that. The address of the proxy does not change.

To go back, run `docker compose rm --stop --force prometheus prometheus-proxy`, remove the file from `COMPOSE_FILE`, and run
`docker compose up --detach`. The volume `prometheus-data` keeps the collected values until you delete it. Two empty networks also stay. To remove
them, run `docker network rm <project>_monitoring <project>_prometheus-ui`; `<project>` is `filesentry` if you did not change it.

## Look at alerts and values

Open `http://127.0.0.1:9090` on the host. From another computer, use an SSH tunnel:

```bash
ssh -L 9090:127.0.0.1:9090 <your-host>
```

- **Alerts** shows all rules. *Firing* needs your attention. *Pending* means that the problem exists, but not yet for long enough.
- **Query** shows values. Enter a query, and choose *Graph* to see it over time.

Prometheus uses other names than [docs/metrics.md](metrics.md): dots become underscores, `s` adds `_seconds`, `By` adds
`_bytes`, and counters end with `_total`. Useful queries:

| Question | Query |
|---|---|
| How many files wait? | `filesentry_backlog_files` |
| Uploads per minute, by outcome | `sum by (filesentry_upload_outcome) (rate(filesentry_uploads_total[10m])) * 60` |
| How long do 95% of the files wait for a result at most? | `histogram_quantile(0.95, sum by (le) (rate(filesentry_scan_time_to_result_seconds_bucket[1h])))` |
| Free space in GiB | `filesentry_storage_free_bytes / 2^30` |
| Files in each state | `filesentry_files` |
| Findings of the last maintenance run | `filesentry_maintenance_findings > 0` |
| Age of the signatures in days | `filesentry_signatures_age_seconds / 86400` |
| Memory of the API in MiB | `dotnet_process_memory_working_set_bytes / 2^20` |

- After a value has disappeared, Prometheus shows the last one for another 5 minutes.
- `rate` and `increase` do not see the very first event of a counter, because a counter does not exist before it.
- A restart of the API sets all counters back. Prometheus notices this only if the first value after the restart is lower than the last one
  before it. Otherwise it misses these events, and an alert that counts events comes later. It still comes if the problem continues.

**Prometheus sends no messages.** You have to look at the page, or add
[Alertmanager](https://prometheus.io/docs/alerting/latest/alertmanager/), which can send mails and chat messages. It is
not part of this example. Prometheus reaches only the network `monitoring`, so Alertmanager must be in it too, and in a second
network from which it can send.

Nobody warns you if the whole host is down, so check `https://<your-host>/api/v1/files` from outside
too. It must answer `401`.

## Security

- **Prometheus has no login, and its interface and its receiver for metrics share one port.** So it publishes no port. A small nginx,
  `prometheus-proxy`, publishes the interface on `127.0.0.1`. It has a list of the pages and requests that only read, and refuses everything
  else with `403`: sending metrics, reloading, stopping, and the administration. The list is in `deploy/nginx/prometheus.conf`.
- Every user and program on the host can read all metrics on `127.0.0.1:9090`. Never publish the port on another address. If others need
  access, put a proxy with a login and TLS in front, which sends the header `Host: localhost`. The small proxy refuses all other names, because a website could
  point its own name to `127.0.0.1` and then read the metrics in your browser.
- **Docker 28 or newer closes the direct way too.** Normally, programs on a Linux host can reach every container at its own address, also
  without a published port. The network `monitoring` uses the option `gateway_mode_ipv4: isolated`, so the host has no address in it. Docker 27
  refuses this option: the start stops with an error, and the API keeps running as before. **Docker 26 and older ignore it without a message.** Every
  program on the host that finds the address of the container can then send false metrics.
- Whoever may use Docker, or is root on the host, can still do everything. The API can send metrics, because this is its task.
- False metrics can hide a problem or cause a false alert. They can do nothing else: FileSentry never decides about a file from a metric.
- Prometheus and the proxy can reach neither PostgreSQL nor ClamAV. They share only an internal network with the API.
- Metrics contain no file names, users, or addresses, but they show how much FileSentry is used and when.
- The metrics are not encrypted between the two containers. They do not leave the host.

## What it costs

Measured on 2026-12-25 on a shared server with 6 cores. The API sent about 450 time series once a minute, while a client uploaded one
small file every 7 seconds. The values of the last 15 days were generated.

| | Prometheus | Proxy |
|---|---|---|
| Memory | 25 to 35 MiB on average, and up to 92 MiB in the first minutes after a start. With the file cache, at most 116 MiB. The Compose file allows 256 MiB | 2 MiB, and at most 5 MiB with the file cache. The Compose file allows 32 MiB |
| CPU | 2 to 3% of one core. Prometheus needs this even with an empty configuration. The alert rules take a few milliseconds per minute | Nothing measurable while nobody looks. 1% of one core while the page was loaded again every 5 seconds |
| Disk | 20 MB for 15 days, plus a few MB for the newest hours. Older values are deleted after 15 days or above 512 MB. The image needs about 360 MB (a download of 106 MB) | Only the image, about 30 MB (a download of 9 MB) |

The API needs a little more too. With metrics on, an idle API uses about 12% more CPU time than before, which is 0.2% of
one core. [Performance](performance.md#with-metrics-on) has the values under load.

`deploy/prometheus/prometheus.yml` sets how long values are kept. Keep at least 5 days, because one alert looks back 3 days.

## Alerts

*Critical* means that files are not accepted, scanned, or stored, that data may be damaged, or that no other alert works. Look at it at once. A
*warning* can wait until the next working day.

All alerts except the first one need metrics. If the API stops, they end after 5 minutes, although the problem may still exist.

### FileSentryNoMetrics

**Critical.** For 10 minutes, no metrics arrived. The API is down, or it cannot send them. Prometheus cannot see the difference.

1. `docker compose ps --all`. If `api` does not run or restarts again and again, `docker compose logs --tail 50 migrate api` shows
   the reason:
   - `does not belong to this installation`, `none of them was found`, or `could not be checked`: a storage volume is wrong, empty, or not
     readable. The API does not start then, and changed nothing. Follow [A volume is lost](backup-restore.md#a-volume-is-lost).
     Do not accept the storage before you looked for the right volume.
   - `because the database could not be used to check the storage`: look at `docker compose logs --tail 50 postgresql migrate`. The API
     starts by itself when the database works.
   - Otherwise an invalid setting is a common reason.
2. If it runs, `curl --fail http://127.0.0.1:8080/health/ready` shows whether it works.
3. If it works, look for `Metrics could not be sent to the collector` in its log. If it is there, look at
   `docker compose logs --tail 50 prometheus`. If the log does not say `Metrics export is on`, the API was started without
   the file for monitoring.

At the very first start, this alert can appear while ClamAV downloads its signatures.

### FileSentryWorkerStuck

**Critical.** A background worker hangs in one step. `scanner` means that no file is scanned, `maintenance` that nothing is checked or cleaned up.
Uploads and `/health/ready` can still work. [When a worker is stuck](metrics.md#when-a-worker-is-stuck) explains the times.

1. Look for the cause: errors of the disk with `sudo dmesg | tail -50`, and `docker compose logs --tail 50 api postgresql`.
2. `docker compose restart api`. No file is lost, and the scanner continues where it stopped.
3. If it happens again, the disk or the database has a problem that a restart does not solve.

### FileSentryClamAvUnavailable

**Critical.** ClamAV has not answered for 5 minutes. Files wait safely and are never released without a scan. They use up no attempt.

1. `docker compose ps clamav`. After a crash, for example because of too little memory, the container can keep running as `unhealthy`.
   **Docker does not restart it then.** Run `docker compose restart clamav`.
2. `docker compose logs --tail 50 clamav` shows whether ClamAV still loads or downloads its signatures. This can take
   several minutes. Without internet access, the first download never ends.
3. If it stops again and again, check the memory of the host. See [Sizing](deployment.md#sizing).

Do not restart the API. It continues by itself. See [During a ClamAV outage](deployment.md#during-a-clamav-outage). With the
[low-resource profile](deployment.md#servers-with-less-memory), ClamAV does not answer for up to a minute or a little more once a day. That
causes no alert.

### FileSentryClamAvSelfTestFailed

**Critical.** ClamAV answers, but it did not find a test text, did not report content that it cannot scan completely, or reported harmless content. No file becomes `Clean` until this is
repaired. Files wait and use up no attempt. But files that became `Clean` shortly before may not have been scanned completely.

Do not restart the API before ClamAV is repaired. `docker compose logs api | grep 'failed its self-test'` names the check and the time. Then follow
[ClamAV failed its self-test](deployment.md#clamav-failed-its-self-test).

### FileSentryFilesWaitTooLong

**Warning.** The oldest file has waited for its result for more than 30 minutes.

1. Look for another alert first: a stuck worker, ClamAV, or storage. Without uploads, the alert for storage that is not verified comes only
   after up to two hours, so also run `docker compose logs --since 1h api | grep -E 'Storage is not verified|uses the storage was lost'`. If it prints something, follow
   [Storage is not verified](#storage-is-not-verified).
2. Without one, compare `filesentry_backlog_files` over the last hours. If it falls, a burst of uploads is being worked off. If it
   grows, more files arrive than ClamAV can scan.
3. If `sum(increase(filesentry_scan_space_shortages_total{filesentry_scan_shortage="waiting"}[15m]))` is above 0, ClamAV has too little disk space for
   its temporary files. [What to do](deployment.md#health-checks-and-monitoring) is described there under "Too little space for ClamAV".
4. If only a few files wait, look for errors in `docker compose logs --tail 100 api`.

### FileSentryBacklogNearLimit

**Warning.** At least 80% of the files that may wait are waiting. The limit is `FILESENTRY_MAXIMUM_WAITING_FILES`, 1,000 by default.

1. Check whether ClamAV answers and no worker is stuck.
2. If both work, more files arrive than ClamAV can scan. Send them more slowly, or use a faster server. A higher limit only helps with short
   bursts. See [Sizing](deployment.md#sizing).

### FileSentryBacklogFull

**Critical.** The limit is reached, and uploads get `503` with `SCAN_BACKLOG_FULL`. The steps are the same as for
[FileSentryBacklogNearLimit](#filesentrybacklognearlimit). Uploads are accepted again as soon as files are finished, without a restart.

### FileSentryBacklogUnknown

**Critical.** For more than 5 minutes, the API could not count the waiting files. Usually PostgreSQL does not answer, and then uploads
and downloads fail too. The three alerts above cannot fire during that time. `FileSentryUploadsFail` does not see uploads with the
service key then: they get `503 DATABASE_UNAVAILABLE`, and only [`http.server.request.duration`](metrics.md#uploads-and-storage-space) shows them.
The log has an error entry with `ErrorCode=DATABASE_UNAVAILABLE` at most every 10 minutes. Other entries are not limited: each request
with a service key also gets `Invalid service credential.` during that time, even with the right key.

1. `docker compose ps postgresql` and `docker compose logs --tail 50 postgresql`. A full disk is a common cause.
2. If PostgreSQL works, look for `The backlog for the metrics could not be read` in the log of the API. It names the error.

### FileSentryManyFailedScans

**Warning.** At least 5 files ended as `ScanFailed` within one hour. They stay locked, and their owner has to upload them again.

1. `sum by (error_type) (filesentry_scan_attempts_total{filesentry_scan_outcome="failed"})` shows the reasons, and
   `docker compose logs --since 2h api` the single files.
2. For `scanner_error`, `scanner_unavailable`, `timeout`, and other errors of ClamAV, first look at `filesentry_scan_space_shortages_total` with
   `during_scan`. If it increased too, the disk space for the temporary files of ClamAV was too low during the scan, or could not be measured often enough.
   [What to do](deployment.md#health-checks-and-monitoring) is described there under "Too little space for ClamAV".
3. Otherwise, the reason says where to look. `scanner_error`: `docker compose logs clamav`. `scanner_unavailable` and `timeout`: ClamAV is overloaded or has too little memory. `storage_error` and `file_missing`: check the disk
   and the last maintenance report. `scanner_size_limit`: the files themselves exceed a limit of ClamAV, for example because they become larger than 400 MB when they are unpacked, they contain a CAB, CHM, 7z, EGG, or ISO file, or they are PDF files with more than 65,000 objects.
4. Repair the cause before the files are uploaded again.

### FileSentrySignaturesOld

**Warning.** The virus signatures are older than 7 days, or ClamAV has named no valid date for one hour. With old signatures, scans still work, but can miss new
malware. Without the daily signatures, files wait.

1. `docker compose exec clamav freshclam --version` prints the version and the date.
2. Look for errors in `docker compose logs clamav | grep -i -E 'error|warning|update'`. ClamAV needs outgoing internet access. Its
   servers also block addresses that download too often.
3. `docker compose restart clamav` tries it again.

### FileSentryLowDiskSpace

**Warning.** Less than 1 GiB remains above the space that always stays free (`FILESENTRY_MINIMUM_FREE_BYTES`). Below that space, uploads get
`507`, and scanned files wait.

1. `df -h` and `docker system df` show what uses the space. Unused images are a common reason.
2. Free some space, or make the disk larger. Never delete files from the volumes of FileSentry by hand. Delete them through the
   API, or use the [retention periods](../README.md#storage-maintenance).
3. Set `FILESENTRY_MAXIMUM_TOTAL_BYTES`, so that stored files cannot fill the disk.

### FileSentryStorageUnreadable

**Critical.** For more than 5 minutes, the free space of a storage area could not be measured. The disk is missing, hangs, or has errors. Uploads
are rejected with `507`.

1. `df -h` and `sudo dmesg | tail -50` show errors of the disk. If `df` hangs, the disk hangs.
2. Repair the disk or the mount, then run `docker compose restart api`.

### FileSentryFilesWaitForStorage

**Critical.** For 10 minutes, files without a virus could not be moved to clean storage. They wait as `Scanning` and continue by themselves, without a new scan. The
label `filesentry_promotion_reason` names the cause:

| Reason | What to do |
|---|---|
| `low_space` | Free some space, see [FileSentryLowDiskSpace](#filesentrylowdiskspace) |
| `not_writable` | Storage is read-only or belongs to another user. After an error, Linux can make a disk read-only: look at `sudo dmesg`. See [Host permissions](deployment.md#host-permissions) |
| `flush_failed`, `unreadable` | The disk reports errors. Make a backup and replace it |
| `locked` | Another program uses the files, for example a backup or a virus scanner on the host |
| `storage_not_verified` | A volume or the database changed while a file was moved. This reason alone rarely causes this alert, because the scanner then stops trying. See [Storage is not verified](#storage-is-not-verified) |
| `other` | Look for `Promotion of clean-scanned file` in the log of the API |

### FileSentryUploadsFail

**Critical.** At least 3 uploads failed within one hour, and not because of the client. The label `filesentry_upload_outcome` names the kind:

- `storage_capacity_exceeded`: the disk is almost full, or `FILESENTRY_MAXIMUM_TOTAL_BYTES` is reached.
- `storage_not_verified`: see [Storage is not verified](#storage-is-not-verified).
- `upload_failed` and `commit_unknown`: an unexpected error, usually of the database or the disk. `docker compose logs --since 1h api` names it.

The alert can stay for up to one hour after the last failed upload.

#### Storage is not verified

FileSentry compares a [marker in each storage volume](backup-restore.md#storage-markers) with the database. If this fails, uploads,
downloads, deletions, scans, and maintenance stop, and nothing is deleted. `/health/ready` does not show it.
`docker compose logs --since 1h api` names the cause:

| Message | What to do |
|---|---|
| `Storage is not verified: the storage area ... does not belong to this installation` | A wrong or empty volume is mounted. Follow [A volume is lost](backup-restore.md#a-volume-is-lost) |
| `Storage is not verified: it is uncertain ...` | The marker cannot be read. Look for errors of the disk with `sudo dmesg \| tail -50`, and check the [permissions](deployment.md#host-permissions) |
| `Storage is not verified: the database was replaced, or other storage was accepted ...` | Check that the right database runs, then run `docker compose restart api` |
| `The lock that shows that this API uses the storage was lost` | The API lost its connection to PostgreSQL. Look at `docker compose logs --tail 50 postgresql`. It continues by itself |

The log repeats a message at most every 10 minutes. `Storage was verified again` means that everything continues.

### FileSentryMaintenanceSkipped

**Critical.** At least 2 runs of storage maintenance were skipped within 3 hours. Almost always storage is not verified: then uploads, downloads,
deletions, and scans are stopped too. This alert finds that also without uploads, up to two hours after it began.

1. `docker compose logs --since 3h api | grep "maintenance run skipped"` names the reason.
2. `because storage is not verified`: see [Storage is not verified](#storage-is-not-verified) for the four causes, and
   [Storage markers](backup-restore.md#storage-markers) for the background.
3. `because another run holds the maintenance lock`: a second API process uses the same database, which is not supported. Look for it with
   `docker ps`, also on other hosts, and stop it. One API never blocks itself, also not with a long run. Directly after a restart, a
   single run can be skipped, which causes no alert.

The alert can stay for up to 3 hours after the repair. It fits the default interval of one hour. If you set
`StorageMaintenance__IntervalMinutes` to more than 80, make `3h` in the rule at least twice as long as the interval. If maintenance is off, this
alert never fires.

### FileSentryStorageFindings

**Critical.** Storage maintenance found files that do not agree with the database. FileSentry never repairs this by itself.

1. Set `FILESENTRY_STORAGE_MAINTENANCE_MODE=ReportOnly` in `deploy/.env`, if it is not set, and run `docker compose up --detach`. Nothing is
   deleted then.
2. `docker compose logs api | grep "Storage maintenance"` names the files.
3. Compare the label `filesentry_maintenance_finding` with the table of [findings after a restore](backup-restore.md#5-review-the-maintenance-report).
   `unverifiable_root` means that a storage area could not be used. If the log also says `Storage is not verified`, repair
   [that](#storage-is-not-verified) first. The finding stays until the next complete run.
   `circuit_open` means that there were more unknown files than one run may delete. Almost always a wrong volume or backup is the reason.
4. If files are missing or damaged, restore them from a [backup](backup-restore.md).

### FileSentryLeftoverFiles

**Warning.** For a day, there have been files that no record needs, for example after an interrupted upload. They are not dangerous, but use disk space.

1. Review the report: `docker compose logs api | grep "Storage maintenance"`.
2. If you did not just restore a backup and the number is plausible, set `FILESENTRY_STORAGE_MAINTENANCE_MODE=Enforce` in `deploy/.env` and run
   `docker compose up --detach`. The next run removes them. See [Storage maintenance](../README.md#storage-maintenance).

### FileSentryMaintenanceNotComplete

**Warning.** Maintenance runs, but for 3 days no check of all files came to its end. Damaged or missing files could stay unnoticed.

1. `docker compose logs api | grep "Storage maintenance"` shows how the last runs ended.
2. `reached its time limit` after every run: with very many files, one check needs several runs. Raise
   `FILESENTRY_STORAGE_MAINTENANCE_MAXIMUM_RUN_MINUTES`. If a check always needs more than 3 days on your server, change both `3d` and the
   `3` in the rule instead.
3. An API that restarts often begins again each time. Find the reason for the restarts.
4. `skipped because storage is not verified`, or a run that stopped for this reason: see [Storage is not verified](#storage-is-not-verified).
   The next run after the repair starts a new check.
5. A run that failed or could not read an area names the error.

## Change the rules

The limits fit a typical installation. The rules are in `deploy/prometheus/alerts.yml`. An update of FileSentry can change this file, so keep your version
in Git, or [silence](https://prometheus.io/docs/alerting/latest/alertmanager/#silences) an alert in Alertmanager instead. After a change:

```bash
docker compose exec prometheus promtool check config /etc/prometheus/prometheus.yml
docker compose restart prometheus
```

After a change of `deploy/nginx/prometheus.conf`, run `docker compose restart prometheus-proxy`.

`scripts/check-monitoring.sh` runs the test cases of all rules, and `scripts/test-monitoring.sh` tests them with a real stack.

## Another monitoring system

FileSentry sends OTLP, so any system that accepts it works. Leave out the file above and set `FILESENTRY_OTLP_ENDPOINT` as described in
[Metrics](deployment.md#metrics). For Prometheus 3 on another server, it is `https://<server>/api/v1/otlp`, and Prometheus needs the option
`--web.enable-otlp-receiver`. You can use `deploy/prometheus/alerts.yml` there. If you keep the names of the metrics as they are, or use a
collector that changes them, adapt the rules.

Several API processes for one installation are not supported. If you try it anyway, a collector must give each one its own label, and all of
them need the same `FILESENTRY_MAXIMUM_WAITING_FILES`.
