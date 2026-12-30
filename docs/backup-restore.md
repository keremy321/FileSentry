# Backup and Restore Guide

This guide backs up and restores a FileSentry installation that runs with
`deploy/docker-compose.yml`. The commands are for Bash on the Linux host. Do not run them in
PowerShell: older versions damage binary files when they redirect output.

See the [deployment guide](deployment.md) for everything else about running FileSentry.

## What belongs in a backup

| Data | Where | In the backup? |
|---|---|---|
| Users, file records, scan results, audit events | PostgreSQL, volume `postgres-data` | Yes, as `database.dump` |
| Scanned files | volume `filesentry-clean` | Yes, in `files.tar` |
| Files that wait for a scan or whose scan failed | volume `filesentry-quarantine` | Yes, in `files.tar` |
| Unfinished uploads | `*.tmp` in volume `filesentry-temp` | No. They were never accepted |
| Storage markers | `.filesentry-storage` in each of the three volumes `filesentry-temp`, `filesentry-quarantine`, and `filesentry-clean` | Yes. Without them the restored API does not start |
| Virus signatures | volume `clamav-signatures` | No. ClamAV downloads them again |
| Temporary files of ClamAV | volume `clamav-temp` | No. They are only needed during a scan |
| `deploy/.env` with all passwords and keys | host | **No. Keep it separately**, see below |
| Your Compose override, proxy configuration, TLS key | host | **No. Keep them separately** |

Keep `deploy/.env` in a password manager or secret store, not next to the backup. A restore needs
it:

- `FILESENTRY_SERVICE_ID` must be the same as before. The files of the service belong to this ID.
  With another ID the service cannot see them any more.
- The JWT signing key, the service API key, and the database password may be new. A new signing key
  only means that users must log in again.

### Protect the backup

A backup is as sensitive as the running system. It contains:

- files that were not scanned yet or whose scan failed. **They can be malicious.** Never open or
  unpack them on a workstation;
- personal data: uploaded files, email addresses, file names, and audit events;
- the password hashes of all users.

Encrypt every backup, store it on another machine, limit who can read it, and delete it when its
retention period ends. Encryption also stops a virus scanner on the backup server from changing
`files.tar`.

A file that a user deletes stays in older backups until those are deleted. After a restore it is
back, so repeat the deletions that were made after the backup.

## Why the database and the files must match

The database decides which files exist, who owns them, and whether they are clean. A database backup
and a file backup from different times do not fit together:

| Situation | What happens |
|---|---|
| The database is **newer** than the files | Records exist, but their files are missing. Downloads fail with `FILE_CONTENT_UNAVAILABLE`, and files waiting for a scan end as `ScanFailed`. The missing files still count toward the owner's quota. Files that were already deleted can be back on disk; nobody can download them. |
| The files are **newer** than the database | Files exist that no record knows. Nobody can download them, and they look like leftovers. **Storage maintenance in `Enforce` mode deletes them.** Files that were deleted or moved after the database backup cause the missing files described above. |

FileSentry never repairs such differences. The simplest way to avoid them is to stop the API during
the backup. Uploads, downloads, deletions, scans, and storage maintenance all run in the API
process, so nothing changes while it is stopped. PostgreSQL keeps running for the dump.

## Storage markers

Since v1.2.0, the database holds a random ID of the installation, and each storage volume holds a small file
`.filesentry-storage` with the same ID. The API does not start if they do not match, so a wrong or empty volume
is noticed. The backup below contains the ID and all three markers, so a restore of both parts starts normally.

- A backup from before v1.2.0 has neither the ID nor the markers. The first start creates them, as after an
  upgrade.
- A backup of v1.2.0 needs the marker in `temp` too. The command of older guides saved only `quarantine` and
  `clean`. With such a backup the API reports that `Temp` does not belong to this installation. After all files
  matched in [step 4 of the restore](#4-check-the-files-and-start-the-api), accept the empty `temp` volume as
  described under [Accept storage](#accept-storage).
- **The markers do not notice a database and files from two different backups of the same installation**,
  because both have the same ID. Only the comparison below and the report of storage maintenance show this.

## Preparation

Run these commands in the repository directory, in every new shell:

```bash
export COMPOSE_ENV_FILES=deploy/.env
export COMPOSE_FILE=deploy/docker-compose.yml
```

If you use an override file, as described in the deployment guide, add it after a colon:
`COMPOSE_FILE=deploy/docker-compose.yml:deploy/docker-compose.production.yml`.

## Back up

The API is unavailable until step 4. If a command fails, start the API again, delete this backup,
and keep the older ones.

1. Create a private directory. Replace the path. It should be on another disk, because a large
   backup on the same disk can use up the free space that uploads need.

   ```bash
   umask 077
   backup="/path/to/backups/$(date -u +%Y%m%dT%H%M%SZ)"
   mkdir -p "$backup"
   ```

2. Stop the API. Running uploads and downloads are cut off.

   ```bash
   docker compose stop api
   ```

3. Save the database, the files, and the FileSentry version.

   ```bash
   docker compose exec -T postgresql \
     sh -c 'pg_dump --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --format custom' \
     > "$backup/database.dump"

   docker compose run --rm --no-deps -T --entrypoint tar api \
     --create --directory /var/lib/filesentry --exclude='*.tmp' quarantine clean temp \
     > "$backup/files.tar"

   git rev-parse HEAD > "$backup/version.txt"
   ```

4. Start the API again.

   ```bash
   docker compose up --detach
   curl --fail --silent --retry 10 --retry-delay 3 --retry-all-errors \
     http://127.0.0.1:8080/health/ready
   ```

   Use `up`, not `start`: `start` refuses to start the API if the finished `migrate` container was
   removed in the meantime.

5. Check that both files are readable, and create checksums. The backup is good only if the last
   line says `Backup complete`.

   ```bash
   docker compose exec -T postgresql pg_restore --list < "$backup/database.dump" > /dev/null \
     && tar --list --file "$backup/files.tar" > /dev/null \
     && (cd "$backup" && sha256sum database.dump files.tar version.txt > SHA256SUMS) \
     && echo "Backup complete: $backup"
   ```

6. Encrypt the directory with the tool you normally use, copy it to another machine, and remove the
   unencrypted copy.

`database.dump`, `files.tar`, `version.txt`, and `SHA256SUMS` belong together. Never combine files
from two backups.

## Restore

Always restore the database and the files from the same backup, into empty volumes, and in this
order: database, files, check, API.

### 1. Prepare the host

1. Check out the version from `version.txt`, and check the backup:

   ```bash
   backup="/path/to/backups/<backup-directory>"
   (cd "$backup" && sha256sum --check SHA256SUMS)
   git checkout "$(cat "$backup/version.txt")"
   ```

   An older FileSentry version than the one in `version.txt` may not work with the restored
   database. Upgrade only after the restore is finished.

2. Put your saved configuration back into `deploy/.env`, and allow only its owner to read it:

   ```bash
   chmod 600 deploy/.env
   ```

3. **Set these values in `deploy/.env`, even if the old installation used others:**

   ```text
   FILESENTRY_STORAGE_MAINTENANCE_MODE=ReportOnly
   FILESENTRY_SCAN_FAILED_RETENTION_DAYS=0
   FILESENTRY_DELETED_RECORD_RETENTION_DAYS=0
   ```

   [Step 5](#5-review-the-maintenance-report) explains why. Run the commands from
   [Preparation](#preparation), and check the values that Compose really uses, because an override
   file can change them:

   ```bash
   docker compose config | grep StorageMaintenance__
   ```

   Do not run `docker compose config` without the filter where others can see the output. It prints
   all secrets.

4. Make sure that no volumes exist yet. This must list nothing:

   ```bash
   docker volume ls --filter label=com.docker.compose.project=filesentry
   ```

   If it lists volumes, an installation already exists here. See
   [Replace an existing installation](#replace-an-existing-installation).

### 2. Restore the database

Build the image, start only PostgreSQL, and load the dump. PostgreSQL creates an empty database with
the user and password from `deploy/.env`.

```bash
docker compose build
docker compose up --detach --wait postgresql
docker compose exec -T postgresql \
  sh -c 'pg_restore --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --no-owner --single-transaction' \
  < "$backup/database.dump"
```

The dump is loaded completely or not at all. If the database already contains FileSentry tables, the
command fails and changes nothing.

### 3. Restore the files

```bash
docker compose run --rm --no-deps -T --entrypoint tar api \
  --extract --preserve-permissions --keep-old-files --directory /var/lib/filesentry \
  < "$backup/files.tar"
```

This runs as the application user, so the files get the right owner. It fails if a file already
exists.

### 4. Check the files and start the API

Compare every restored file with the SHA-256 in the database, before the API can change anything:

```bash
docker compose exec -T postgresql \
  sh -c 'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --no-align --tuples-only' \
  > "$backup/expected.sha256" <<'SQL'
SELECT "Sha256" || '  ' || lower("StorageState") || '/' || "StorageName"
FROM "FileRecords"
WHERE "StorageState" IN ('Quarantine', 'Clean');
SQL
wc -l "$backup/expected.sha256"
docker compose run --rm --no-deps -T --workdir /var/lib/filesentry --entrypoint sha256sum api \
  --check --quiet - < "$backup/expected.sha256" && echo "All files match"
```

`wc` shows the number of files. If it is `0`, the backup has no files, and `sha256sum` reports that
it found no checksum lines. If files are missing or do not match, stop here and use another backup.

Then start everything:

```bash
docker compose up --detach
docker compose ps --all
```

The `migrate` service must show `Exited (0)`. The first start of ClamAV downloads its signatures and
can take several minutes. Wait until this succeeds:

```bash
curl --fail http://127.0.0.1:8080/health/ready
```

Log in, download a clean file, and compare its SHA-256 with the `sha256` value in its metadata:

```bash
curl --fail --header "X-Api-Key: <service-api-key>" \
  http://127.0.0.1:8080/api/v1/files/<file-id>
curl --fail --header "X-Api-Key: <service-api-key>" --output restored-file \
  http://127.0.0.1:8080/api/v1/files/<file-id>/download
sha256sum restored-file
```

To test with a user account, send `Authorization: Bearer <access-token>` instead of the API key.

If you made the backup before you checked the files from versions before v1.2.4, also [check its files](upgrading.md#check-files-from-older-versions).

### 5. Review the maintenance report

Storage maintenance compares the database with the files. In `ReportOnly` it only writes a report to
the log. In `Enforce` it deletes files that no record knows. After a wrong restore those can be real
user files, and the restored files keep their old dates, so the usual one-hour grace period does not
protect them. The limit on deletions per run (100 by default) stops only large mismatches. Retention
would delete failed scans and old records too. **Therefore keep `ReportOnly` and both retention
values at `0` until you have reviewed a report.**

The first report is written 5 minutes after the API starts:

```bash
docker compose logs api | grep "Storage maintenance"
```

A run that reaches its time limit, 30 minutes by default, says `ended incomplete`, and the next one continues
an hour later. Such a line is no result yet, so wait for the line with `completed`. With very many files you can
set `FILESENTRY_STORAGE_MAINTENANCE_MAXIMUM_RUN_MINUTES` to a higher value before the start. The line also
says `ended incomplete` if a part could not be checked, for example because of wrong permissions. The lines before it
then name the reason.

A good restore ends with `Findings=none`. Otherwise the line lists the findings with their counts:

| Finding | Meaning after a restore |
|---|---|
| `MissingBytes` | A record has no file. The files are older than the database, or incomplete |
| `OrphanedFile` | A file has no record. The files are newer than the database, or there are leftovers of failed uploads. `Enforce` would delete them |
| `DeletedRecordFile` | A file belongs to a deleted record. `Enforce` would delete it |
| `InterruptedPromotion` | A second copy of a file (`.promoting`), left when the API was stopped while it finished a scan. `Enforce` deletes it only if the file itself is complete. If the file itself is missing or damaged, this can be the last good copy, so never delete it by hand without checking the file first |
| `MisplacedCopy`, `UnpromotedCopy`, `DuplicateCopy` | A file is in the wrong directory or in both. The two parts are from different times |
| `SizeMismatch`, `ContentMismatch`, `UnverifiableEntry`, `UnverifiableRoot`, `UnexpectedEntry` | Damaged files, wrong permissions, or foreign files in the volumes |
| `CircuitOpen` | More unknown files than one run may delete. Almost certainly a wrong backup or volume |

If there are findings you cannot explain, leave `ReportOnly` on and compare the backup dates. A few
`OrphanedFile` entries can be normal if the old installation reported them as well. Only when the
report is clean or explained, change the values in `deploy/.env` back, if you used `Enforce` or
retention before, and run `docker compose up --detach`.

### Replace an existing installation

Do not restore over existing data. If the old data still exists, restore next to it. Another project
name gives you new, empty volumes and leaves the old ones untouched:

```bash
docker compose down
export COMPOSE_PROJECT_NAME=filesentry-restored
```

Then restore as above, and use the new name in the volume check of step 1. From now on, set
`COMPOSE_PROJECT_NAME` in every shell in which you use Compose; without it, Compose starts the old
installation. Delete the old volumes only when the restored installation has been checked.

## Move to a new server

Make a [backup](#back-up), but do not start the API again, and [restore](#restore) it on the new server. The backup
contains the ID and the markers, so the new installation starts normally. Never let both installations run:
they have the same ID, so nothing notices if their volumes or databases are mixed later.

## Move a volume to another disk

Copy the volume completely, also the hidden marker, and keep the old one until the end. The example moves
`filesentry-clean`. The new volume uses a directory on another disk, which must be empty:

```bash
docker compose stop api
docker volume create --opt type=none --opt o=bind --opt device=/path/on/new/disk filesentry-clean-moved
docker run --rm --user root \
  --volume filesentry_filesentry-clean:/from:ro --volume filesentry-clean-moved:/to \
  --entrypoint cp "$(docker inspect --format '{{.Config.Image}}' "$(docker compose ps --all --quiet api)")" \
  -a /from/. /to/
```

Add the new volume to your Compose override file, and start again:

```yaml
volumes:
  filesentry-clean:
    name: filesentry-clean-moved
    external: true
```

```bash
docker compose up --detach
```

If the API reports that `Clean` does not belong to this installation, the copy is not complete, or Compose does not
use the new volume. Repeat the copy. **Do not accept the storage with the command below**, because files could be
missing too. Compare the files as in [step 4 of the restore](#4-check-the-files-and-start-the-api), and delete the old
volume only when they match.

## A volume is lost

The API does not start, or it answers with `503 STORAGE_NOT_VERIFIED`, and its log names a storage area that does not
belong to this installation. Nothing was changed or deleted. Go through these steps in this order:

1. **Look for the volume.** Often it still exists and only another one is mounted, for example because of another
   project name or a missing override file. `docker volume ls` lists all volumes, and `docker compose config --volumes`
   the ones that Compose uses. Mount the right one and start again.
2. **Restore a backup**, database and files together, if the volume does not exist any more.
3. Only if there is no usable backup either, continue without the files: [accept the storage](#accept-storage).

### Accept storage

`--accept-storage` is a one-time command of the FileSentry image. It writes the markers of this installation
into volumes that do not have them, and one audit event. It deletes, moves, and changes no file and no file record.

1. Set the values of [step 3 of the restore](#1-prepare-the-host) in `deploy/.env`, so that maintenance only
   reports. The command refuses `Enforce`.
2. Stop the API, also if it does not run at the moment.

   ```bash
   docker compose stop api
   ```

   The command refuses to run next to an API, but it only sees an API that is connected to the database. Docker
   restarts an API that refused to start again and again. Between two attempts the command can run, and the next attempt
   then starts with the storage you accepted, before you checked it. An API that just lost its database
   connection is not seen either. It can continue uploads and downloads for up to about 20 seconds, and a file that it
   accepts in that time can be missing afterwards. Then it stops all file operations until it is restarted.

3. Show the differences. This changes nothing.

   ```bash
   docker compose run --rm migrate --accept-storage
   ```

   The command shows for each area whether its marker matches, whether files that the database lists were found, and
   how many files the database lists in total. It ends with a code. Check that it is the right database, and that the
   areas it wants to mark are the ones you expect. An area with the marker of **another installation** is almost
   certainly the wrong volume.

4. Accept them with this code. It works once. Another installation or other volumes have another code.

   ```bash
   docker compose run --rm migrate --accept-storage <code>
   ```

   If the command stops in the middle, run it again from step 3. Without any differences it says that there is nothing
   to accept.

5. Start the API, and [review the maintenance report](#5-review-the-maintenance-report).

   ```bash
   docker compose up --detach
   ```

The records of lost files stay. Maintenance reports them as `MissingBytes`, downloads fail with
`FILE_CONTENT_UNAVAILABLE`, files that waited for a scan end as `ScanFailed`, and all of them still count toward the
quota until their owners delete them. Files that no record knows are reported as `OrphanedFile`. Do not use `Enforce`
before you know where they come from, because it deletes them.

## Practise the restore

A backup that was never restored is not reliable. Practise regularly, and after each upgrade,
on another machine. You can also do it next to the running installation, if there is enough memory
for a second one. Do not stop the old one then. Use a separate clone of the repository with its own
`deploy/.env`, so that the checkout of the running installation does not change. Set another project
name and another port before you start, and use them in the volume check and the `curl` commands:

```bash
export COMPOSE_PROJECT_NAME=filesentry-practice
export FILESENTRY_API_PORT=18080
```

Remove the copy afterwards:

```bash
echo "$COMPOSE_PROJECT_NAME"   # must be the name of the copy
docker compose down --volumes
```

`--volumes` permanently deletes all data of the project that is named there.

Both installations use the image name `filesentry-api:local`, so building the copy replaced the
image of the running installation. Build it again before you use Compose there, or its next
`docker compose up` can start the version of the copy. In a new shell, in the repository directory
of the running installation, run the commands from [Preparation](#preparation) and then:

```bash
docker compose build
```

### How this is tested

[`scripts/test-backup-restore.sh`](../scripts/test-backup-restore.sh) runs the backup and the restore in
a separate, disposable Compose project. It uses new passwords and keys, compares every SHA-256, and
requires `Findings=none`. [`scripts/test-storage-identity.sh`](../scripts/test-storage-identity.sh) starts an
installation with wrong, swapped, incompletely copied, moved, and lost volumes, and with a database that is older than
the files. Both run weekly and for changes that affect upgrades.

### Recorded test by hand

On 2026-12-23, an installation built from commit `e818d2d` was backed up and restored on Linux with
Docker Compose, by running the commands of this guide. The restore used another project name, empty
volumes, and a new database password, signing key, and API key.

| Check | Result |
|---|---|
| Content of the backup | 3 clean files, 1 file waiting for a scan, 1 file with a failed scan, 1 deleted record; 2 owners |
| Files compared with the SHA-256 in the database before the API started | All 5 match |
| Download of a restored clean file of exactly 10 MiB as the service | SHA-256 correct |
| Login with the old password and download of the user's clean file | SHA-256 correct |
| The two quarantined files after the restore | Scanned, both `Clean` |
| First maintenance report in `ReportOnly` | `Findings=none` |

The first run showed that `docker compose start api` can fail in step 4 of the backup. The guide now
uses `docker compose up --detach`, and the backup was repeated with it.
