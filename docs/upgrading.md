# Upgrading

If you run v1.2.0, v1.2.1, v1.2.2, or v1.2.3, go to [Upgrade from v1.2.x](#upgrade-from-v12x), and with v1.1.0 to
[Upgrade from v1.1.0](#upgrade-from-v110). Everything before these sections is for v1.0.0. After an upgrade from any version
before v1.2.4, also [check the existing files](#check-files-from-older-versions).

This guide moves a v1.0.0 installation to the current version. The database stays in its
volume and is migrated. The files are copied once, by hand, from the host into Docker volumes.

| | v1.0.0 | Current version |
|---|---|---|
| API and scanner | `dotnet run` on the host, port 5029 | Container, port 8080 on `127.0.0.1` |
| Stored files | `data/` in the repository | Volumes `filesentry-temp`, `filesentry-quarantine`, and `filesentry-clean` |
| Database | Volume `postgres-data` | The same volume, with new migrations |
| Secrets | .NET User Secrets or environment variables | `deploy/.env` |
| PostgreSQL and ClamAV ports | Published on `127.0.0.1` | Not published |

Users keep their accounts, passwords, and files. The API is unavailable during the upgrade.
Files that still wait for a scan are scanned afterwards.

Run the commands in Bash, in the root of your existing v1.0.0 checkout. They assume the default
database name and user `filesentry` and the default storage directory `data/`. If you changed
`Storage:RootPath`, use that directory instead of `data`.

## 1. Check the new limits

These limits are new and apply as soon as the new version starts:

| Setting in `deploy/.env` | Default | What to check |
|---|---|---|
| `FILESENTRY_MINIMUM_FREE_BYTES` (`StorageCapacity:MinimumFreeBytes`) | 1 GiB | With less free space, uploads return `507` and scanned files stay in `Scanning`, although `/health/ready` reports healthy. |
| `FILESENTRY_DEFAULT_OWNER_QUOTA_BYTES` (`StorageQuota:DefaultOwnerQuotaBytes`) | 1 GiB | Existing files count. Owners above the limit keep their files, but new uploads return `409`. |
| `FILESENTRY_MAXIMUM_CONCURRENT_UPLOADS_PER_OWNER` (`UploadLimits:MaximumConcurrentPerOwner`) | 5 | Further simultaneous uploads of one owner return `429`. |
| `FILESENTRY_MAXIMUM_UPLOAD_RECEIVE_SECONDS` (`UploadLimits:MaximumReceiveSeconds`) | 300 | An upload that takes longer to arrive returns `408`. |
| `FILESENTRY_MAXIMUM_WAITING_FILES` (`ScanBacklog:MaximumWaitingFiles`) | 1,000 files | Existing files that wait for a scan count. While more are waiting, uploads return `503`, and the API works them off. |

The README explains them under [Storage quotas](../README.md#storage-quotas),
[Storage capacity](../README.md#storage-capacity), and [Scan backlog](../README.md#scan-backlog).

If you lower `ScannerWorker:MaximumAttempts`, files that already used up the new number of attempts fail
finally. This is permanent: a higher number later does not plan them again, and failed-scan retention can
delete them if maintenance runs in `Enforce` mode.

The Docker volumes must be on a filesystem with hard links, such as ext4, XFS, Btrfs, or ZFS. This is
normal for Docker on Linux. Without hard links, clean files end as `ScanFailed` or keep waiting. If the
filesystem cannot flush files and directories (`fsync`), every upload is rejected. File locks (`flock`)
must work too; without them, clean files stay in `Scanning`.

The disk must hold the backup, a second copy of all files, and the minimum free space at the same
time. Compare the size of the files with the free space:

```bash
du -sh data
df -h . "$(docker info --format '{{.DockerRootDir}}')"
```

## 2. Stop v1.0.0 and back up

Stop the API first (Ctrl+C), so that the database and the files match. Then save both outside the
repository:

```bash
mkdir -m 700 ../filesentry-backup
docker compose --env-file deploy/.env -f deploy/docker-compose.yml exec -T postgresql pg_dump --username filesentry --format custom --file /tmp/filesentry.dump filesentry
docker compose --env-file deploy/.env -f deploy/docker-compose.yml cp postgresql:/tmp/filesentry.dump ../filesentry-backup/filesentry.dump
tar --create --gzip --file ../filesentry-backup/filesentry-data.tar.gz data
```

Also save `deploy/.env` and your JWT signing key. The backup contains user data and files that were
not scanned or not found clean, so protect it like the original.

**Do not continue without this backup.** It is the only supported way back to v1.0.0.

Stop the old containers. Never add `--volumes`, which deletes the database.

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml down
```

## 3. Get the new version and add its settings

Check out the new version in the same directory. Git ignores `deploy/.env` and `data/`, so both
stay where they are. Then add the new settings to your existing `deploy/.env`:

```bash
git fetch --tags
git checkout <new-version>
{ echo; grep '^FILESENTRY_' deploy/.env.example; } >> deploy/.env
```

Edit `deploy/.env`:

- Keep `POSTGRES_DB`, `POSTGRES_USER`, and `POSTGRES_PASSWORD`. The existing database still uses
  them; a different password does not change it.
- Set `FILESENTRY_JWT_SIGNING_KEY` to the `Jwt:SigningKey` of v1.0.0, or to a new random value of at
  least 32 bytes. With a new value, users only have to log in again.
- Set `FILESENTRY_SERVICE_ID` to a new GUID and keep it from then on. Set `FILESENTRY_SERVICE_API_KEY`
  to its own random value of at least 32 bytes. Compose always enables this service login.
- Change the limits from step 1 if needed.
- `POSTGRES_PORT` and `CLAMAV_PORT` are no longer used.

Compose passes only the settings in `deploy/docker-compose.yml` to the API. If you changed others,
for example the scanner timeouts, add them in a Compose override file.

Remove `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` before starting the API. It now prevents
startup. For a reverse proxy, [configure trusted proxy addresses](deployment.md#client-ip-addresses-behind-the-proxy)
with `FILESENTRY_TRUSTED_PROXIES` before serving clients.

## 4. Copy the files

The API container runs as the unprivileged user `$APP_UID` (1654), not as the user who ran v1.0.0.
It can use the files only if they belong to that user. This command copies them, compares the
copies with the originals, and sets the ownership and permissions:

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml build
docker compose --env-file deploy/.env -f deploy/docker-compose.yml run --rm --no-deps --user root --entrypoint sh --volume "$PWD/data:/old-data:ro" migrate -c 'set -eu
cd /var/lib/filesentry
for area in quarantine clean; do
  if [ -n "$(ls -A $area)" ]; then echo "The $area volume is not empty." >&2; exit 1; fi
  cp -r --preserve=timestamps /old-data/$area/. $area/
  diff -r /old-data/$area $area
  find $area -type f -exec chmod 600 {} +
  chown -R "$APP_UID:$APP_UID" $area
done'
```

The second command must finish without an error or a reported difference. It does not copy `temp/`,
which holds only unfinished uploads, and it does not change `data/`. If it fails part way, fix the
cause, remove the new storage volumes as shown under [Roll back](#roll-back), and run it again.

## 5. Start the new version

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up --detach --build
docker compose --env-file deploy/.env -f deploy/docker-compose.yml ps --all
```

The `migrate` service updates the database before the API starts and must show `Exited (0)`. It adds one
small table, and it replaces and adds indexes on the files table. Building them, including the one for paging,
blocks writes to that table for a short time that grows with the number of files. Nothing else writes to it
while the API is stopped.

The first start marks the three storage volumes as the storage of this installation, see
[Storage markers](backup-restore.md#storage-markers). If the API stops with the message that none of the listed files
was found, the files are not in the volumes. Nothing was changed. Check step 4, then start again.

## 6. Check the result

1. `http://127.0.0.1:8080/health/ready` reports `Healthy`. Point your clients to the new port.
2. Log in with an existing account, download an older file, and compare its SHA-256 with the
   `sha256` value in its metadata.
3. Storage maintenance first runs 5 minutes after the start. It must find nothing:

   ```bash
   docker compose --env-file deploy/.env -f deploy/docker-compose.yml logs api | grep 'Storage maintenance run'
   ```

   The completed run must end with `Findings=none`. If the last line says `ended incomplete` because the run
   reached its time limit, wait for the next run, which continues an hour later. Bytes that are missing, or that v1.0.0 left
   behind after a crash, are listed there. Keep `FILESENTRY_STORAGE_MAINTENANCE_MODE=ReportOnly`
   until you can explain every finding. The
   [backup and restore guide](backup-restore.md#5-review-the-maintenance-report) describes them.
4. Run the commands from the [preparation](backup-restore.md#preparation) first, if you have not done so in this shell.
   Then check the settings of ClamAV with step 4 of [Upgrade from v1.2.x](#upgrade-from-v12x), and
   [check the files that are already `Clean`](#check-files-from-older-versions).

From now on, back up as described in the [backup and restore guide](backup-restore.md).

Keep `data/` and the v1.0.0 backup until you are sure that you will not go back. Then delete both,
because they still contain user files, also ones that users have deleted since.

## Roll back

Rolling back means restoring the backup from step 2. **Everything that changed after the upgrade is
lost**, including new accounts and files. The security problems that v1.2.1 to v1.2.4 fix are then back too.

Do not start v1.0.0 on the upgraded database instead. It starts without an error, but it cannot undo
the newer migrations, and its `data/` directory no longer matches: files that were uploaded or
scanned after the upgrade exist only in the new volumes, and downloading them fails.

Stop the new version and check out v1.0.0 again. ClamAV keeps its volume, so remove the files with our own signatures
first. v1.0.0 would delete files as infected that these signatures report:

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml stop api
docker compose --env-file deploy/.env -f deploy/docker-compose.yml exec clamav sh -c 'rm /var/lib/clamav/filesentry.*'
docker compose --env-file deploy/.env -f deploy/docker-compose.yml down
git checkout v1.0.0
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up --detach --wait
```

Replace the database with the backup:

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml cp ../filesentry-backup/filesentry.dump postgresql:/tmp/filesentry.dump
docker compose --env-file deploy/.env -f deploy/docker-compose.yml exec -T postgresql dropdb --username filesentry filesentry
docker compose --env-file deploy/.env -f deploy/docker-compose.yml exec -T postgresql createdb --username filesentry filesentry
docker compose --env-file deploy/.env -f deploy/docker-compose.yml exec -T postgresql pg_restore --username filesentry --dbname filesentry --exit-on-error /tmp/filesentry.dump
```

`data/` is unchanged unless you edited or deleted it. In that case, restore it before you start the
API:

```bash
mv data data-replaced
tar --extract --gzip --file ../filesentry-backup/filesentry-data.tar.gz
```

Then start the API as described in the README of v1.0.0. Its User Secrets are still in place.

Before you try the upgrade again, make a new backup and remove the copied files. This deletes only
the new storage volumes, not the database:

```bash
docker volume rm filesentry_filesentry-temp filesentry_filesentry-quarantine filesentry_filesentry-clean
```

## Upgrade from v1.1.0

v1.1.0 already runs in containers. The database, the files, and `deploy/.env` stay where they are, and
the new version uses the same volumes. Users keep their accounts, passwords, and files. The API is
unavailable during the upgrade. Files that wait for a scan, or whose scan was interrupted, are scanned
afterwards.

1. Compare `deploy/.env.example` of both versions. New settings are optional and have a default. The
   [limits](#1-check-the-new-limits) in the table above that v1.1.0 already has did not change.
   New is `FILESENTRY_MAXIMUM_WAITING_FILES`: while more than 1,000 files wait for a scan, uploads return `503`.
   The text below the table explains what happens if you lower `ScannerWorker:MaximumAttempts`.
2. Make a backup as described in the [backup and restore guide](backup-restore.md#back-up), but do not
   start the API again in step 4. Save `deploy/.env` too. **Do not continue without this backup.** It is
   the only supported way back to v1.1.0. If you back up with your own script, change its command afterwards: from
   now on a backup needs the marker of the `temp` volume too.
3. Get the new version, in the same directory:

   ```bash
   git fetch --tags
   git checkout <new-version>
   ```

   If you use a published image, set `FILESENTRY_IMAGE` in `deploy/.env` to the image of the new version. The
   [release notes](release-notes/) list what else changes.
4. Start it. Run the commands from the [preparation](backup-restore.md#preparation) first, if this is a
   new shell. With a published image, `COMPOSE_FILE` must also contain
   `deploy/docker-compose.published.yml`.

   ```bash
   docker compose up --detach --build
   docker compose ps --all
   ```

   The `migrate` service must show `Exited (0)`.
   The first start marks the three storage volumes as the storage of this installation, see
   [Storage markers](backup-restore.md#storage-markers). If the API stops with the message that none of the listed files
   was found, a wrong or empty volume is mounted. Nothing was changed. Stop it, mount the right volume, and start again.
5. [Check the result](#6-check-the-result). An interrupted scan starts again after at most 3 minutes.

To roll back, restore the backup from step 2 with v1.1.0, into empty volumes, as described under
[Replace an existing installation](backup-restore.md#replace-an-existing-installation). Set
`FILESENTRY_IMAGE` back to v1.1.0 if you use a published image. **Everything that changed after the
upgrade is lost.** v1.1.0 does not know the markers of the newer version and does not check the volumes. If it finds
one, it reports it as `UnexpectedEntry` and never removes it. Do not start v1.1.0 on the upgraded database: it cannot undo newer migrations, and this
is not supported. The security problems that v1.2.1 to v1.2.4 fix are then back too.

## Upgrade from v1.2.x

v1.2.1, v1.2.2, v1.2.3, and v1.2.4 each fix a security problem of the scan. The release notes of [v1.2.1](release-notes/v1.2.1.md),
[v1.2.2](release-notes/v1.2.2.md), [v1.2.3](release-notes/v1.2.3.md), and [v1.2.4](release-notes/v1.2.4.md) describe them. These steps are the
same for v1.2.0, v1.2.1, v1.2.2, and v1.2.3. The database does not change, and the existing volumes stay as they are. Compose creates one new volume,
`clamav-temp`, for the temporary files of ClamAV. It needs no backup.

**The new Compose file and the new image are both necessary.** The Compose file contains the settings and rules of ClamAV and the new volume. The image
contains the stricter check of DOCX files and the check of the free disk space. This is what each part of v1.2.4 does alone, if you come from v1.2.3:

- **Only the new image:** the API measures the disk of the quarantine and says in its log that `ClamAV:TemporaryDirectory is not set`. This protects you only
  if ClamAV writes to the same disk. That is so in a normal installation in which Docker keeps everything on one disk.
- **Only the new Compose file:** it only moves the temporary files. A full disk can still lead to a wrong `Clean`.

1. Make a [backup](backup-restore.md#back-up). If you come from v1.2.3, also look now whether ClamAV had too little disk space, because the log of the
   old container is gone after step 3. The section about the [existing files](#check-files-from-older-versions) has the command and explains
   its result.
2. Get the new version in the same directory. With a published image, also set `FILESENTRY_IMAGE` in `deploy/.env` to v1.2.4.

   ```bash
   git fetch --tags
   git checkout v1.2.4
   ```

3. Start it. Run the commands from the [preparation](backup-restore.md#preparation) first, if this is a new shell.
   Stop the old API first, because v1.2.0 does not understand the new reports of ClamAV and would delete such files as infected.
   ClamAV starts again, which takes about a minute. With a published image, `COMPOSE_FILE` must also contain
   `deploy/docker-compose.published.yml`.

   ```bash
   docker compose stop api
   docker compose up --detach --build
   ```

4. Check that ClamAV uses the settings and the signatures. This must print five lines, then a size between
   418,381,824 and 419,430,399 bytes, and then the number of lines in each of our five files: 4 in `filesentry.cdb`,
   1 in `.cfg`, 139 in `.ftm`, 10 in `.ldb`, and 1 in `.ndb`:

   ```bash
   docker compose exec clamav grep -E '^((AlertExceedsMax|DisableCache) yes|(MaxFileSize|PCREMaxFileSize|MaxHTMLNormalize) 400M)$' /etc/clamav/clamd.conf | sort --unique
   docker compose exec clamav grep '^MaxScanSize' /etc/clamav/clamd.conf
   docker compose exec clamav sh -c 'grep -c "" /var/lib/clamav/filesentry.*'
   ```

   Then check that the new image runs, and that ClamAV and the API use the new volume. This must print `FileSentry.Api/1.2.4`, then
   `TemporaryDirectory /var/lib/clamav-temp`, and then a line of the API that names `/var/lib/clamav-temp` and the free space:

   ```bash
   docker compose exec api grep -o -m 1 'FileSentry.Api/[0-9.]*' FileSentry.Api.deps.json
   docker compose exec clamav grep '^TemporaryDirectory' /etc/clamav/clamd.conf
   docker compose logs api | grep 'temporary files of ClamAV is measured' | tail -n 1
   ```

   If the first line has another version, the old image still runs, and a full disk can still lead to a wrong `Clean`. Check `FILESENTRY_IMAGE` in
   `deploy/.env` and repeat step 3.

5. [Check the files that are already `Clean`](#check-files-from-older-versions).

If you run your own ClamAV, set the same values there and put these five files from `/var/lib/clamav` of our container into its signature
directory. Use ClamAV 1.4: `filesentry.cfg` has no effect in other versions, and ClamAV then still searches web pages only in a simplified
form. ClamAV must also have its official signatures, `main` and `daily`: with only our files it would start and find no malware. Leave
`MaxRecursion` at 17, the default of ClamAV. Choose your own `MaxScanSize` a little below 400 MB, and do not tell it to anybody. Also give the API access to the `TemporaryDirectory` of your ClamAV, see
[Space for the temporary files of ClamAV](deployment.md#space-for-the-temporary-files-of-clamav).

**Versions after v1.2.4 test ClamAV.** With an older Compose file, or with your own ClamAV without `AlertExceedsMax`, `DisableCache`, or one of the five files,
the API starts, but every file waits and none becomes `Clean`. The same happens with a version of ClamAV other than 1.4, because `filesentry.cfg` has no effect there.
The log then says what is wrong. The test does not notice every wrong setting. See [ClamAV failed its self-test](deployment.md#clamav-failed-its-self-test)
and, for your own ClamAV, also [Self-tests in the log of ClamAV](deployment.md#self-tests-in-the-log-of-clamav).

There should be no reason to go back to v1.2.1, v1.2.2, or v1.2.3, because their problems are then back. If you do it anyway, start it with the
same volumes. An older version does not use `clamav-temp`, and the volume can stay. Before you go back to v1.2.0, run the following commands,
because it would delete files as infected that these signatures report. Then start v1.2.0 with the same volumes. With an older version, its
problems are back too, so [check the files](#check-files-from-older-versions) again that became `Clean` in that time.

```bash
docker compose stop api
docker compose exec clamav sh -c 'rm /var/lib/clamav/filesentry.*'
```

### Check files from older versions

Files that became `Clean` with an older version are not checked again by themselves. Which files need a check:

- **Files from before v1.2.3: always. Do this also if you did it for v1.2.1 or v1.2.2,** because the check of v1.2.1 could miss a file with the
  same MD5 as a harmless one, and both skipped content that v1.2.3 finds.
- **Files that v1.2.3 scanned, or that you checked with its guide: if the disk was almost full at any time since then, or if you do not know.** ClamAV can
  then have answered `OK` without a complete scan. The first check is enough for them. This command prints lines if ClamAV had such an error. No lines
  prove nothing, because the log is often shorter than that time, and Docker may not be able to write to a full disk. It only
  sees the time before the upgrade if you run it before, because the new container has a new log:

  ```bash
  docker compose logs clamav | grep --fixed-strings 'write error' | tail -n 3
  ```

There are two checks, one with ClamAV and one with FileSentry itself. **Run both** for files from before v1.2.3: each finds files that the other one
misses. They change nothing. They need the new version, so do this after the upgrade.

The API checks the structure of a waiting file again before it releases it. But it does not scan a file again whose scan had already finished
before the upgrade, and which still waits for its release, for example because the disk was full. So start with the checks when this prints 0:

```bash
docker compose exec -T postgresql sh -c 'psql -U "$POSTGRES_USER" "$POSTGRES_DB"' <<< \
  "SELECT COUNT(*) FROM \"FileRecords\" WHERE \"Status\" = 'Scanning';"
```

If it prints another number, repeat it a few minutes later. If it does not change, look for the reason in the log of the API.

Users can download the files until you have finished. If strangers can upload files, stop the API until then: run
`docker compose stop api` before the checks, and `docker compose up --detach` after them.

**1. Scan the files with ClamAV.** Run the commands from the [preparation](backup-restore.md#preparation) first, if this is a new shell. If your
project has another name than `filesentry`, replace the first `filesentry` in the volume name with it, here and in step 4. The scan needs
about 1 GB of memory in addition to the running services. Loading takes about half a minute. A normal DOCX then takes up to about a second, so
many thousands of files can take hours. The ClamAV service loads its signatures again soon afterwards.

```bash
docker compose run --rm --no-deps --volume filesentry_filesentry-clean:/scan:ro clamav \
  clamscan --recursive --infected --disable-cache=yes --alert-exceeds-max=yes \
  --max-scansize=399M --max-filesize=400M --pcre-max-filesize=400M --max-htmlnormalize=400M /scan
```

**First look at the summary at the end.** An empty list means something only if all of this is true:

- `Known viruses` is in the millions. Otherwise the signatures of ClamAV are missing.
- `Scanned files` is not 0. Otherwise the volume name is wrong, or no file is stored.
- There is no line `Total errors`. Otherwise some files were not checked.
- There is no line with `write error` or `Can't create temporary` above the summary. Otherwise ClamAV could not write its temporary files, and did not
  see everything.

Without a summary, the scan was interrupted, and its result says nothing about the other files. If the output has the line `STOPPED: too little disk space for
the temporary files of ClamAV`, less than 1 GiB or 20,000 inodes were free, before or during the check, or the container could not write a small test file there, for example because the
volume became read-only. The container then stops the command, because ClamAV itself does not report every such problem. Make at least 2 GB of space, or
repair the disk, and run it again. Another reason can be too little memory.

The command lists only files with a problem:

- `Heuristics.Limits.Exceeded...`: ClamAV cannot scan the file completely, or it would skip a part of it. It can be harmless, but nobody
  knows. A new upload of it would end as `ScanFailed`.
- Any other name is a detection. Treat the file as malware.

**2. Check the documents with FileSentry.** ClamAV cannot see every DOCX that was prepared to hide something from it. This command checks the
files with the rules for new uploads. It takes a few seconds for a thousand normal files:

```bash
docker compose run --rm --no-deps migrate --check-documents
```

If the command prints log messages and does not end, the image is older than v1.2.3. Press Ctrl+C, repeat steps 2 to 4 of the upgrade, and run it
again. An image of v1.2.3 runs this command too, so only the version in step 4 shows whether the new image is used.

The last lines must show the number of checked files, and 0 `Files that could not be checked`. `Checked files` is 0 if no file is stored, or if
Compose uses another project name. `not readable` says nothing about the file itself: look for a problem of the disk or the permissions, and run
the command again.

The command lists every file that would be rejected now as `not a valid document`. Such a file was damaged or changed on purpose, an unusual
program wrote it, or it has 400 MB or more of unpacked content. Treat it like a file that ClamAV cannot scan completely. A name with
`quarantine/` in front is not released, and the API does not release it later either.

Both checks have the same [remaining limits](release-notes/v1.2.4.md#the-fix) as the check of new files, so an empty list is no proof that
all files are safe. They also cannot see files that their owners have deleted, although somebody may have downloaded them before.

**3. Find the owner and the downloads.** The first 32 characters of the listed name, without `clean/`, are the ID of the file. The second
query shows whether and when it was downloaded:

```bash
docker compose exec -T postgresql sh -c 'psql -U "$POSTGRES_USER" "$POSTGRES_DB"' <<< \
  "SELECT \"OwnerId\", \"OriginalFileName\", \"CreatedAtUtc\" FROM \"FileRecords\" WHERE \"Id\" = '<ID>';
   SELECT \"OccurredAtUtc\", \"ActorUserId\" FROM \"AuditEvents\" WHERE \"FileRecordId\" = '<ID>' AND \"EventType\" = 'FileDownloaded';"
```

If it was downloaded, warn the people who have a copy. FileSentry cannot take it back. Check the computers on which a detected file was opened.

**4. Block the file.** Its owner can delete it as usual. If you do not want to wait for that, remove its content. **This cannot be undone:**

```bash
docker compose run --rm --no-deps --volume filesentry_filesentry-clean:/scan clamav rm /scan/<listed name without clean/>
```

A download then fails with `FILE_CONTENT_UNAVAILABLE`. The entry stays in the list of the owner, and maintenance reports it as `MissingBytes`,
until the owner deletes it.

**5. Remember the backups.** Backups from before the check still contain the file. After you restore one of them, repeat the check.

## How this is tested

[`scripts/test-upgrade.sh`](../scripts/test-upgrade.sh) runs these steps with real data in a separate,
disposable Compose project: it creates accounts and files with v1.0.0, upgrades, compares every
SHA-256, requires `Findings=none`, and rolls back.
[`scripts/test-upgrade-from-v1.1.sh`](../scripts/test-upgrade-from-v1.1.sh) does the same with the
published image of v1.1.0 and files of two owners in every state. Both run weekly and for changes that
affect upgrades. [`scripts/test-clean-install.sh`](../scripts/test-clean-install.sh) tests a new installation
in every pull request.
