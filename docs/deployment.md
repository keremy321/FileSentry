# Deployment Guide

This guide runs FileSentry on one Linux host with `deploy/docker-compose.yml` behind a TLS reverse
proxy. Do the [README setup](../README.md#clean-clone-setup) first. The README also explains every
setting for [quotas](../README.md#storage-quotas), [capacity](../README.md#storage-capacity), and
[maintenance](../README.md#storage-maintenance); this guide only adds what matters in production.

Backups are described in the [backup and restore guide](backup-restore.md), and updates in
[docs/upgrading.md](upgrading.md). Kubernetes, cloud services, and more than one API process are not supported.

```text
Internet --443/TLS--> nginx --127.0.0.1:8080--> API --private network--> PostgreSQL, ClamAV
```

All commands are for Bash and run in the repository directory:

```bash
export COMPOSE_ENV_FILES=deploy/.env
export COMPOSE_FILE=deploy/docker-compose.yml
```

## Start the stack

Compose forwards the settings listed in `deploy/.env.example`. For other settings, create
`deploy/docker-compose.production.yml` and append `:deploy/docker-compose.production.yml` to
`COMPOSE_FILE`. Keep secrets in `deploy/.env`. For example:

```yaml
services:
  api:
    environment:
      UploadRateLimit__PermitLimit: "20"
```

On upgrade, remove `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` from the API environment and any
override file. It trusts every sender. FileSentry now refuses to start with that switch, even
when `FILESENTRY_TRUSTED_PROXIES` is set. Configure [client addresses](#client-ip-addresses-behind-the-proxy)
after starting the stack and before opening the proxy to clients.

```bash
docker compose config --quiet
docker compose up --detach --build
docker compose ps --all
```

To run a published image instead of building one, see
[Use the published image](releasing.md#use-the-published-image).

## Network

- Open only port 443 to clients, for the proxy.
- Keep `FILESENTRY_API_BIND_ADDRESS=127.0.0.1`. The API speaks plain HTTP. Published Docker ports
  can bypass host firewalls such as `ufw`, so do not rely on a firewall to hide an address you bind.
- **Never publish the ClamAV port 3310.** It has no encryption and no authentication. PostgreSQL must
  not be published either. In the Compose file neither has a host port; keep it that way in your
  override file.
- ClamAV needs outgoing internet access to download signatures.

## TLS reverse proxy

[`deploy/nginx/filesentry.conf`](../deploy/nginx/filesentry.conf) is an example for nginx on the
same host. Copy it to `/etc/nginx/conf.d/` and replace the host name and the certificate paths. Only
root should be able to read the private key. Test the file before you reload nginx:

```bash
sudo nginx -t && sudo systemctl reload nginx
```

You can also check it without installing nginx. `/path/to/tls` must contain `filesentry.crt` and
`filesentry.key`:

```bash
docker run --rm --network none \
  -v "$PWD/deploy/nginx/filesentry.conf:/etc/nginx/conf.d/filesentry.conf:ro" \
  -v "/path/to/tls:/etc/nginx/tls:ro" \
  nginx:1.30.9 nginx -t
```

The example proxies only `/api/`. If only backends with the service API key use FileSentry, also
block `/api/v1/auth/`: anyone who can reach it can register an account, and there is no setting that
turns registration off.

The example does not listen on port 80, so a client that uses `http://` by mistake fails instead of
sending its credentials twice. If your certificate tool needs port 80, answer only its requests
there.

### Upload size, buffering, and timeouts

These proxy settings must fit the limits of the API:

| nginx setting | Value | Reason |
|---|---|---|
| `client_max_body_size` | `11m` | FileSentry accepts files up to 10 MiB, plus the multipart data around them. The nginx default of 1 MiB rejects most files. The 10 MiB limit itself is not configurable. |
| `proxy_request_buffering` | `off` | See below |
| `client_body_timeout` | `60s` | Longest pause between two reads, not the total time. The API limits the total time to `FILESENTRY_MAXIMUM_UPLOAD_RECEIVE_SECONDS` (300). |
| `proxy_read_timeout` | `120s` | The API answers only after it has checked and stored the file. It does not wait for the virus scan. |
| `proxy_max_temp_file_size` | `0` | Downloaded files are not written to the proxy's disk |

**Do not let the proxy buffer uploads.** A buffering proxy, which is the nginx default, has two
problems:

- It writes files that were not scanned yet to its own disk, outside the quarantine and outside
  FileSentry's size, quota, and free-space limits. If you must buffer, treat the proxy's temporary
  directory like the quarantine: private, never served, never in a normal backup, and on a disk with
  enough space.
- It receives the whole upload before the API sees it. A slow client then escapes the API's time
  limit of 300 seconds and its limit of 5 uploads at once per owner. Set limits in the proxy instead.

If you use another proxy, look for the same settings: body size, request buffering, and timeouts.

For uploads over the size limit, the client gets `413` in both cases, but only the API sends a JSON
body with `FILE_TOO_LARGE`. Larger requests are stopped by nginx with an HTML page. Clients should
therefore check the status code first. After a `502` or `504` for an upload, list the files before
trying again: the file may have been stored.

### Client IP addresses behind the proxy

Registration and login share a limit of 10 requests per minute per IPv4 address or IPv6 /64.
By default the API ignores forwarded headers, even from loopback. Clients behind one proxy then
share a limit and receive `429 AUTH_RATE_LIMITED` when it runs out.

For nginx on the Docker host, the API normally sees the Compose bridge gateway as the peer,
even though nginx connects to `127.0.0.1`. Find it on the running API container:

```bash
docker inspect --format '{{range .NetworkSettings.Networks}}{{println .Gateway}}{{end}}' "$(docker compose ps -q api)"
```

If the result is `172.20.0.1`, set `FILESENTRY_TRUSTED_PROXIES=172.20.0.1` in `deploy/.env` and
run `docker compose up --detach api`. Check again after Docker recreates the network. The gateway
can change. Trust only that address and keep the API on loopback. Other processes on the host
can appear under the same address, so the host must be trusted.

The API setting `TrustedProxies` accepts comma-separated IP addresses and CIDR networks, for
example `192.0.2.10,2001:db8:1::/64`. If the peer appears as `::ffff:192.0.2.10`, configure
`192.0.2.10`. IPv4-mapped IPv6 literals are rejected in the setting.
Networks must have zero host bits and a prefix of at least /24 for IPv4 or /64 for IPv6.
Invalid entries, unspecified addresses and duplicates stop startup. The API is then unavailable,
because Compose has already replaced its container. `docker compose logs migrate api` shows the
reason; usually `migrate`, which starts first, reports it.

The proxy must overwrite `X-Forwarded-For` and `X-Forwarded-Proto`, as the nginx example does.
The API reads only the last value of each header from a configured peer, independently. It
accepts a plain IP address and an HTTP or HTTPS scheme. A missing or invalid value leaves the
corresponding connection value unchanged. The API never follows a chain of proxies. If nginx
sits behind another load balancer, configure nginx realip to trust only that balancer.

Upload limits do not depend on the address. They count per user or service, so they work the same
behind a proxy. All requests with the service API key share one limit of 10 uploads per minute. A
busy backend can raise it with `UploadRateLimit__PermitLimit` (1 to 1000) in the `api` environment of
the override file. All limits are held in memory and start again when the API restarts.

At startup the API logs `Failed to determine the https port for redirect`. This is expected, because
the proxy handles TLS.

## Secrets

`deploy/.env` holds the database password, the JWT signing key, and the service API key. Create each
value separately:

```bash
openssl rand -hex 32
```

Hexadecimal values are the safest choice: characters such as `;` and `$` have a special meaning in
the connection string or in `.env`.

```bash
chmod 600 deploy/.env
```

- Keep a copy in a password manager or secret store. It is not part of the backup.
- Everyone who may use Docker on the host can read all secrets, for example with `docker inspect` or
  `docker compose config`. Never paste the output of these commands into a ticket.
- FileSentry reads its settings as environment variables only at startup. A secret store has to
  write `deploy/.env`, or set the same variables, before you run Compose.

### Key rotation

FileSentry accepts one JWT signing key and one service API key at a time, so there is no overlap
between old and new keys. Plan a short interruption, and rotate at once if a value may have leaked.

| Secret | How to rotate | Effect |
|---|---|---|
| `FILESENTRY_JWT_SIGNING_KEY` | Change it in `deploy/.env`, then `docker compose up --detach` | All access tokens stop working at once and users log in again. Tokens expire after 15 minutes anyway |
| `FILESENTRY_SERVICE_API_KEY` | The same, then change it in the calling service | The service gets `401` until it uses the new key |
| `POSTGRES_PASSWORD` | See below | A short interruption |

**Never change `FILESENTRY_SERVICE_ID`.** The files of the service belong to it. With another ID they
are no longer accessible.

PostgreSQL uses `POSTGRES_PASSWORD` only when it creates an empty database. Change the password in the
database first. This command asks for it twice and does not show it:

```bash
docker compose exec postgresql \
  sh -c 'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --command "\password"'
```

Then put the same value into `deploy/.env` and run `docker compose up --detach`.

## Host permissions

- Allow only administrators to use Docker. Access to the Docker socket is the same as root access.
- The API runs as the unprivileged user with UID 1654. It owns the directories `temp`, `quarantine`,
  and `clean` under `/var/lib/filesentry`, which nobody else may read (mode `700`). The named volumes
  get this automatically.
- Never share, serve, or index the volume directories, and never mount them into the proxy or ClamAV.
  Quarantine contains files that can be malicious.
- Exclude the volumes from virus scanners on the host. A scanner that deletes or changes files makes
  the database and the files disagree.
- Keep the volumes on a local Linux filesystem with hard links, such as ext4, XFS, Btrfs, or ZFS, not
  on a network share, FAT, or exFAT. FileSentry needs reliable file locks and hard links; without
  hard links clean files end as `ScanFailed` or keep waiting, and without file locks they stay `Scanning`. Some
  bind mounts in Docker Desktop do not support them either. It also needs `fsync` for files and
  directories, or it rejects every upload. Use disk encryption if the files are sensitive.
- Give `temp`, `quarantine`, and `clean` a volume or directory of their own. The API does not start if two of them are
  the same.
- Each volume holds a small file `.filesentry-storage`. Do not delete or copy it to another installation. See
  [Storage markers](backup-restore.md#storage-markers).

## Health checks and monitoring

The health endpoints need no login, and the example proxy does not publish them. Query them on the
host:

```bash
curl --fail http://127.0.0.1:8080/health/live
curl --fail http://127.0.0.1:8080/health/ready
```

| Endpoint | Meaning |
|---|---|
| `/health/live` | The process answers. Docker uses it for the container status. Docker does not restart an unhealthy container by itself |
| `/health/ready` | PostgreSQL and ClamAV answer too, and ClamAV did not fail its last [self-test](architecture.md#self-test-of-clamav). Otherwise the status is `503`. All requests share one check, which starts at most once per second and ends after 5 seconds |

`Healthy` does not mean that everything is fine. The optional [monitoring with Prometheus](monitoring.md) watches the points
below and shows an alert with instructions, except for the certificate and the backup. It needs two more containers and
Docker 28 or newer. The name of each alert is in brackets. Without it, monitor these yourself with the logs:

- **Storage that is not verified** (`FileSentryUploadsFail`, or `FileSentryMaintenanceSkipped` after up to two hours
  if nobody uploads). If a volume is wrong, empty, or its marker cannot be read, the API logs a critical
  message that starts with `Storage is not verified`, at most every 10 minutes for each cause. Uploads, downloads, and
  deletions then get `503` with `STORAGE_NOT_VERIFIED`, and scans and maintenance stop. The same message appears if the
  database was replaced while the API runs. Then the API needs a restart. **Readiness stays `200`**,
  so watch for the message or the code. Work continues without a restart once the right volume is back, and the API
  logs `Storage was verified again`. At the start, the API stops instead, and Docker repeats the start. See
  [A volume is lost](backup-restore.md#a-volume-is-lost).
- **An API that does not start** (`FileSentryNoMetrics`). It needs PostgreSQL to check its storage. If the
  database does not answer or was not migrated, the API logs
  `The API does not start, because the database could not be used to check the storage`, stops, and Docker starts it again until it succeeds. With `docker compose up` this normally does not happen, because Compose
  waits for the database and the migration. It can happen after a restart of the host. Look at
  `docker compose ps` and `docker compose logs postgresql migrate` if it does not end.
- **Free disk space** (`FileSentryLowDiskSpace`). When it is low, uploads get `507` and scanned files stay in `Scanning`, but
  readiness stays `200`. The API logs a warning that starts with `Free storage space is unknown or
  too low` at startup, and `Upload was rejected before streaming because free storage space is too low
  or unknown` later.
- **Clean files that cannot be stored** (`FileSentryFilesWaitForStorage`). The API logs `Clean storage does not allow hard links` at
  startup, and `Promotion of clean-scanned file ... was deferred` while files wait because of low
  space, storage that is read-only, unreadable, or has an I/O error, missing permission, a failed
  flush to disk, a file lock, or an original in quarantine that cannot be removed. The files continue
  without a new scan when the cause is gone. The second message appears at most every 10 minutes for
  each cause and names one file, although more can be waiting. Neither changes readiness.
- **Files waiting for a scan** (`FileSentryBacklogNearLimit`, `FileSentryBacklogFull`). If scanning stops or is too slow, uploads get `503` with
  `SCAN_BACKLOG_FULL` once 1,000 files wait. The API logs `Upload was rejected because ... files,
  including uploads in progress, already wait for a scan result`, at most every 10 minutes as a warning.
  Check the ClamAV container and the API logs. Uploads are accepted again as soon as files are finished,
  without a restart. See [During a ClamAV outage](#during-a-clamav-outage).
- **Too little space for ClamAV** (`FileSentryLowDiskSpace` if it uses the same disk, and `FileSentryFilesWaitTooLong`). The API logs `Files wait in quarantine, because
  the disk space for the temporary files of ClamAV is too low or cannot be measured` while no scan starts, and `A scan failed, and the disk
  space for the temporary files of ClamAV was too low during the scan` after it rejected an answer or lost the connection to ClamAV in this situation. Both appear at most every 10
  minutes, and the metric `filesentry.scan.space.shortages` counts them. This prints the free space and the free files (inodes):

  ```bash
  docker compose exec clamav sh -c 'df -h /var/lib/clamav-temp; df -i /var/lib/clamav-temp'
  ```

  Make space on this disk. Nothing else is necessary: waiting files are scanned within about 10 seconds, and the API then logs `ClamAV has enough
  disk space for its temporary files again`. A file that is `ScanFailed` after its last attempt must be uploaded again. If the disk has enough
  space, but scans still fail with the second message, the server is too busy or was paused. Readiness does not change. If you lowered
  `FILESENTRY_MINIMUM_FREE_BYTES` below 512 MiB, uploads are still accepted while no file is scanned. See
  [Space for the temporary files of ClamAV](#space-for-the-temporary-files-of-clamav).
- **A background worker that hangs** (`FileSentryWorkerStuck`). The API logs `The background worker scanner has made no progress`, 6 to 8
  minutes after the last progress, or `The background worker maintenance ...`, about an hour after the start of a run
  that does not end. It repeats this every 10 minutes. Files wait safely, but nothing is scanned or cleaned up. Look
  for errors of the disk and the database, then restart the API with `docker compose restart api`.
  [docs/metrics.md](metrics.md#when-a-worker-is-stuck) explains the times.
- **Age of the virus signatures** (`FileSentrySignaturesOld`). Old signatures weaken every scan, but they change neither readiness nor
  scan results. The API asks ClamAV once per hour, also without metrics, and logs `The virus signatures are ...
  days old` if they are older than 7 days. It logs `The age of the virus signatures is unknown` if ClamAV
  names no valid date, for example because the daily signatures are missing, or no version for an hour. Files wait while
  they are missing. If `docker compose logs clamav` says `ClamAV does not start, because its official signatures are missing`, the
  download failed. The lines above it give the reason, often a server of ClamAV that limits downloads. ClamAV tries it again
  automatically. If the API was not started yet, run `docker compose up --detach` again as soon as ClamAV is healthy. If ClamAV
  restarts again and again with `Failed to start clamd`, and a line with `cli_loaddbdir: error` above it names a file such as
  `main.cvd`, that file is damaged. Delete the file with that name, and ClamAV downloads it again: `docker compose stop clamav`, then
  `docker compose run --rm --no-deps --entrypoint rm clamav /var/lib/clamav/main.cvd`, then `docker compose start clamav`. If
  ClamAV restarts again and again without any message about the reason, check with `df -h` whether the disk is full, because the start then ends
  as soon as a file cannot be written.

  This prints the version and date:

  ```bash
  docker compose exec clamav freshclam --version
  ```

  If they are old, look for errors of `freshclam` in `docker compose logs clamav`. New signatures normally
  come every day, and the ClamAV container looks for them once a day. After a weekend without new ones they
  are about 4 days old, so 7 days, which ClamAV itself uses for its own warning, cause no false alarm.
  Change the limit with `ClamAV__SignatureWarningDays` (1 to 365, `0` turns the warning off) in the `api`
  environment of the override file. Do not set `TZ` for the ClamAV container, because the API reads its
  dates as UTC.

- **Storage maintenance reports** (`FileSentryStorageFindings`, `FileSentryLeftoverFiles`,
  `FileSentryMaintenanceNotComplete`), with `docker compose logs api | grep "Storage maintenance"`. They
  should end with `Findings=none`. With very many files a check needs several runs, and only the last one says
  `completed`.
- **Files that end as `ScanFailed`** (`FileSentryManyFailedScans`), the expiry date of the TLS certificate, and the age of the last
  successful backup.

### During a ClamAV outage

While ClamAV is stopped, restarts, or loads signatures without answering:

- `/health/ready` returns `503`. The API logs `ClamAV does not answer`, at most every 10 minutes, and
  `ClamAV works again` afterwards.
- Files keep the status `PendingScan` and stay in quarantine. They use up no scan attempt, however long
  the outage is, and count for the quota and the limit of waiting files. Owners can delete them. Uploads
  are accepted until the limit is reached.
- Files that were already scanned, but not yet moved to clean storage, wait too. They are not scanned again. After the outage they can
  need up to a minute longer than other files.
- Once ClamAV answers, the API continues by itself, normally within 15 seconds, and every waiting file
  gets its real result. Do not restart the API or upload the files again.

A file that was being scanned when the outage began loses one of its attempts and is tried again. Files
that already ended as `ScanFailed` without a planned retry are not scanned again; their owner can delete
and upload them again.

If ClamAV does not come back, look at `docker compose ps` and `docker compose logs clamav`. After a crash
of its daemon, for example with too little memory, the container can keep running as `unhealthy`. Docker
does not restart it then, so do it yourself with `docker compose restart clamav`.

### ClamAV failed its self-test

The API logs `ClamAV failed its self-test at the check ...`, and `/health/ready` returns `503`. ClamAV answers, but it would call files
clean that it did not scan completely, or it finds nothing. Each file after a pause leads to a new test. Without uploads, the API tests every 5 minutes, so it
can take that long until wrong settings show. No file becomes `Clean` until this is repaired. Files wait like during an outage.

**Do not restart the API before ClamAV is repaired.** A restart forgets the failure. Files that were scanned shortly before it could then become `Clean`
without a new scan. They would also be missing in the time that the log names.

1. The log names the check and what is wrong. The usual cause is a new image with an old Compose file, or an override file or another ClamAV
   without the settings of FileSentry. Compare the `clamav` service with `deploy/docker-compose.yml` of your version.
2. Run `docker compose up --detach --force-recreate clamav`. This also writes the signatures of FileSentry again. If the check `malware`
   failed, look for errors in `docker compose logs clamav` first.
3. The API logs `ClamAV passed its self-test again`, normally within 15 seconds after ClamAV is ready, and scans the waiting files.
4. The error also says since when ClamAV has not passed. Files that became `Clean` in that time may not have been scanned completely.
   [Check files from older versions](upgrading.md#check-files-from-older-versions) shows how to scan stored files again.

`ClamAV did not answer its self-test with a result` is only a warning. It is normal while ClamAV starts or loads signatures.

`ClamAV answers too slowly for the self-test` means that ClamAV works, but two checks in a row took more than 2 seconds. One such warning is harmless,
because the API tests again. If ClamAV stays that slow, files wait without an end. Give the `clamav` service more processor time: raise its `cpus` limit if you set
one, or stop other work on the server.

`The self-test of ClamAV does not count` means that ClamAV had too little [space for its temporary files](#space-for-the-temporary-files-of-clamav). Nothing is known to be wrong
with its settings and signatures. Files wait until there is enough space, and nothing else has to be done.

### Self-tests in the log of ClamAV

Each passed self-test writes 13 lines with `FOUND` to the log of ClamAV. No upload is infected then. The API tests every 5 minutes while it
is idle, which makes about 3,700 lines per day. Files add more, normally at most 13 lines for each scan and
each move to clean storage. The limits of the Compose file keep this log at 100 MB. These are the names:

- `Eicar-Test-Signature`
- `Heuristics.Limits.Exceeded.MaxRecursion`
- `Heuristics.Limits.Exceeded.` with `Cab`, `Chm`, `SevenZip`, `Egg`, `Iso`, or `Image`, and then `.UNOFFICIAL`

Ignore them if you watch this log, for example with another monitoring program. If you run your own ClamAV with `VirusEvent`, it also runs that command
for each of these lines. Remove `VirusEvent`, or let the command ignore these names. An upload can cause the same names. The API logs and stores the
results of all uploads, so use those instead.

### Metrics

The [monitoring guide](monitoring.md) sets up Prometheus with alert rules in one step. This section is for your own
collector.

The API can send metrics to a collector that accepts OTLP, such as the OpenTelemetry Collector or
Prometheus. This is off by default. [docs/metrics.md](metrics.md) lists every metric and what is never
sent. Traces and logs are not sent. Set this in `deploy/.env`, then run `docker compose up --detach`:

```bash
FILESENTRY_OTLP_ENDPOINT=http://collector:4318
```

| Setting | Meaning |
|---|---|
| `FILESENTRY_OTLP_ENDPOINT` | Base address of the collector. Empty turns metrics off. With `http/protobuf` the API adds `/v1/metrics` |
| `FILESENTRY_OTLP_PROTOCOL` | `http/protobuf` (default, usually port 4318) or `grpc` (usually port 4317) |
| `FILESENTRY_OTLP_HEADERS` | Headers for the collector, such as `Authorization=Bearer%20<token>`. Separate several with commas, and percent-encode special characters: `%20` for a space, `%2C` for a comma |
| `FILESENTRY_OTLP_INTERVAL_SECONDS` | Seconds between two exports, from 1 to 3600. The default is 60 |

- **`http` sends the metrics and the headers in clear text.** Use it only in a private network, for example
  a Docker network that the collector shares with the API. Use `https` everywhere else. The certificate must be
  trusted by the container. For a private CA, add its certificate, readable for all users, to the `volumes` of `api` in
  the override file: `/path/to/ca.pem:/etc/ssl/certs/collector-ca.pem:ro`.
- The headers are a secret. Never put a user name or password into the endpoint; the API does not start then. An
  invalid setting also stops the start. The message names the setting, not its value.
- The API sends the metrics directly to this address. It ignores proxy settings and does not follow redirects.
- A collector that is slow or down does not delay requests. An export ends after 10 seconds, and stopping the API
  waits at most 2 seconds for the last one. Failed exports are not repeated, but counters keep their totals, so the
  next export contains them. The API logs `Metrics could not be sent to the collector` with a short reason, such as
  `ConnectionError` or `HTTP 401`, at most every 10 minutes.
- With `grpc` and `https`, the export can keep failing after the collector once did not offer HTTP/2. Restart the API
  if the warning stays although the collector works, or use `http/protobuf`.
- The standard `OTEL_*` variables have no effect. They cannot turn on the export or change what is sent.

### Logs

Docker keeps at most 100 MB of logs per container, in its `local` format, and deletes the oldest first.
Read them with `docker compose logs`. If you need them for longer, collect them with your own tool.
Changing the `logging` settings recreates the containers and removes their old logs.

The API logs scans, storage maintenance, and problems, but not every database command. To see the
commands while you look for a problem, set this in the `api` environment of the override file, and
remove it afterwards. It writes about 500 MB per day even without requests:

```yaml
      Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command: Information
```

## Sizing

**Memory and CPU.** Plan at least 4 GB of memory and 2 CPU cores. ClamAV needs most of it. In our
[measurements](performance.md) it used about 1 GB, the API about 140 MB, and PostgreSQL about 40 MB.
ClamAV needs about twice as much for a short time when it loads new signatures, so the whole stack then
needs about 2.1 GB, without the file cache; its
[documentation](https://docs.clamav.net/manual/Installing/Docker.html) recommends 3 to 4 GiB. The
scan of a document that becomes very large when it is unpacked needs up to about 400 MB more for a short time. On a slow server,
ClamAV can still be busy with a scan that the API has already given up, so several of them can overlap. If the
memory is too small, ClamAV can be stopped by the system. Files then wait or fail, but are never
released without a scan. For 3 GB, see [servers with less memory](#servers-with-less-memory).

**Disk.** Add up:

- the stored files. Set `FILESENTRY_MAXIMUM_TOTAL_BYTES`, because it is off by default and the quota
  of 1 GiB applies per owner. Everyone who can register is an owner, so the quota alone does not limit
  the total. With several hundred thousand files, some uploads then [wait longer](#large-installations);
- 1 GiB that always stays free (`FILESENTRY_MINIMUM_FREE_BYTES`), and 30 MiB more so that an upload is
  accepted;
- 20 MiB for each upload in progress;
- 2 GB for the temporary files of ClamAV, which unpacks documents. With less, scans can wait or fail, see
  [below](#space-for-the-temporary-files-of-clamav);
- about 5 GB for the container images, signatures, logs, and a small database, and 3 GB for every
  [million files](#large-installations);
- backups, if you keep them on the same disk for a short time.

Example: with a limit of 50 GiB for all files, use a disk with at least 60 GiB.

**Waiting files.** `FILESENTRY_MAXIMUM_WAITING_FILES` limits how many files wait for a scan, 1,000 by
default. A higher limit accepts a larger burst of uploads, but its last file waits longer for a result. The
[performance document](performance.md#backlog-of-1000-files) shows how long. `0` turns the limit off, which
is not recommended: with a stopped scanner, uploads then continue until a quota or the disk is full.

**Scan speed.** Files are scanned one after the other. In the same measurements, on a shared server, that
was 9 files of 100 KB per second, but only about one file of 8 MiB per second. Files that arrive faster wait.

**Slow clients.** With 300 seconds, a 10 MiB file needs about 0.3 Mbit/s. For slower clients raise
`FILESENTRY_MAXIMUM_UPLOAD_RECEIVE_SECONDS` (up to 3600). The timeouts in the example proxy can stay
as they are.

### Space for the temporary files of ClamAV

ClamAV unpacks documents into temporary files. If there is no space for them, it can answer `OK` although it did not scan everything. We know
this for the content of a PDF and for web pages, also inside another document. So since v1.2.4 the API measures the free space itself:

- **Before a scan.** With less than 512 MiB or 20,000 free files (inodes), no scan starts. The files wait in quarantine and use up no
  attempt. The worker looks again at least every 10 seconds, and the scans continue by themselves. Uploads stop at 1 GiB by default, so they alone never stop the scans.
- **During a scan,** 20 times per second, and once more after the answer. An `OK` counts only if at least 256 MiB and 5,000 files were free all the time.
  Otherwise the attempt fails with `ScannerError` and is repeated like any other failed scan, because the file itself can have used up the
  space. After the last attempt it ends as `ScanFailed`. A detection still counts.
- **If the space cannot be measured,** it counts as too little.

So with 1 GiB of free space, a scan can use up about 660 MiB before its answer is rejected, and with 512 MiB about 150 MiB, if nothing else writes
to the disk. In our tests, a file with 300 MB of unpacked content needed 300 MiB, and one with a web page of 60 MB needed 147 MiB. Normal documents need far
less. On a small server, a very large document can therefore end as `ScanFailed` although other files are scanned.

A disk that gets full and has space again **between two measurements** is noticed too, but only under one assumption: all programs together
write at most 2 GiB and create at most 100,000 files per second there. The API compares the free space with the time until the next measurement. For
example, with 1 GiB free, an `OK` counts only if the next measurement followed within 0.375 seconds. So a server that is very busy, or that was
paused, can also cause a failed attempt, but never a wrong `Clean`. ClamAV itself wrote at most 0.6 GiB per second in our tests. The API cannot see:

- a program that reserves almost the whole disk without writing, and gives it back within a fraction of a second;
- a limit that applies only to ClamAV, such as a disk quota for its user;
- space that the filesystem reports but does not have. That is possible with Btrfs, ZFS, and disks that promise more space than they have;
- writes that fail for another reason than missing space. ClamAV can then skip content too. We tested this for the content of a PDF, with a limit
  for the size of a file. We assume the same for a defective disk, and for a filesystem that becomes read-only during a scan.

So still keep 2 GB free, do not set such a quota, and [watch the disk](#health-checks-and-monitoring). The values are fixed.

**Where it measures.** Compose has the volume `clamav-temp` for these files and mounts it into both containers. The API can only see its free
space, not open the files. After a crash, the next start of ClamAV deletes what was left there. If you move the volume to a disk of its own, plan at least 2 GB.

**If you run your own ClamAV, changing only `ClamAV__Host` is not enough.** The Compose file always sets `ClamAV__TemporaryDirectory`, so the API would
measure a volume that nobody uses.

- **On the same server:** mount the `TemporaryDirectory` of your ClamAV into the API container, read-only is enough, and set `ClamAV__TemporaryDirectory` in the
  `api` environment of the override file to the path there.
- **On another server:** the API cannot measure its disk. Set `ClamAV__TemporaryDirectory: ""`. The API then measures the disk of the quarantine and says so in its log,
  but this does not protect your scans. You must make sure yourself that ClamAV always has enough space.

**The API cannot know whether it is the right disk.** It does not start if the directory does not exist or cannot be read. But a directory such as `/tmp`
exists in every container, and the API would then measure the wrong disk without an error. So compare what it logs at every start with your ClamAV:

```bash
docker compose logs api | grep 'temporary files of ClamAV is measured' | tail -n 2
```

If `ClamAV:TemporaryDirectory` is not set, for example with an older Compose file, the API measures the disk of the quarantine. This helps only if ClamAV
uses the same disk.

### Large installations

Measured on 2026-12-25 with 10,000 and with 1 million files, each at least three times, with `main` at `e92a867`. The
tables show the median. Half of the files belonged to one owner. The machine was a shared virtual server with 6 cores
of an AMD EPYC processor, 12 GiB of memory, and a virtual disk with ext4. The files had only 1,000 bytes. That does
not matter here, because maintenance and the total limit read the names and sizes of the files, but not their content.
Uploads and scans were measured with files of 100 KB.

| Value | 10,000 files | 1 million files |
|---|---|---|
| Size of the database | 28 MiB | 1.9 GiB |
| Highest memory of PostgreSQL during maintenance | 39 MiB | 160 MiB |
| Restart of the API until ready, before the start was [made faster](performance.md#since-the-storage-identity) | 5 s | 8 s |
| Storage maintenance, report mode | 2 s | 3 minutes |
| CPU time of the API and PostgreSQL for it | 5 s | 3.4 minutes |
| File list, one page of 100 files, first or last pages | 20 ms | 13 to 24 ms |
| File list without `limit`, all files of the largest owner | 1.4 s | 8 s |
| Upload, small owner | 75 ms | 66 ms |
| Upload, largest owner | 48 ms | 237 ms |
| Upload with `FILESENTRY_MAXIMUM_TOTAL_BYTES` | 121 ms | 549 ms |
| **The first upload after a start with this limit** | 3 s | **1.9 minutes** |
| Counting all files for the [metrics](metrics.md), first time and later | 0.1 s, 3 ms | 4.5 s, 0.5 s |

Highest memory of the API:

| Operation | 10,000 files | 1 million files |
|---|---|---|
| Idle | 69 MiB | 69 MiB |
| Storage maintenance | 94 MiB | 107 MiB |
| Metrics | 66 MiB | 68 MiB |
| File list, all pages one after the other | 88 MiB | 128 MiB |
| Uploads | 136 MiB | 112 MiB |
| Uploads with the total limit | 130 MiB | 126 MiB |
| Scans | 120 MiB | 119 MiB |
| **File list without `limit`** | 63 MiB | **345 MiB** |

So the memory stays below about 140 MiB with both sizes. Maintenance with 2 million files needed 112 MiB. There is one
exception: a file list without `limit` loads all files of its owner.

A repetition with the published image of v1.2.0 and 1 million files gave similar or better values, except for the
memory of this list: 378 MiB (median of three rounds, 350 to 379 MiB). With 10,000 files, PostgreSQL needed 63 instead
of 39 MiB during maintenance.

Waiting files, with 1 million files in total:

| Files that wait for a scan | 0 | 1,000 | 10,000 |
|---|---|---|---|
| Upload | 81 ms | 60 ms | 70 ms |
| Check of the limit, twice per upload | 0.2 to 0.4 ms | 0.8 ms | 5 to 6 ms |
| Rejected upload | | 26 ms | 29 ms |
| Finding the next file to scan | 0.2 ms | 2 ms | 18 ms |
| Scans of 100 KB per second | | 8.3 | 8.0 |

What this means:

- **Disk.** Plan 3 GB for the database per million files, and more if you keep its backups on the same disk. The table shows
  the size of freshly loaded records. Records that were changed several times need more.
- **Total limit.** After a start of the API, all uploads wait until all stored files are listed, 1 to 2 minutes here. The list
  is then used for 10 minutes. The next upload after that waits for a new one, while others continue with the old one.
  A client that stops waiting does not stop the listing, so it should simply try again: with a client that waits 45 seconds,
  the second upload succeeded 66 to 76 seconds after the first one had started. To avoid the failed attempts, set
  `proxy_read_timeout` (120 seconds in the example) and the timeout of the clients (`HttpClient.Timeout` in .NET, 100
  seconds) above the time of the first upload. This matters for a client that uploads less often than every 10 minutes and
  never tries again: each of its uploads can wait for a new list.
- **File list.** Clients should always send `limit`. With the C# client, use `ListFilesPageAsync` instead of `ListFilesAsync`. The
  memory in the table is for one request, and several at once need more. This cannot be turned off.
- **Maintenance.** Above 1.6 million files in one directory, the check divides its work into more parts. With 2 million files it
  took 14 to 18 minutes, five to six times as long as with 1 million. That is still within the limit of 30 minutes. With many
  more files, one check needs several runs, and the API uses most of a CPU core during that time. Then raise
  `StorageMaintenance__IntervalMinutes` in the override file.

The measurements confirm these defaults:

| Setting | Default | Reason |
|---|---|---|
| `FILESENTRY_MAXIMUM_WAITING_FILES` | 1,000 | The checks cost little even with 10,000 files, so the waiting time and the space decide. [1,000 files](performance.md#backlog-of-1000-files) need 2 to 26 minutes and up to 10 GiB, 10,000 would need ten times as much. A rejected client is asked to try again after 30 seconds, and with small files there is space again within one second |
| `StorageMaintenance`: limit of a run, pause | 30 and 60 minutes | One run is enough for up to about 2 million files |
| Metrics: pauses, time limit of a query | 1 and 10 minutes, 5 s | Together less than 0.3% of a CPU core with 1 million files. The first count comes close to 5 s. With more files or a slower disk it can be stopped. The values are then missing for at least 10 minutes |
| `FILESENTRY_MINIMUM_FREE_BYTES` | 1 GiB | It does not depend on the number of files |

To repeat the measurements, on a machine that does nothing else:

```bash
# Both sizes, three times. It needs about 2 hours, 5 GB of memory, and 20 GB of disk.
scripts/benchmark-large.sh

# Only one step, here with twice as many files, which need twice as much disk.
scripts/benchmark-large.sh --records 2000000 --steps maintenance
```

Not measured: a slow disk, the time directly after a restart of the server, when no file is in the cache, the low-resource
profile with this many files, and the retention of deleted records.

### Servers with less memory

The optional file `deploy/docker-compose.low-resource.yml` lowers the highest memory use of all containers
from about 2,100 MiB to about 1,800 MiB. The operating system, Docker, and the file cache need memory too, so plan at least
3 GB for the server. **2 GB are not enough.** Append `:deploy/docker-compose.low-resource.yml` to
`COMPOSE_FILE`, as described in [Start the stack](#start-the-stack), and run `docker compose up --detach`.

ClamAV then removes the old signatures from memory before it loads the new ones. Signatures, limits, and checks stay
the same, and new signatures are still tested before ClamAV uses them. In return:

- **No file is scanned while ClamAV loads signatures**, normally once a day. In our
  [measurements](performance.md#low-resource-profile) an update took 13 to 32 seconds, and longer on a slow server.
  Files wait, and `/health/ready` can return `503` during that time. Uploads and downloads continue.
- **If ClamAV cannot load the new signatures, it has none**, while the default deployment keeps the old ones. This should be
  rare, because they were tested before. A health check in the file notices this and restarts the ClamAV container,
  normally within 10 seconds. Files that are scanned in between can get the status `ScanFailed`. Look at
  [the instructions for an outage](#during-a-clamav-outage) if ClamAV does not come back. ClamAV does not start with
  broken signatures, so files wait until you have repaired them.

The file sets no memory limits. A limit that is too low would stop ClamAV during an update. To go back,
remove the file from `COMPOSE_FILE` and run the command again.

## Checklist

- [ ] `https://<your-host>/api/v1/files` answers `401` without credentials.
- [ ] `https://<your-host>/health/ready` answers `404`.
- [ ] Ports 8080, 5432, and 3310 cannot be reached from another machine.
- [ ] An upload of almost 10 MiB and its download work through the proxy.
- [ ] `deploy/.env` has mode `600`, and a copy is in your secret store.
- [ ] `FILESENTRY_MAXIMUM_TOTAL_BYTES` fits the disk.
- [ ] The first maintenance report was reviewed, and the mode is still `ReportOnly` until then.
- [ ] A backup was made and restored, following the [backup and restore guide](backup-restore.md).
