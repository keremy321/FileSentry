# Architecture

## System shape

FileSentry is a .NET 10 modular monolith. One ASP.NET Core process hosts the HTTP
API and the durable scanner `BackgroundService`. PostgreSQL is the workflow source
of truth; local storage holds bytes under generated names; ClamAV scans streamed
content over TCP.

```mermaid
flowchart LR
    Client[JWT user or API-key service] --> API
    subgraph Compose[Private Compose network]
        API[ASP.NET Core API + scanner BackgroundService]
        Migrate[One-shot migration service]
        DB[(PostgreSQL 17)]
        Storage[(Persistent temp / quarantine / clean volumes)]
        ClamAV[ClamAV clamd]
        API --> DB
        API --> Storage
        API -->|INSTREAM bytes| ClamAV
        Migrate --> DB
    end
```

The worker runs in the same non-root deployable image and process as the API. The
migration service uses that image with a finite `--migrate` command before API
startup. Only the API port is published; PostgreSQL and ClamAV stay internal.

This is Full, the only mode that exists today. A second mode is [planned](#lite-mode-planned).

## Component responsibilities

### HTTP API

- registers users and issues short-lived JWT access tokens;
- authenticates one externally configured service identity for owner-scoped file
  operations without granting authentication-management or administrative access;
- streams a single authenticated multipart upload while enforcing the actual
  10 MiB limit and calculating SHA-256;
- verifies allowed extensions against server-detected PDF, PNG, JPEG, or valid Word
  Open XML DOCX content;
- enforces the owner's storage quota inside the ingestion transaction: a
  transaction-scoped advisory lock keyed by owner serializes that owner's quota
  decisions, then retained usage is summed before the record is inserted;
- reserves disk space for each upload before reading its body and enforces the optional
  total storage cap (see [Storage capacity](#storage-capacity));
- creates a durable `PendingScan` record only when bytes and metadata can be
  committed safely (see [Ingestion and storage coordination](#ingestion-and-storage-coordination));
- returns only owner-scoped metadata and streams only owner-scoped `Clean` bytes;
- coordinates deletion with current scanner state and audit persistence.

### PostgreSQL

PostgreSQL contains Identity users, `FileRecord`, `ScanAttempt`, and `AuditEvent`
rows. File status, ownership, retry timing, active scan claims, and storage state are
database decisions. A file appearing in a directory never makes it downloadable by
itself.

### Scanner worker

The worker claims eligible jobs with PostgreSQL row locks, persists `Scanning` and
attempt state, sends the quarantine stream through ClamAV `INSTREAM`, and classifies
the complete response. Clean files are [promoted](#promotion-to-clean-storage), infected
bytes are deleted, and inconclusive results fail closed. Retries are bounded and stale claims are
recoverable after process termination. Files are claimed only
[while ClamAV answers](#waiting-for-clamav).

### Storage

`Storage:RootPath` resolves to a fixed trusted root outside the web root. At startup
the application creates:

```text
data/
|-- temp/
|-- quarantine/
`-- clean/
```

Paths combine those roots only with generated names. Original filenames are safe
display/download metadata. Storage is not exposed by static-file middleware.

### Storage identity

A wrong or empty volume must never look like the storage of this installation. The table `StorageIdentities`
holds one row with a random installation ID, and each area holds the file `.filesentry-storage` with the
format version, the name of the area, and the same ID. `StorageIdentityStartup` compares them after the
configuration is validated and before anything else uses storage. `StorageIdentityPolicy` decides for each area:

| ID in the database | Marker | Stored files | Result |
|---|---|---|---|
| Cannot be read | any | not asked | Uncertain |
| any | Cannot be read, a link, not a regular file, or invalid | not asked | Uncertain |
| any | Of another installation or another area | not asked | Mismatch |
| None | Any valid marker | not asked | Mismatch, because the ID is always stored first |
| Stored | Matches | not asked | Start |
| Stored, all markers were created once | Missing | not asked | Mismatch |
| None, or creation not finished | Missing | The database lists none for this area, or one was found | Create the marker |
| None, or creation not finished | Missing | Some are listed, and none was found | Mismatch |
| None, or creation not finished | Missing | One could not be checked, and none was found | Uncertain |

The API starts only if no area is a mismatch or uncertain. Both stop the start, with different messages that
name the area but no path or ID. A refused start changes nothing. Only the first start looks for stored files: at
most 500 records of each area in the order of their random IDs, until one file is found. The database lists no temp
files, so a wrong `temp` volume without a marker cannot be noticed at the first start.

**First start.** Under a PostgreSQL advisory lock, so that several API processes do this one after the other:

1. check all areas;
2. commit the ID;
3. create the missing markers. Each is written and flushed without a name, then gets its name in one step that never
   replaces anything, then the directory is flushed. Without hard links or unnamed files, a temporary file is renamed;
4. read all markers again;
5. commit `MarkersCreatedAtUtc`.

| Crash after step | What is left | Next start |
|---|---|---|
| 1 | Nothing | Starts from the beginning |
| 2 | The ID without markers | Same check, also for stored files, then creates the markers |
| 3, partly | The ID and complete markers in some areas | Creates the others |
| 3 or 4 | The ID and all markers | Commits step 5 |
| 5 | Everything | Normal start |

**While the API runs,** `StorageIdentityGate` reads all three markers again:

- before an upload is received, and after its bytes went to quarantine, directly before its commit;
- before a download opens its file, and before a delete removes bytes;
- before each step of the worker, after a claim, before a promotion, and before it removes the original;
- before a maintenance run, before each of its passes, and before each removal.

There is no stored result that could become old, and work continues once the markers match again. The worker asks
again after its usual delay of at most 10 seconds. Requests get `503 STORAGE_NOT_VERIFIED`.

The database can be replaced too, for example by a restore while the API runs. So `StorageUseLock` reads the ID from the
database again every 10 seconds, and only this check opens the gate again after it found another ID. Whatever removes files
or gives a file its final result does not wait for that and does not use what other checks found. It
reads the ID after it read the record on which it acts, in the same transaction, so the record is from the database of this
installation:

- maintenance before a run, before each pass, and in Enforce before each removal in quarantine and clean storage and before
  it deletes records. Removals in `temp` do not depend on records, so they rely on the check before the pass;
- an owner's delete, and the removal of infected bytes;
- the worker before a promotion, before it removes the original, and before a file counts as missing.

Each check is one query of a table with one row. After bytes of an owner's delete or of an infected file were removed, the markers are read
once more before the record says so and the quota is released.

A volume that is replaced between the check and the next access is noticed by the next check only. A file that is already open stays
readable. If a volume is replaced while an upload is received, its bytes can be written to the wrong volume, but the
upload is not accepted and removes them again. If it is replaced after the write, they can stay in the old volume
without a record, like after a crash.

Readiness does not include the storage identity. The log repeats the problem at most every 10 minutes.

The API needs the database at the start for this. If it cannot be used, the API logs this and stops, and the restart
policy starts it again.

**Accepting storage on purpose.** `StorageAcceptCommand` runs with `--accept-storage` in the same image, like
`--migrate`. No setting turns the check off, and no start accepts other storage by itself. The command:

- needs the lock `StorageLockKeys.StorageUseKey` exclusively. Every API process holds it shared, on a connection of its
  own, from its start to its end (`StorageUseLock`). So the command does not run next to an API, and no API starts
  while it runs;
- cannot notice an API whose lock connection ended, for example because PostgreSQL restarted. The API checks the connection
  every 10 seconds, and waits at most 10 seconds for an answer. So uploads and downloads can continue for up to about 20
  seconds, and an upload that is accepted in that time can be missing afterwards. Then all file operations stop until the API
  has the lock again. Each check also compares `MarkersCreatedAtUtc`, which every acceptance changes. So storage that was accepted
  next to a running API stays closed for it until a restart. Everything that removes files compares it too and does not
  depend on this time;
- shows the state of each area, and writes only with a code. The code is derived from the installation ID and the
  markers it found, so it is refused for another installation or after the volumes changed. It also contains the time
  of the last acceptance, so each code works once;
- refuses `Enforce`, because maintenance could then delete files that the database does not know;
- commits the audit event `StorageAccepted` first, then replaces the markers one by one, each with one rename. After a
  crash some areas are still refused, and the command can run again. Without differences it changes nothing.

The markers detect mistakes with volumes. They do not protect against someone who can write to private
storage, and they do not detect a database and files from different backups of the same installation.

### Storage maintenance

A second `BackgroundService` runs `StorageMaintenanceRunner` on an interval. A run
first takes the session advisory lock `StorageLockKeys.MaintenanceRunKey`, so at
most one run executes across processes. It then performs these passes in order:

1. verify the temp, quarantine, and clean roots;
2. remove expired temp files;
3. check retained records against their bytes;
4. check quarantine entries;
5. check clean entries;
6. apply failed-scan retention;
7. purge deleted records.

`ReportOnly` (the default) only counts and logs. `Enforce` changes only:

- expired temp files;
- bytes with no record or a `Deleted` record;
- a temporary copy that an interrupted promotion left next to a complete, verified copy in
  the record's own area. It is not charged;
- opted-in terminal failed scans past their retention. These are charged records:
  maintenance removes their bytes and releases the charge only after observing the
  expected copy in the record's own area;
- `Deleted` records past their retention without infected evidence.

Directories are streamed and checked against the database in batches of at most
500. Candidate lists are capped at `MaximumActionsPerPass` (plus one, to trip the
circuit breaker), or at 10,000 expired temp files, and counters are fixed-size, so memory
does not grow with directory or table size. The time of a complete check does.

A run has a time limit, which it checks after each step. The next run then continues the same
check. `StorageMaintenanceState`, a singleton, keeps the position in memory:

- record passes continue after their last key;
- quarantine and clean storage are listed in 1 part up to 100,000 entries, in 16 up to 1,600,000, and
  otherwise in 256. Every part reads all names but only the entries of its own, so more parts cost more CPU
  time in total. The first characters of a name decide its part, so every entry belongs to exactly one;
- the temp pass always runs completely, in the first run of a check, and the purge is one transaction.

An error, a stopped run, storage that is not verified, or an area that cannot be verified discards the state. A
run that is skipped because another process holds the lock keeps it. The state allows no removal, so runs of other processes
in between are harmless: each removal follows the checks under locks described below, with
the time stamps of the current run.

The circuit breaker must see everything at once, or a blocked mass deletion could become many small
allowed ones. So nothing in an area is removed before its listing is complete, and all runs of
a check share `MaximumActionsPerPass`. A listing that needed several runs has parts from different
times: files that became candidates in between, because they reached the minimum age or because a
backup was restored, can be missing in its count. Such an area is therefore listed a second time, and only
candidates of both listings are removed, if the second count is within the limit too. All of them were
candidates at the moment between the two listings, and the second one counted every
candidate of that moment that was still there. This is the same guarantee as with one uninterrupted listing.

Roots are verified at the start of each run. Temp and orphan removals re-verify their area immediately before
each removal, and failed-scan retention re-verifies both areas before and after it. An area whose enumeration fails is
excluded from the rest of the run. A missing parent directory, or a parent that is a
link, never counts as confirmed absence. This applies to owner deletion and to
infected cleanup as well.

Failed-scan retention walks eligible records in keyset pages ordered by
`(ScanCompletedAtUtc, Id)`. It locks each row with `FOR UPDATE SKIP LOCKED`; it
does not use the per-file advisory lock. `MaximumActionsPerPass` limits removal
attempts, not inspections, so missing, mismatched, unverifiable, or locked records
cannot starve newer ones. A verified record whose unlink keeps failing still uses
part of the budget on every run. The cursor must strictly advance in PostgreSQL's
`(timestamptz, uuid)` order, so anomalous timestamps that do not round-trip stop
the pass instead of repeating pages.

Temp retention passes over locked or unreadable files too. It checks at most 10,000 expired
files per run, oldest first, and removes at most `MaximumActionsPerPass` of them. If a run
checks all it may without reaching the limit for removals, the next run continues behind the
last checked file. Otherwise the next run starts with the oldest file again. So with 10,000 or
more files that always fail, only every second run may remove something. The position is only in
memory and decides nothing but the order.

### ClamAV

Readiness uses `PING`; scans use `INSTREAM`. The application sends file bytes rather
than filesystem paths, and the scanner has no access to FileSentry storage. Compose
does not publish the unencrypted/unauthenticated ClamAV TCP port to the host.

ClamAV unpacks documents and archives only up to its limits, and by default answers `OK` for a file that it scanned
only in part. Compose therefore changes this:

- `AlertExceedsMax yes`: ClamAV reports such a file as `Heuristics.Limits.Exceeded...`. The API stores this as
  `ScanFailed` with the reason `ScannerSizeLimit`, without a retry. It is neither `Clean` nor `Infected`.
- `MaxFileSize`, `PCREMaxFileSize`, and `MaxHTMLNormalize` are 400 MB, and `MaxScanSize` is up to 1 MB smaller. ClamAV reports
  only what exceeds `MaxScanSize`, so it must not be larger than the others. Above `MaxFileSize` it cuts a part of an archive, above `PCREMaxFileSize` it ends the check of a part
  early, and above `MaxHTMLNormalize` it does not look into a web page. ClamAV counts the content of a DOCX twice, so the limit for it
  is about 200 MB, and for some documents a little less. Content of an Office file inside the DOCX, such as the workbook of a chart,
  counts four times, so the limit for it is about 100 MB. Each further level halves it again.
- `MaxScanSize` is different after every start of the container. Some parsers of ClamAV stop without a report if the content fills this limit
  exactly, and only then. This stops files that were prepared in advance. A user can still find out the limit with a few dozen
  test uploads, because every result narrows it down, until the next start.
- `DisableCache yes`: ClamAV 1.4 remembers clean content by its MD5 and size and does not scan the same MD5 again. Two different files with
  the same MD5 can be made on purpose, so after a harmless file, a harmful one with the same MD5 would become `Clean`. The same is true for parts inside a
  document. ClamAV 1.5 uses SHA-256 instead. Without the cache, PDF, PNG, and JPEG normally need
  the same time. A DOCX needs about twice as long, because ClamAV reads its parts twice and the cache let it skip the second time. This
  doubles again with each Office file inside another one. Content that is repeated within a file is now also scanned each time.
- Own signatures in `filesentry.cdb` and `filesentry.ldb`, which the container writes next to the signatures of ClamAV when it starts.
  They report CAB, CHM, 7z, EGG, ISO, and UDF files inside an upload under a `Heuristics.Limits.Exceeded` name. ClamAV can cut these
  without a report, and the settings do not prevent that. With its cache, it even remembers a cut archive as harmless. The first file covers
  archives that ClamAV opens, the second one also archives that it cannot open or does not reach. If ClamAV finds something in the
  archive, that result wins. One more signature reports PDF files with more than 65,000 objects written directly in the file, because ClamAV reads at most
  65,536. Objects inside compressed object streams count towards that limit too, but the signature does not see them.
- Rules in `filesentry.ftm` for types that ClamAV does not scan. The official signatures contain a list of such types, for example some audio
  files, databases, and logs. ClamAV looks only at the first bytes. It then neither searches nor unpacks the content, also inside a document, and
  answers `OK`. Our rules come after the official ones, and the last one that matches wins, so ClamAV scans this content as text or data. The
  list can change with every update. A CI run every week compares it with our rules. Until our rules know a new type, ClamAV can skip such content.
- One signature in `filesentry.ndb` for a kind of image. ClamAV also applies its rule for this image during the search, and then skips a part of the
  content, for example of a PNG file. No other rule can prevent that, so content with this image near its start is reported. ClamAV
  would even skip the content completely before that, if it does not recognize another type. 129 rules in `filesentry.ftm`, one for
  each position, prevent this.
- One signature in `filesentry.ldb` for content that looks like two types. ClamAV recognizes most types by the first bytes, but some, such as TAR,
  by bytes further back, and it reads a file only as one type. So it could take an upload for a TAR file and never unpack it. A test tries all
  rules of the installed signatures in pairs.
- Two signatures in `filesentry.ldb` for ZIP files with parts that ClamAV ignores, such as encrypted ones, and for a ZIP file behind an
  image if ClamAV does not know the size of its parts. They also cover a ZIP file inside a document. A ZIP file that was made on purpose
  can still have parts that ClamAV reads differently. For the DOCX itself, the API has its own, stricter check (see below).
- The settings do not include `GenerateMetadataJson`, and it must stay off: with it, ClamAV 1.4 can forget an error and answer `OK`.
  Without it, this still happens if there is no disk space for the content of a PDF or for a web page. The API therefore measures the space,
  see [Disk space for ClamAV](#disk-space-for-clamav).
- One setting in `filesentry.cfg`: ClamAV also searches the original text of a web page. By default it searches only a simplified form,
  without the signatures for hashes, and it does not look for other files in the page, so it also missed an ISO file there. This file replaces what
  ClamAV sends for the same part of its settings. If ClamAV ever switches off one of its document parsers with a signature update, for example
  because of a fault, that does not work here. The line applies only to ClamAV 1.4. One test fails if it no longer has an effect, and
  another one if ClamAV sends a line of its own for this version. A DOCX with a very large web page needs up to three times as long. A
  page of simple text exceeds the scan timeout from about 175 MB. A page with many tags did so from about 30 MB already before. The file
  then ends as `ScanFailed`, and ClamAV can still work on it for a while.
- These files alone are enough for ClamAV to start, and it would then call everything harmless. A download that the server refuses with
  `429` ends without an error, so the start script checks that the official `main` and `daily` signatures exist. Otherwise the container
  ends, and Docker starts it again. It also ends if it cannot write one of our files, because ClamAV would skip content again without it.
  The API has its own check: if ClamAV answers that it has no daily signatures, the scan worker treats it like a ClamAV that does not
  answer, and an `OK` is no result. Files then wait without using up an attempt, and readiness is `503`. The [self-test](#self-test-of-clamav)
  notices if ClamAV does not use one of our files. One gap remains, also with another ClamAV installation: the API cannot see that only the
  `main` signatures are missing, because ClamAV names just the version of the daily ones.

**DOCX files.** A DOCX is a ZIP file, and a ZIP file describes every part twice: in front of its data, and in a list at the end. Not all
programs use the same description, so if they differ, ClamAV can scan something else than what a user opens. `ZipStructure` therefore accepts a
DOCX only if all of this is true:

- The name, the flags, the method of compression, both sizes, and the checksum of a part are the same in both descriptions. A program can also
  write the sizes and the checksum after the data. Then they are the same there, and only then they can be missing in front of the data.
- Only the common compression is used, or none, and nothing is encrypted. The list does not use the larger fields of ZIP64. In front of the
  data they are allowed only if the sizes also follow after it.
- The parts follow each other without a gap, up to the list. The list has the stated size and number of parts, and ends directly in front
  of the end record, without the mark of a second end record. Only the comment of the file follows after that.
- Every part can be unpacked and then has the stated size. Its compressed data has a proper end, and no byte follows after it. The only
  exception is an empty part that has no data at all, because some programs write it that way.
- There are at most 2,048 parts, and their names have at most 1,024 bytes.
- All parts together have less than 400 MB of unpacked content. ClamAV never scans that much, because its own limit is a little lower.

It does not compare extra fields, comments, times, versions, and attributes. It also does not check whether the checksum fits the content.
That is no gap in the scan: a wrong checksum does not change the bytes, so ClamAV scans what a user gets.

It reads the file as a stream. Every other file is `INVALID_DOCX`. This check was added in v1.2.3. So the API repeats it directly before it
releases a file, because an older version can have accepted a file that still waits. Such a file ends as `ScanFailed` with the reason
`ScannerSizeLimit`, without a retry. An error of the disk is not an answer: the release then waits. The command `--check-documents` uses the
same check for the stored files, see [Check files from older versions](upgrading.md#check-files-from-older-versions). It only reads.

`MaxScriptNormalize` (20 MB) is not raised on purpose. ClamAV still scans a larger script, but not with the signatures for simplified
script text. With 400 MB, a large script took about three times as long, more than the scan timeout.

The number of files in an archive (10,000) and the depth (17) keep the values of ClamAV and are reported too. The API
cannot read these settings, so another ClamAV needs the same ones and the same signatures. The [self-test](#self-test-of-clamav)
notices some wrong settings and missing signatures, but not all. `IncompleteScanTests` reads them from the
Compose file and checks them with a real ClamAV. The [threat model](threat-model.md) lists what remains.

### Disk space for ClamAV

ClamAV writes what it unpacks into temporary files. If that fails, some of its parsers skip the content and ClamAV answers `OK`. This happens
without free bytes, and also without free inodes. The answer does not show it, so the API measures the space where ClamAV writes. The volume
`clamav-temp` is mounted into both containers. The API can read its free space, but the directory belongs to ClamAV and nobody else can open it.

`ScanSpaceGuard` decides **before a scan.** With less than 512 MiB or 20,000 inodes, or if they cannot be measured, the worker claims nothing. The files
keep their status and get no attempt, as [during an outage](#waiting-for-clamav). This is the only place where a file is claimed, so it also covers
a retry and a file whose scan was interrupted by a crash.

`ScanSpaceWatch` measures **during a scan**: before the first byte is sent, every 50 milliseconds on its own thread, and after the answer. An `OK`
becomes `ScannerError` if one of these is true:

- A measurement found less than 256 MiB or 5,000 inodes, or failed.
- The time between two measurements was too long for what the first one found: `free < 256 MiB + time × 2 GiB/s`, and the same for inodes with
  5,000 and 100,000 per second. Deleting files takes almost no time, so the second measurement alone can hide a disk that was full in between. But to
  fill it, somebody must first write as much as was free. The time counts from the start of one measurement to the end of the next one.

| Free space at a measurement | Longest time until the next one |
|---|---|
| 358 MiB | 50 ms, the planned interval |
| 512 MiB, the least for a start | 125 ms |
| 1 GiB, where uploads stop by default | 375 ms |
| 10 GiB | 4.9 s |

So a process that was paused or got no CPU time rejects the answer, and the file is scanned again. 2 GiB per second is an assumption and not a limit
of the hardware. ClamAV wrote at most 0.6 GiB and created 160 files per second in our tests, in memory. The rest is for scans that ClamAV
still works on after the API gave them up, and for other programs. The [deployment guide](deployment.md#space-for-the-temporary-files-of-clamav)
names what the API cannot see.

If a scan fails in another way that counts as an attempt, such as a lost connection, the result stays as it is. The space is checked then too, for the
warning and the metric. A rejected answer counts as an attempt, because the file itself can be the reason. Otherwise one file could block all others forever. `Infected` stays
`Infected`: what ClamAV found is there. The answer is checked before it is stored. A stored `Clean` result, from which a promotion continues after a crash
or a wait, has therefore passed the check. The exception is a result that v1.2.3 or older stored, because nothing marks it. The
[upgrade guide](upgrading.md#check-files-from-older-versions) covers it.

The start script of the container deletes what a crash left in the volume: only files with the two kinds of names that ClamAV uses, and only when the
service starts, not for a command such as `clamscan`. Every container holds a shared lock on the directory until it ends, also one with `clamscan`. A start
deletes files only if it gets the exclusive lock, so never while another container uses them. The API does not watch such a command. So the script itself checks ten
times per second, and stops `clamscan` as soon as less than 1 GiB or 20,000 inodes are free, or if it cannot create, write, and delete a small file.

## Durable state model

```mermaid
stateDiagram-v2
    [*] --> PendingScan
    PendingScan --> Scanning
    Scanning --> Clean
    Scanning --> Infected
    Scanning --> ScanFailed
    Scanning --> PendingScan: connection failed before any content was sent, or ClamAV failed its self-test
    ScanFailed --> PendingScan: retryable and attempts remain
    PendingScan --> Deleted
    Scanning --> Deleted
    Clean --> Deleted
    Infected --> Deleted
    ScanFailed --> Deleted
```

Only `Clean` plus a matching clean-storage state permits download. `ScanFailed` is
never treated as clean.

## When the worker looks for work

PostgreSQL decides what there is to do. The worker only decides when to look, so nothing below can lose a
file or change its result; it can only delay it.

- **After an upload.** `FileIngestionService` sets `ScanWakeUpSignal` after the commit. The worker of the same
  process looks at once. The signal has no content, never waits, and is kept until the worker's next wait, so an
  upload between the last look and the wait is not missed. Any number of signals is one signal.
- **After a file** the worker looks for the next one directly.
- **Planned work.** One query returns the earliest time of a planned retry, a waiting promotion, and a scan that
  counts as interrupted. The worker waits until then. The recovery itself, with one query for each kind of
  work, only runs if something is due, and once at the start. It does not run before every file. If a file of
  this process fails, has to wait, or leaves infected bytes, the time is read again at once.
- **Without a notice** the worker looks after `ScannerWorker:PollingIntervalMilliseconds`, 10 seconds by default.
  This is the longest delay if a signal is lost, if another process stored the file and its worker does not run,
  if a restored backup or a changed clock brings work, or if the row of a waiting file was locked. After a
  restart the worker looks at once.
- **Work that is due but cannot be done,** for example because its row is locked, is tried again after one second.
  So is everything after an unexpected error, such as a database that does not answer. Uploads do not shorten
  this delay, so there is no fast loop.

The waits do not use the wall clock. The planned times do, as before: a clock that is set back delays them.

## Workers that make no progress

A worker that hangs keeps the process, liveness, and readiness healthy, so it needs a signal of its own. Each of the two
workers has a `WorkerHeartbeat`. Before each step it stores the current time, and before a planned wait the
time at which the wait ends. A worker is stuck if that time is longer ago than its longest possible step.
[docs/metrics.md](metrics.md#when-a-worker-is-stuck) defines the limits.

- `WorkerWatchdog` has its own timer and looks once a minute, also without telemetry. It logs a warning after two checks in
  a row, because after a pause of the whole process its timer can be faster than the worker.
- A new reason to wait needs no change here, as long as the worker keeps looking or says how long it waits.
- Nothing restarts a worker, and nothing decides about a file from a heartbeat. A stuck scanner keeps files waiting in
  quarantine, which is safe.

## Waiting for ClamAV

An outage of ClamAV must not use up the attempts of a file, and a file that breaks ClamAV must not be
repeated forever. `ClamAvAvailability` holds what the worker of this process knows about ClamAV.

- **Check before the claim.** If a file is due, the worker sends `PING` and claims the file only after
  the exact answer `PONG` within `ClamAV:TimeoutSeconds`. Otherwise nothing is claimed: the files keep
  their status, get no attempt and no audit event, and still count for the quota and the backlog limit. A
  planned retry becomes `PendingScan` and then waits like the others.
- **Directly after a scan** the next file needs no `PING`. After each result `Clean` or `Infected`, the worker asks
  ClamAV for its version on a new connection. An answer shows the same as `PONG`, so it allows one claim within
  the next 500 milliseconds. After a failed scan, without this answer, or later, the worker sends `PING` again.
- **During an outage** the check is repeated after 1, 2, 4, 8, and then every 15 seconds. ClamAV itself
  usually needs longer to load its signatures, so files wait little longer than necessary, and a check is
  only one small connection. The rest of the worker continues: infected bytes are removed, and stale claims are
  recovered. Files that were already scanned are promoted only if the [self-test](#self-test-of-clamav) still counts.
- **While idle** the worker checks every 50 seconds and not at every poll. Result and time of the last
  check are kept in memory, so others can read them without a new check. They decide nothing outside the
  worker, and readiness still makes its own check.
- **Failure between check and scan.** The first part of the file is read before the connection is made,
  so up to the first content byte only the connection can fail. If it fails or times out there, the claim
  is given back in one transaction under the row lock: the file is `PendingScan` again, and the attempt
  is removed. The audit trail keeps `ScanStarted` and gets a `ScanFailed` event from `Scanning` to
  `PendingScan` with the reason. The claim is left alone if it was lost to a delete or to recovery. The
  check then counts as failed. Its delays grow until a scan gets through, even if every `PING` is
  answered, so there is no fast loop.
- **Everything else counts.** From the first content byte on, a lost connection, a timeout, a wrong or
  unknown answer, and a size limit use up an attempt, whatever their real cause is. So do errors of
  storage. A scan that is running when ClamAV stops or starts to reload can therefore lose one attempt.
- **A process that stops** while files wait has claimed nothing. If it stops during a claim, the claim is
  recovered later as `WorkerInterrupted` and counts, because it is not known what was sent.
- **Several processes** check on their own. The row lock and the ID of the attempt keep them from
  scanning or giving back the same claim twice.

With `ConcurrentDatabaseReload no`, ClamAV accepts connections during a signature reload but does not
answer. That is an outage like any other.

## Self-test of ClamAV

A ClamAV with a wrong setting answers `OK` for files that it scanned only in part. So `ClamAvSelfTest` sends it a few small and
harmless contents with known answers. No file becomes `Clean` without a passed test. It is a set of samples and no proof that ClamAV is set up correctly.

| Check | Expected answer | Notices |
|---|---|---|
| `malware` | The EICAR test text is found | A ClamAV that does not find even this well-known text. Missing daily signatures show in the answer to `VERSION`, not here |
| `pdf` | The EICAR test text in a compressed part of a PDF file is found | `ScanPDF` is off |
| `limits` | 20 archives inside each other are reported | `AlertExceedsMax` is off, or `MaxRecursion` is 20 or more |
| `harmless` | 10 archives inside each other are `OK` | A ClamAV that reports everything |
| `cache` | The same 10 archives inside 10 more are reported | `DisableCache` is off. ClamAV then skips the part that it knows and does not reach its limit |
| `cab`, `chm`, `7z`, `egg`, `iso` | The first bytes of such an archive, or a very small one, are reported | `filesentry.ldb` is missing. `iso` fails only if `filesentry.cdb` is missing too |
| `container` | A small CAB file is reported. A field in its header has an unusual value, so only the rule for opened archives knows it | `filesentry.cdb` is missing |
| `types` | Content is reported that begins like an audio file, a type that ClamAV ignores by default | `filesentry.ftm` is missing |
| `image` | The kind of image is reported that ClamAV cannot scan completely | `filesentry.ndb` is missing |
| `page` | Content of a web page is reported that only its original text has | `filesentry.cfg` is missing, or ClamAV has another version than 1.4, for which this file has no effect |

**When it runs.** The worker tests before it claims a file, before a scan, and before a promotion, unless both of these are true:

- the last pass is at most one minute old;
- ClamAV answered at most 2 seconds ago. A `PING`, a scan with a version after it, and a passed test count, from the time of the request. ClamAV loads its
  signatures before it accepts connections. On our server, a start with all signatures took at least 8.5 seconds. A faster computer or fewer signatures make it
  shorter, so the limit has a wide margin. A restart in between therefore leads to a new test. The same limit applies until the connection of the scan is made, and between two checks of one test.

So small files that follow each other share a test. The first file after a pause of more than 2 seconds needs a new one, and a scan that takes longer than
2 seconds leads to one before the promotion of its file.

If a file arrives just when the regular `PING` is due, it is claimed first. ClamAV is then tested before anything is sent, and the file is given back if
the test does not pass.

While no file waits, the worker still sends a `PING` every 50 seconds, but it tests only every 5 minutes. These tests protect no file. They only show wrong
settings in the log, in readiness, and in the metric, so without uploads that can take up to 5 minutes. The answer to such a `PING` does not count for the
2 seconds above. At the start, and at the first answered `PING` after an outage, the worker tests at once.

Nothing else starts a test, and any number of callers share one that is running. After a missed test, the worker tries again with the delays of an outage,
at most 15 seconds.

**States.** They are in memory, so each process has its own, and a new process starts without a pass.

| State | Reached by | Effect |
|---|---|---|
| No pass | Start, a lost connection, more than 2 seconds without an answer, or a pass older than one minute | A test must pass first. Until then no file is scanned or promoted, and none stays claimed. A running scan may use a pass of up to 10 minutes |
| Passed | All checks passed, on a connection that was not lost in between | Files are scanned and can become `Clean` |
| Not answered | A check had no result: no answer, an error, two checks in a row that took more than 2 seconds, or no end after 30 seconds. Also if ClamAV answers, but names no daily signatures. Normal while ClamAV starts or loads signatures | Like an outage. A warning in the log. Readiness `503`, but after an earlier pass from the last 10 minutes only if the next test is not answered either. Missing daily signatures show at once. The worker repeats the test after about a second. If it was a test before a promotion, that can take up to 50 seconds |
| Failed | A check had a wrong result | Like an outage, and also an error in the log and the metric `filesentry.clamav.self_test` = `0`. Only a passed test ends this state |
| Too little space | Before a test, less than 512 MiB or 20,000 files were free for the [temporary files of ClamAV](#disk-space-for-clamav), or during it less than the margin of a scan | Files wait, as they do without this test. The log and the metric `filesentry.scan.space.shortages` name the space. Readiness and the metric of the self-test do not change because of it |

**Disk space.** ClamAV can also give a wrong answer in the self-test if it cannot write its temporary files. So the test uses the same measurement as a
scan: it does not start with too little space, and one measurement runs from its first to its last request. If the space was too low at any time, the test
says nothing, also after a wrong or a missing answer. It is no pass, and no failure either. A failure from before stays. When the space is back, the next look of
the worker tests again. A scan measures for itself. A test that is not needed measures nothing.

**What stops a file from becoming `Clean`:**

- No pass before the scan: the file is not claimed, or the claim is given back. It stays in quarantine and uses up no attempt.
- A test failed or was not answered during the scan, or the connection was lost: the result `OK` does not count, even if ClamAV has passed again by then.
- After the scan, ClamAV names another version than in the test. It can have loaded new signatures, or be another ClamAV. The test is then repeated
  before the result counts. If it does not answer the question for its version, that shows nothing about the scan, and the pass from before the scan counts.
  But this is no answer for the 2 seconds above.
- When the result is stored, the worker looks at the test again, also for a file that was scanned long ago and waited for its promotion. Without a pass
  the promotion waits. This test ends before the row of the file is locked, so a ClamAV that hangs does not hold up a deletion. If a test failed since the scan began, the file is scanned again. If its original cannot be read, it waits. If the size of
  the file in quarantine changed, which FileSentry itself never does, it waits until the API restarts. If an interrupted
  promotion has already removed the original, the file ends as `ScanFailed` and must be uploaded again.

If the last test had a wrong result, the attempt does not count, because the file is not the cause. If ClamAV only stopped answering after its `OK`, the attempt
counts, because the file can be the cause. Malware that ClamAV found is recorded in every state.

**Limits of the self-test:**

- It checks only what the table lists. In tests with a real ClamAV it did not notice these: `ScanOLE2 no`, `ScanHTML no`, `ScanPE no`, `HeuristicAlerts no`,
  `MaxFiles 0`, a slightly higher `MaxRecursion` such as 18, `MaxFileSize 25M`, and a missing `main.cvd`. The same is true for all other settings and signatures, among them
  `PCREMaxFileSize`, `MaxHTMLNormalize`, `MaxScanSize`, and the signature for PDF files with many objects. One check for each of our files shows that ClamAV uses the file, not that every line in it is right. So another ClamAV needs all settings of the Compose file.
- Content that exceeds a size limit takes several seconds. Only `IncompleteScanTests` checks these limits in CI, with the settings of the Compose file.
- A ClamAV that starts in less than 2 seconds, for example with very few signatures, could be restarted without a new test before the next file.
- A ClamAV that is very slow never passes, although every answer is right, and files wait without an end. This happened with about 12% of a processor
  core. The log then says `ClamAV answers too slowly for the self-test`. ClamAV needs more processor time.
- `ClamAV:Host` must be exactly one ClamAV. If several share the name, the test can reach another one than the scan.
- After a restart of the API, it does not know of an earlier failure. A file that was scanned before and waits for its promotion then needs only a new pass.
  So repair ClamAV before you restart the API.

**Cost.** One test sends 44 KB in 14 scans. On our server, 20 tests in a row took 0.6 seconds each in the median and at most 0.7 seconds. `RealClamAvSelfTestTests`
fails if the median is above one second. A single file after a pause of more than 2 seconds waits for a test: the time from its insert until `Clean` rose
from 257 to 710 ms (median of 8). Ten files of 10 MiB led to 7 tests and took 3.5% longer (one run). Both were measured before the last four checks, which add about
0.1 seconds to a test.

## Ingestion and storage coordination

Invariant: `FileRecords` rows are inserted only by ingestion, only while holding
`pg_advisory_xact_lock(StorageLockKeys.GetFileKey(id))`, before any file named for `id`
exists in quarantine or clean storage. The orphan passes therefore act on a quarantine or
clean file only after taking the same per-file lock non-blockingly and re-checking
the row in a fresh READ COMMITTED snapshot. A committed record can never be treated
as an orphan.

- **Lock order.** The owner quota lock is taken first, then the total-capacity lock
  `StorageLockKeys.TotalCapacityKey` (only when the total cap is enabled), then the
  per-file lock, and last the scan-backlog lock `StorageLockKeys.ScanBacklogKey` (unless that
  limit is off). All are transaction-scoped and are taken only after the request
  body has been read and validated. No cycle is possible:
  - only ingestion waits for these locks, and it always takes them in this order;
  - maintenance never waits for any of them: it uses `pg_try_advisory_xact_lock` and
    `FOR UPDATE SKIP LOCKED` and reports `RecordBusy`. It never uses the total-capacity
    lock or the scan-backlog lock;
  - the scanner and owner deletes take only row locks, on rows that ingestion has already
    committed;
  - the commit resolver waits only for the per-file lock, holds no other lock while it
    waits, and gives up after a timeout;
  - whoever holds the scan-backlog lock waits for no other lock. It only counts and commits, or gives
    the shared lock back before it asks for the exclusive one.

  With the cap enabled, uploads of all owners are serialized from the total-cap check to the
  commit. That includes one flush, of the quarantine directory; the bytes are written and
  flushed earlier, without a lock. An upload that waits longer than the database command
  timeout for a lock fails and releases its reservation.
- **Live temp uploads.** The generated temp name is registered in the in-process
  `ActiveUploadRegistry` before the file is created, and stays registered until
  cleanup finishes. Right after `CreateNew`, ingestion opens a read-only lease
  handle with shared access, and keeps it through validation, the copy to quarantine, the
  lock waits, and commit resolution. Temp retention requires an unregistered
  name, an age past the grace period, and a successful non-blocking `FileShare.None`
  open. It deletes while holding that handle. Only entries that a non-following
  `statx` identifies as regular files are considered. The open is read-write so a FIFO
  cannot block it, and non-seekable handles are rejected. The application refuses to
  start when .NET file locking is disabled.
- **Ambiguous commits.** Ingestion marks the outcome `Unknown` before sending
  `COMMIT`. If the commit throws, `IngestionCommitResolver` uses a fresh connection
  to wait (bounded) for the per-file lock and then checks whether the row exists.
  Quarantine bytes are removed during ingestion only after a definite
  `NotCommitted`. `Committed` returns the normal `202`. `Unknown` keeps the bytes
  for maintenance and returns `500`.
- **Ownership of cleanup.** Ingestion deletes only a temp file and a quarantine file that it
  created itself. Creating them fails if anything has the name, so whatever is there then is not
  this upload's. On Linux, the entry is also compared with the file that is still open directly
  before its removal. If the name belongs to another file by then, that file stays and the log says
  so. The upload's own bytes may still exist under another name, so they are counted as uncharged.

### Storing an accepted upload

An upload is confirmed only after its bytes, their name in quarantine, and its record are on disk.
It works the same way whether temp and quarantine are on one volume or, as in Compose, on two:

1. Receive the body into the temp file and validate it through the handle that stays open.
2. Copy it from the same open file to a file without a name in quarantine (`O_TMPFILE`). Size and
   SHA-256 of the copied bytes must match what was received.
3. Flush the copy to disk.
4. Take the database locks and insert the record.
5. Link the copy to its quarantine name. This is one step that fails if anything has that name.
6. Flush the quarantine directory, then delete the temp file.
7. Commit, and answer the client.

If any step before the commit fails, the upload is rejected: `507` if the disk or a disk quota is
full, otherwise `500`. No record or charge remains, and the files are removed, or counted as
uncharged bytes if that fails.

Every error of a flush counts, for uploads and for promotions, also that the filesystem is read-only
or cannot flush, and that the call was interrupted. The .NET flush hides these on Linux, so
`StorageDisk` calls `fsync` itself, once. Storage must therefore support `fsync` for files and
directories. A failed flush is not repeated for the same file, because Linux reports a write error
only once, and a second flush can succeed although the data is lost.

What a stopped process or a power loss leaves, and what handles it:

| Interrupted | In storage | Handled by |
|---|---|---|
| Before the copy has its name (1-4) | Temp file. The unnamed copy disappears with the process | Removal of expired temp files |
| Between the name and the removal of the temp file (5-6) | Temp file, complete file without a record | The same, and removal of orphaned files |
| Before the commit (7) | Complete file without a record | Removal of orphaned files |
| During the commit | Complete file, with or without a record | The record owns the file, or it is an orphan |
| After the commit, before the answer | Complete file and its record | Normal processing. The client was not told, and a repeated upload is stored and charged separately |

Maintenance removes these files only in `Enforce`; until then they count toward the total cap. A
power loss can also bring back a removed temp file or the file of a rejected upload, because
removals are not flushed. It is handled in the same way. No state has a file with two names, which
could be neither scanned nor removed.

- **Where the flushes are.** Writing and flushing up to 10 MiB can take long, so steps 2 and 3
  happen before the transaction. The directory is flushed under the locks: the name may exist
  only while the per-file lock is held, and must be on disk before the commit. The cost of the
  early copy is that an upload that is rejected in step 4, for example by the owner's quota, was
  written once more in vain. Owners that are already full are rejected before the body is read.
- **Why always a copy.** With separate volumes there has to be one. On a single volume it costs
  one more write, whose space was always reserved. Linking the temp file itself would leave it
  with two names for a moment, and a rename that never replaces an entry is not available on
  every filesystem.
- **Without unnamed files.** ext4, XFS, Btrfs, ZFS, and tmpfs support them. If quarantine does
  not, and on systems other than Linux, the copy is written directly under its new quarantine
  name in step 5 and flushed there, so the locks are held longer. An interruption can then leave
  an incomplete file, always without a record, which is an orphan like the others. Directories
  are flushed only on Linux.
- **Not guaranteed.** The flushes rely on the filesystem and the disk keeping what they confirmed
  as flushed; a disk or virtual machine that ignores flushes can still lose confirmed uploads.
  The record is only as durable as the PostgreSQL settings and its volume; the defaults flush
  every commit. Uploads confirmed by versions without these flushes, and bytes that are damaged
  later, are not covered: such a file is rejected when it is promoted. The upload does not check
  once more, directly before the commit, that the name still belongs to its file, because the entry
  could be replaced just as well right after the commit. That needs write access to the private
  storage, and the promotion checks the content.

## Promotion to clean storage

A promotion can be interrupted at any point and still ends with one complete file. It works
the same way whether quarantine and clean storage are on one volume or, as in Compose, on two.
While it runs, the worker holds the record's row lock. The steps are:

1. Open the original in quarantine and check it, as for every stored file. Lock it with an exclusive
   file lock (`flock`), without waiting, and check that its name still belongs to it.
2. Copy it from that open file to `<storage name>.promoting` in clean storage, and compute the
   SHA-256 of the copied bytes. The temporary file is created new, is readable only by the
   application, and gets the original's permissions at the end.
3. Compare size and SHA-256 with the record, and flush the copy to disk.
4. Link the open copy to its final name, then remove the temporary name. The link is one step
   that fails if anything already has the final name. If that is a copy of an earlier attempt, one
   rename replaces it instead. Anything else stays.
5. Open the file in clean storage again, check that it is this copy, verify its SHA-256, and flush it
   and the directory.
6. Remove the original, but only if the final name still belongs to the file verified in step 5,
   that file is not the original itself, and the name in quarantine still belongs to the file that
   was copied. Then flush that directory.
7. Commit the record as `Clean`.

The state in storage after an interruption decides what the next attempt does:

| Interrupted | In storage | Next attempt |
|---|---|---|
| Before or during the copy (1-3) | Original, possibly an incomplete temporary copy | Verifies the original, removes the temporary copy, copies again |
| After the copy, before its final name (4) | Original, complete temporary copy, possibly an older complete copy | The same |
| Between the final name and the removal of the temporary one (4) | Original, one copy with two names | Removes the temporary name, then as below |
| Before the original is removed, or a flush failed (5-6) | Original, complete copy | Makes a new copy, replaces the old one, removes the original |
| After the original is removed, before the commit (7) | Complete copy | Verifies and flushes it |

The record stays `Scanning`, charged once, and not downloadable until the commit. The existing
recovery of completed scan attempts starts the next attempt, without a new scan.

- **Power loss.** The flushes make the order above hold on disk too: the final name never refers to
  an incomplete file, and the original is removed only after the copy and its name are on disk.
  This relies on the filesystem and the disk keeping what they confirmed as flushed.
- **Failed flushes.** If the copy, the verified file, or the directory of clean storage cannot be
  flushed, the original stays and the promotion is deferred, as described below, however often this
  happens. The next attempt never flushes the old copy again: as long as the original exists, every
  attempt makes its own copy. This does not depend on a record of the failure, which can be lost if
  the database is on the same disk. The failure is still stored with the scan attempt, also while
  the host stops. The result stays `Clean`; the code only makes later errors of the operating system
  defer the promotion too, for example because the filesystem became read-only. The last flush, of
  quarantine after the original was removed, is the exception: its failure is only logged, because
  the clean file is on disk by then. At worst a power loss brings the original back, and maintenance
  reports it.
- **Replacing an older copy.** A promotion never removes the final name. The new copy is complete
  and flushed before one rename puts it in place, so a complete file that has the final name is
  followed by another complete one.
- **Comparisons before the rename.** The final name must belong to the file that was just compared,
  which must not be the original. The name in quarantine must belong to the original that was copied,
  and the temporary name to the new copy. Another program with write access to private storage can
  still replace an entry between these comparisons and the rename. The file is therefore identified
  and verified again before the original is removed.
- **Only the clean file is left.** Then there is nothing to copy from, so it is verified and flushed
  again. The attempt that removed the original had flushed it successfully.
- **Why the original is not renamed.** Even on one volume, a rename would move whatever has the
  original's name at that moment. The copy reads the file that was checked, so an entry that is
  swapped in is never promoted and, if it is a FIFO, cannot block the worker. The cost is one more
  write of at most 10 MiB, whose space was always reserved.
- **Other content is kept.** A file with the final name is replaced only if the original is verified
  and the file is complete, with the recorded SHA-256, or shorter than, and equal to the beginning
  of, the original. Versions that copied directly to the final name can have left such a shorter
  file. Everything else, also zeros after a power loss, makes the promotion fail with `StorageError`,
  and every file stays. The same happens when the original was replaced.
- **Leftover temporary copies.** They are compared before they are removed. Every 4 KiB block must
  equal the original's or be all zeros, which a power loss can leave. Anything else was not written
  by a promotion of this file: it stays, and the promotion fails, because no copy can be made. It
  only logs a warning if the complete file in clean storage is the only one left.
- **Several workers.** The row lock allows one promotion per file, but it ends with the database
  connection, and a worker that lost it continues for a moment. So the file lock on the original is
  held until the original is removed or the attempt ends. It belongs to the open file, so it needs no
  database, and it also ends when the process is killed. A worker that does not get it changes
  nothing: the promotion is deferred, as described below. If the original has lost its name by the
  time it is locked, another worker has finished, and only the clean file is left. Without an
  original nothing is copied, so no worker ever finds the temporary copy of another one.
- **Who else locks an original.** Only an upload without unnamed files, until its request ends, and
  retention while it hashes a file whose scan failed. Both only delay a promotion. Scans and downloads
  take no lock. Maintenance does not need the lock of a promotion: it keeps a failed scan whose file it
  cannot open, and a temporary copy that a process has open. Another program that locks stored files
  for long keeps them from being promoted.
- **Filesystems without file locks.** If the lock fails for another reason, nothing is promoted. The
  file stays `Scanning`, an error with the error code is logged, and the promotion is tried again.
- **Deletion by the owner.** It needs the row lock, but not the file lock. It removes the temporary
  name before the final one, because a copy without a name can no longer be linked. One case remains:
  a worker that lost its connection after opening the original, but before creating the copy, can
  still finish a copy of a file that its owner has deleted meanwhile. It is never served, because the
  record is `Deleted`, and storage maintenance reports it as `DeletedRecordFile`.
- **One directory for both areas.** If quarantine and clean storage lead to the same directory, for
  example through a volume that is mounted twice, the verified copy is the original itself. The API does
  not start with such storage. A promotion keeps the verified file open and compares it with the
  original directly before the removal, so a directory that is replaced in between does not matter.
- **Waiting instead of failing.** Too little space defers a promotion (see
  [Storage capacity](#storage-capacity)). Unreadable content defers it too, if a file may already
  be in clean storage, and so do a failed flush, an original that cannot be locked or removed, and
  storage that cannot be used (see the next point). The record then stays `Scanning`, no scan
  attempt is used, and the delays grow up to the configured maximum.
- **Storage that cannot be used.** Errors that concern all of storage say nothing about the file, so
  it waits until they are over. The error code of the operating system decides:

  | Error | Promotion |
  |---|---|
  | `EROFS` (30): read-only filesystem | Waits |
  | `EACCES` (13), `EPERM` (1): no permission while copying, linking, or replacing | Waits |
  | `EIO` (5): I/O error while copying, linking, or replacing | Waits |
  | `ENOSPC` (28), `EDQUOT` (122): disk or quota full | Waits |
  | The directory of quarantine or clean storage is missing or cannot be searched | Waits |
  | Any code from a failed flush | Waits, see "Failed flushes" |
  | No hard links: `EPERM`, `EMLINK` (31), `ENOSYS` (38), or `EOPNOTSUPP` (95) from the link | Fails |
  | Every other code | Fails |
  | No code: wrong size or content, a replaced or missing file | Fails |
  | One stored file cannot be opened, but its area is usable | Waits only if quarantine is unreadable and clean storage has an entry, or if nothing is in quarantine |

  "Fails" means `StorageError` or `FileMissing`, with the usual bounded scan attempts. An unusable
  area is recognised by looking up a new random name in it: only a usable area confirms that the name
  does not exist. The empty directory that an unmounted volume leaves behind is not recognised. `EIO`, `EACCES`, and `EPERM` can also concern one file, for example a bad sector in
  the original. That file waits too, possibly until its owner deletes it. It keeps its bytes and its
  charge, and the next files are still tried. After five such failures in a row the batch ends, so that
  slow errors delay new scans only for a short time; the next batch starts with the files that were not tried. Each file
  is tried at most once per delay. A filesystem never gets hard links by waiting, so the owner gets a final status instead. The
  errors are logged with their code.
- **Bounds.** A normal promotion reads the original once and the copy once, at most 10 MiB each.
  Recovery reads the original up to three times and an older copy once. Every attempt writes a new
  copy, also while the original cannot be removed. An older copy, the new one, and the original
  exist together for a moment: the new one needs a reservation, and the older one is counted as
  uncharged. With too little space the promotion waits, although removing the original would free
  some. Cancellation is checked for every block, and before the final name is given. A cancelled
  promotion removes its incomplete copy.
- **Hard links.** Clean storage must support them, as the usual Linux filesystems (ext4, XFS,
  Btrfs, ZFS, tmpfs) do. The API tries it with an empty file at startup, removes only the names
  it created, and logs an error if it fails. There is no fallback, because a rename could replace an
  existing file, so clean files end as `ScanFailed`, or keep waiting if the filesystem also refuses to
  change the mode of a file. Other operating systems use a normal move for
  step 4 and compare no file identities; they are not deployment targets.

If an incomplete copy cannot be removed, or its promotion is never resumed, it stays under its
temporary name. Owner deletion and infected cleanup remove it together with the other copies. Storage
maintenance reports it as `InterruptedPromotion` after the grace period. In `Enforce` it removes
the copy, under the row lock, if no process has it open, the record's own copy has the recorded
SHA-256, and the comparison above finds no other content (`ContentMismatch`). Retention of a failed
scan waits until the copy is gone, because the charge covers those bytes too. Recent copies of retained records are normal and not reported.

## Storage capacity

`StorageCapacityGuard` keeps `StorageCapacity:MinimumFreeBytes` available on every
filesystem FileSentry writes to. Checking free space alone is not enough, because concurrent
uploads could all pass the check before any of them writes.

- **Reservations.** Every writer reserves its worst case first: an upload 10 MiB in temp plus
  10 MiB in quarantine, a promotion the file's size in clean storage. Under one in-process
  lock the guard reads the free space of all three areas, adds up the outstanding and new
  reservations of the areas that share a filesystem, and grants the reservation only if the
  minimum stays free. Bytes already written are counted twice until the reservation is
  released, which is conservative. Unreadable free space grants nothing.
- **Bounds on uploads in progress.** `OwnerUploadLimiter` grants an owner
  `UploadLimits:MaximumConcurrentPerOwner` slots. A slot is taken before the reservation and
  freed after it. Receiving the body is limited to `UploadLimits:MaximumReceiveSeconds`; that
  timeout ends with the body, so it never cancels the transaction or the commit. After the body
  was received, the reservation shrinks to the actual size in both areas. The temp share stays,
  because the total cap sees an upload in progress only through its reservation.
- **Shared filesystem.** Compose mounts three named volumes that usually share one disk. Shared
  free space is detected by device number (Btrfs, ZFS, and bcachefs areas are always treated as
  sharing their pool). Uploads and promotions always write a second copy, so both are reserved
  wherever the areas are.
- **Release.** A reservation is released exactly once, after the upload's cleanup has
  deleted or deliberately kept its bytes. This covers rejection, cancellation, failures, and
  an `Unknown` commit outcome, whose kept bytes then show up as used space.
- **Promotion.** The reservation is held until the original is removed. An incomplete copy from an
  interrupted promotion is removed before the space is reserved. Without space for the second copy,
  or if a copy runs out of space, the incomplete copy is removed and the promotion is deferred. The record stays `Scanning` with its
  completed clean attempt, its bytes in quarantine, and its charge. `NextScanAttemptAtUtc`
  holds the next promotion time, so the existing recovery of completed attempts resumes it,
  also after a restart. It is not treated as a scan failure, because retries would use up the
  bounded scan attempts and leave a clean file terminally failed. The first deferral ends a
  recovery batch. The deferred file moves behind all files that are already due, so every file
  gets its turn and a large one cannot starve smaller ones.
- **Room for promotions.** On the filesystem of clean storage, an upload is admitted only if
  10 MiB, the largest file, stays available besides all reservations. Uploads that only reserve
  space therefore cannot hold up promotions. Bytes that unfinished uploads have really written
  can still use that room, until those uploads end. Promotions themselves never go below the
  minimum free space.
- **Total cap.** `StorageCapacity:MaximumTotalBytes` counts retained record sizes, uncharged
  bytes, and all reservations. It is checked before the body is read, which bounds uploads in
  progress within this process, and again under the total-capacity lock before the record is
  inserted, which bounds committed bytes across owners and processes. Both checks sum the
  retained records of all owners.
- **Uncharged bytes.** They are measured by listing the storage areas on the first upload and
  then at most every 10 minutes. Bytes that this process knowingly leaves behind are added
  at once. The listing belongs to the application (`UnchargedStorageMeasurement`), not to the upload that
  starts it: an upload that ends early does not stop it, and there is never more than one. Without a result, all uploads
  wait for the listing. Later, the upload that starts one waits, and others use the last result meanwhile. If the areas cannot
  be listed, or storage is not verified, the waiting uploads are rejected, and the next one starts a new listing. Storage is checked before a file counts as missing,
  after every area, after every 500 files of quarantine and clean storage, and at the end, because the files of a lost volume look deleted. A volume that is lost and back between two checks
  is not noticed, and the result can then be too low until the next measurement. The
  API cancels a running listing when it stops. The result can be too high until
  the next measurement: a file that was being stored or promoted may have been listed, and
  leftovers that maintenance or a resumed promotion removes stay counted. Copies left by a promotion
  are measured like every other file, so they are counted after a restart as well.
- **Warnings.** Too little space is logged at startup, and repeated warnings about the same
  condition are limited to one per 10 minutes. Readiness does not change, because downloads and
  deletes keep working.

Downloads, deletes, and maintenance never ask the guard.

## Scan backlog

`ScanBacklogService` limits the files of all owners that wait for a scan, a repeated scan, or a
promotion (`ScanBacklog:MaximumWaitingFiles`). Only an upload adds such a file: `PendingScan`,
`Scanning`, and `ScanFailed` with a planned attempt only change into each other or into a final state.
So it is enough that uploads cannot pass the limit.

- **Before the body is read.** The upload takes a place in the in-process `ScanBacklogGuard`, and is
  rejected if the waiting files and all taken places are more than the limit. The place is taken before
  the files are counted, so an upload that finishes in between counts twice instead of not at all. It is
  released when the upload ends, whatever the result is, also if the commit outcome is `Unknown`: then
  PostgreSQL knows whether there is one more waiting file. This check avoids useless uploads. It does not
  protect the limit when a second process or a late commit is involved.
- **At the commit.** After the record and the audit event are inserted and the file is in quarantine,
  the upload takes the scan-backlog lock, counts again, and commits. PostgreSQL makes a commit visible
  before it releases the lock, and each count uses a new READ COMMITTED snapshot. A rejection rolls
  back and removes the file, like every other failure before the commit.
- **Shared far below the limit.** The commit flushes the log of the database to disk. If every upload held
  the lock alone during that flush, uploads of all owners would be written one after the other. So an upload
  first takes the lock shared. It may commit if at least `max_connections` of the PostgreSQL server places
  stay free after it. After the last such count, only uploads that already hold the shared lock can still
  commit. Each of them uses a connection of the server, so they are at most `max_connections`, on all
  hosts together, and cannot pass the limit.
- **Exclusive close to it.** Otherwise the upload gives the shared lock back by rolling back to a savepoint, takes
  the lock exclusively, and counts again. It then waits for all uploads that share the lock, sees their files,
  and commits alone, so the limit is exact. It never waits for the exclusive lock while it holds the shared
  one, because two such uploads would wait for each other. With the default of 100 connections and 1,000
  files, this starts above 900 waiting files. There an upload can wait twice, first for the shared lock and
  then for the exclusive one. A limit up to `max_connections` always uses only the exclusive lock.
- **Why the lock comes last.** It then never covers the flush of the quarantine directory or the other checks. The
  price is that an upload that is rejected here was already stored once.
- **A process that stops while it holds the lock.** From the check on, PostgreSQL ends the transaction if
  the API sends nothing for 10 seconds. If a frozen process has several uploads that already wait for the
  exclusive lock, each of them gets it in turn and holds it for up to 10 seconds. These uploads fail with `500`,
  and their files are removed when the process continues, or by maintenance.
- **Cost.** One round trip before the body, one at the commit, and one more close to the limit. The statements
  are prepared, so each of the three needs a second round trip on its first use of a connection. A count is
  one statement over the existing indexes on `Status`. It stops at the limit, so it reads at most that many
  entries of waiting files, and at the commit also the upload's own. Other plans are switched off for this
  transaction, because they could read more if the statistics are missing or old. PostgreSQL can also visit dead
  entries of files that were already processed, for example while a long backup keeps it from removing them.
- **Failures.** A count that fails, or a lock that is not granted within the database command timeout,
  rejects the upload with `500`. No metric is used, so the limit does not depend on telemetry.

## Metrics

The code records metrics with the `Meter` API of .NET. Only `Infrastructure/Telemetry` knows OpenTelemetry. If the
operator sets an OTLP endpoint, the API sends the allowed metrics there in the background; otherwise nothing is
collected or sent. No new service is required, and no decision about a file depends on a metric. The
[metrics document](metrics.md) lists every metric and the rules for them.

Some values come from the database or from ClamAV. Reading a metric must not wait for them, so background tasks
measure them and keep the last result in memory. A failed or old result is not reported.

- **`DatabaseSampler`** runs only while metrics are exported. It reads the backlog every minute and the totals of all files
  every 10 minutes, one query after the other on one connection. All queries use existing indexes, and PostgreSQL
  stops them after 5 seconds. With 1 million records, the totals took 0.7 seconds, and up to 4 seconds before the first
  `VACUUM` of the table. The definition of a waiting file is shared with `ScanBacklogService`.
- **`SignatureMonitor`** sends `VERSION` to ClamAV once per hour, also without metrics, because it logs a warning about old
  signatures. The answer is limited in length and time and is read strictly: anything unexpected counts as unknown, never
  as current. Only the version number and the date leave the parser. They change neither a scan nor readiness.

## Request security pipeline

1. Correlation middleware validates one supplied `X-Correlation-ID` or generates
   one.
2. If the direct sender is a configured trusted proxy, the client address and scheme
   come from the last value of its forwarded headers. Otherwise these headers are
   ignored.
3. The authentication selector gives an explicit Bearer header precedence. JWT
   validates issuer, audience, lifetime, signature, and subject; otherwise an
   enabled service credential is compared in fixed time and resolved to its
   passwordless persisted owner identity.
4. Authorization requires an authenticated caller for file routes.
5. Focused rate-limit policies partition authentication by IPv4 address or IPv6 /64
   network, and uploads by user.
6. Controllers pass identity and correlation to focused application services.
7. Database queries include both file ID and owner ID for object access.
8. ProblemDetails responses expose stable codes without sensitive diagnostics.

## Deployment boundary

Docker Compose builds and runs the API/worker, a one-shot migration process,
PostgreSQL, ClamAV, and persistent application storage on one private network. The
API image runs as the .NET base image's non-root application user. Only its HTTP
port is published, bound to loopback by default; PostgreSQL and ClamAV have no host
port mapping.

Compose receives database, JWT, and service credentials through external
configuration and does not bake them into the image. The checked-in `.env.example`
contains placeholders only; production operators should supply managed secrets,
TLS termination, backups, monitoring, and host controls. See the
[README](../README.md) for exact setup.

## Lite mode (planned)

**Lite is planned for v1.3.0 and is not part of any release yet.** Everything above describes Full. This part names only what is
decided; [issue #144](https://github.com/keremy321/FileSentry/issues/144) leads to the work.

The same image will have two modes. **Full** is the default and keeps its behavior and guarantees. **Lite** is optional: an application sends one file and
gets the result in the same request. FileSentry then keeps nothing of it.

| | Full | Lite |
|---|---|---|
| Services | API, PostgreSQL, ClamAV | API, ClamAV |
| Result | Later, through the status of the stored file | In the answer to the same request |
| The file | Quarantine, then clean storage, until it is deleted | Private temporary file without a name, until the answer is sent. ClamAV has its own temporary copy during the scan |
| Callers | Users with a JWT, and one service key | One service key |
| ClamAV is not available | The file waits in quarantine | `503`, and nothing is kept. The caller can send the file again |

So Lite has no database and no migrations, no quarantine and no clean storage, no scanner worker, no storage maintenance, no users,
owners, or quotas, no audit events, and no route that lists, returns, or deletes files. Only facts about the service itself stay in memory,
such as the last self-test of ClamAV and the numbers for metrics.

**The mode is chosen once, at the start.** `FileSentry:Mode` accepts exactly `Full` or `Lite`. Without it, Full starts, and any other value stops
the start. The choice decides which services and routes exist. No service checks the mode later, so code for Lite cannot
loosen a rule inside Full. If the operator sets something that belongs only to the other mode, the service does not start. This applies in both directions;
settings that both modes share are allowed. The routes of the other mode answer `404`. Both modes share the code that receives a file and checks the service key.

**The verdict belongs to exact bytes.** Three SHA-256 values must be equal, otherwise there is no `200`:

1. the one that the caller sends with the file. It is required;
2. the one of the bytes that FileSentry receives;
3. the one of the bytes that FileSentry sends to ClamAV, calculated while they are sent.

The third one matters because the file is read again for the scan. FileSentry cannot check which file the application opens afterwards.

`200` needs a passed file validation and a conclusive, clean scan under the documented scanner contract. Everything uncertain, and content that is known to be opaque
or only partly scanned, is refused. The
[threat model](threat-model.md#lite-mode-planned) says what this does not cover.
