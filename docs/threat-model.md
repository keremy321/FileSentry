# Threat Model

## Scope and security objective

FileSentry protects the application host, stored content, user identities,
ownership metadata, database workflow state, audit evidence, and users who later
download files. Its primary objective is to prevent untrusted upload content from
becoming downloadable before both format validation and a conclusive clean scan.

This model covers the implemented single-host MVP. It does not claim to make
arbitrary documents safe.

## Trust boundaries

1. **Client to API:** JWTs, service-key headers, filenames, MIME claims,
   identifiers, multipart shape, and bytes are attacker-controlled.
2. **API to storage:** only fixed roots and generated internal names may cross this
   boundary.
3. **Quarantine to scanner:** valid-format content remains untrusted.
4. **Scanner response to clean storage:** only the exact complete clean response may
   authorize promotion.
5. **Authenticated user to file:** identity does not imply ownership of a supplied
   file ID.
6. **Application to dependencies:** PostgreSQL, storage, and ClamAV can be slow,
   unavailable, inconsistent, or interrupted.
7. **Source to build and release:** pull-request content, workflow definitions,
   actions, container images, SDKs, and NuGet packages can be tampered with or
   carry known vulnerabilities.

## Threats and implemented controls

| Threat | Implemented control | Remaining risk |
|---|---|---|
| Executable or malformed bytes disguised as an allowed type | Extension allowlist, server-side signature/structure detection, extension-format consistency | Format validation is intentionally bounded and is not a complete parser-security proof |
| Arbitrary ZIP renamed to DOCX | Required Word Open XML package entries and relationships are validated | A structurally valid document can still contain malicious or deceptive content |
| Path traversal or filename injection | Sanitized display name; generated storage name; containment checks under fixed roots | Download clients must still handle filenames safely; framework content disposition is used |
| Oversized or memory-exhausting upload | Streaming multipart reader, actual byte counter, 10 MiB limit, bounded headers/sections | Temporary files of in-flight uploads are bounded per request and by the free-space reserve, not by the owner quota |
| Malware release before scanning | New records start `PendingScan` in quarantine; only `Clean` can download | Signatures can miss novel malware |
| Scanner outage, timeout, or malformed response | Fail-closed `ScanFailed`, bounded retry, no error path to `Clean` | Prolonged outage leaves quarantined files unavailable and consuming disk, up to the free-space reserve |
| Malware detection | `Infected` state, detection metadata retained, stored bytes promptly deleted | Deletion cannot retroactively undo any external copy made before upload |
| Crash while scanning | Durable claims/attempts and stale `Scanning` recovery | Single-host storage remains an availability dependency |
| Crash or power loss while a clean file is promoted | The copy is written under a temporary name, checked against the recorded size and SHA-256, and flushed before it gets its final name in one step that never replaces an entry. The original is removed only after the file in clean storage was verified again and flushed. Every interruption leaves a state from which the next attempt finishes, on one volume or two. An incomplete copy is never served, because its record is not `Clean`. Directly before that, the final name must still belong to the verified file, and that file must not be the original itself, so two areas that lead to the same directory lose nothing; the API does not start with such storage. A temporary copy is removed only if it holds nothing but parts of the original. A file that already has the final name is replaced only when the original is verified and contains all of its bytes; other content is kept, and the promotion fails | Relies on the filesystem and disk keeping flushed data. A worker that lost its database connection just before copying can leave a copy of a file that its owner deleted meanwhile; it is never served, and maintenance reports it. Uploads are not flushed when they enter quarantine, so a power loss soon after an upload can damage the original; the damaged file is then rejected, not promoted. A copy that an older version left with the right size but other content, for example zeros after a power loss, is kept and the file ends as `ScanFailed`. Files that already ended that way are not promoted later; their owner can delete and upload them again |
| IDOR/cross-user access | Owner ID is included in list/get/download/delete database predicates; foreign IDs behave as missing | Compromise of a user's token grants that user's permissions until expiry |
| Credential guessing | Identity password policy, lockout, generic login errors, auth limiter per IPv4 address or IPv6 /64 | In-process rate limits are not shared across multiple instances |
| Forged client address or scheme | Only configured peers can supply the last forwarded address and scheme. No peers are trusted by default. | Proxies must overwrite both headers. Processes on the Docker host may share the trusted gateway address. |
| Service credential theft or confusion | Externally configured strong key, fixed-time comparison, generic failures, Bearer precedence, reserved passwordless owner, and owner-scoped file permissions only | A stolen service key grants access to that service identity's files until rotation |
| Upload flooding | Per-authenticated-user fixed-window limiter | Rate limits are in-process, not distributed |
| Per-owner storage exhaustion | Startup-validated per-owner quota over retained bytes; transaction-scoped PostgreSQL advisory lock per owner, then usage summed under READ COMMITTED before insert; full owners rejected before streaming; strict binding rejects malformed overrides; storage maintenance removes uncharged orphans and expired temp files in `Enforce` mode | Uncharged orphans from unresolved rolled-back commits (at most one upload each) are bounded only by the free-space reserve and the optional total cap while maintenance is `ReportOnly`, failing, or held by the circuit breaker. Usage counts logical file sizes, not filesystem overhead |
| Disk exhaustion across owners or concurrent uploads | Minimum free space (1 GiB by default) on every storage filesystem; worst-case space for temp and quarantine copies is reserved atomically before a body is read, added up per filesystem, and released once on every exit; promotion reserves its second copy and is deferred, never failed or marked `Clean`, when space is low; unreadable free space rejects uploads; optional total cap over all owners, uncharged leftovers, and uploads in progress, enforced for commits under a PostgreSQL advisory lock; one `507` response for every cause, without sizes or paths; downloads, deletes, and maintenance are never blocked; a warning at startup when space is too low | Other programs and PostgreSQL can still fill the same disk. Reservations are in-process, so several API processes sharing a disk are not coordinated. Filesystem metadata is not counted. Overcommitted storage such as thin-provisioned volumes is not detected, nor is a disk shared by an area on the container's overlay filesystem and one on a volume. The total cap does not count deleted files that a running download keeps open; the free-space minimum does. Leftovers are measured at most every 10 minutes, so their count can be too high for that long |
| Unfinished uploads hold reserved capacity, so others are rejected and scanned files wait | At most 5 uploads in progress per owner (JWT user or service identity), checked before capacity is reserved; at most 5 minutes to receive a body; both configurable. After the body was received only the actual size stays reserved. Uploads leave room for one more largest-size file in clean storage, so reservations alone cannot delay promotions | With the defaults one owner can hold up to 100 MiB of reservations (plus up to 50 MiB already written), each for at most 5 minutes plus processing, and can start again afterwards. Several accounts multiply this, and registration limits accounts only by rate per client IP. On a disk or cap with little room left, uploads of others can therefore still get `507`, and promotions can still be deferred by bytes that unfinished uploads have written. Nothing is lost: both resume when the space is released. More free space, network limits, and control over registration reduce this risk. The limits are in-process, not distributed |
| Quota release while bytes remain | Deletion and infected cleanup confirm removal (access-denied is not treated as missing) before recording `Deleted` | Failed persistence after removal over-charges until the owner deletes the record, which fails safe |
| Maintenance deletes a live temp upload | In-process upload registry for the whole upload lifetime; shared lease handle from creation through commit resolution; deletion only after a non-blocking exclusive open succeeds, while holding it; modification time alone never qualifies; startup refused when .NET file locking is disabled | Cross-process protection relies on advisory `flock`, which .NET does not guarantee on network filesystems; storage must be local. On Windows expired temp files are not reclaimed |
| Maintenance deletes committed bytes after an ambiguous commit | Ingestion records `Unknown` before `COMMIT`; ingestion cleanup requires a definite `NotCommitted` from a fresh-connection resolver under the per-file lock; orphan removal takes the same lock non-blockingly and re-checks the row before any unlink; failed-scan retention acts only on committed `ScanFailed` rows it has locked | An `Unknown` committed upload returns `500` while listed and charged; a client retry creates a second charged upload |
| Orphan pass deletes legitimate files after a restore or wrong mount | Default `ReportOnly`; grace period; per-file lock and row re-check; per-area circuit breaker deletes nothing when candidates exceed `MaximumActionsPerPass`; future timestamps are never acted on | A small mismatch below the breaker limit is still removed in `Enforce`; operators must stay in `ReportOnly` after restores until reports agree |
| Quota released while bytes still exist on another volume | Failed-scan retention releases only bytes it observed as a single-link regular file with the recorded size and SHA-256 in the record's own area (a duplicate elsewhere never substitutes) and removed itself, removing any verified duplicate first and counting every removal attempt against the action limit (so a verified record whose unlink keeps failing can delay newer records until an operator fixes it), under roots re-verified before and after removal; missing bytes stay charged; a missing or link parent directory is never confirmed absence (owner delete and infected cleanup fail closed) | A crash after removal and before commit leaves the record charged until the owner deletes it, which fails safe; there is no persistent volume-identity check |
| Ambiguous maintenance configuration enables deletion | `Mode` must be exactly `ReportOnly` or `Enforce`; numeric and combined enum values, unknown keys, and out-of-range values fail startup | Operators can still deliberately choose `Enforce` |
| Links, special files, or replaced roots redirect maintenance | Roots must be non-link directories; entries are classified without following links, and on Linux only entries that `statx(AT_SYMLINK_NOFOLLOW)` identifies as single-link regular files are acted on; links, hard-linked files, directories, FIFOs, sockets, and device nodes are reported, never opened or removed by maintenance; each path's immediate parent (its area directory) is verified as a non-link directory before any unlink; the exclusive temp probe also cannot block on a FIFO and rejects non-seekable handles; retention requires the canonical generated name and the exact recorded size; a link parent never confirms absence | An entry replaced by a special file between classification and the open or unlink is not prevented without directory handles, and neither is root replacement between the final re-verification and the unlink. A file replaced after hashing by different content with the same size and modification time is removed in place of the verified bytes. Links above the area directories are not checked. Readable metadata does not imply readable content, so a regular file whose contents are unreadable can still be removed as an orphan through directory permissions. All of these require local write access to private storage |
| Links, special files, or replaced files reach scanning, promotion, or download | All three open stored files through one function that checks the opened handle, not only the path. On Linux the open does not follow a link in place of the file and does not wait for the other end of a FIFO; type, a single link, and the recorded size are then read from the handle. Missing, unreadable, unsafe, and wrong-size files are separate results, and an error never counts as missing. Rejected files are never served, scanned, or promoted; they keep their bytes and their charge, and scan retries stay bounded. A promotion copies from the file it opened and checked, publishes exactly the bytes it wrote, and removes the original only if its name still belongs to that file. A file swapped in meanwhile is therefore never promoted, cannot block the worker, and is kept with a `ScanFailed` record. After promotion the file in clean storage is opened again and becomes `Clean` only if its SHA-256 is the recorded one. If that file cannot be read at that moment, the record stays `Scanning` and is checked again later with growing delays. The same happens if the quarantined file or its area cannot be read while clean storage has any entry for the file. Downloads give one response for every cause | An entry can still be replaced between the last comparison and the removal of the original, which then removes the replacement; the verified copy is not affected. The scan does not hash what it reads, so a file swapped only for the duration of the scan is not detected. Downloads do not recompute the SHA-256, so a change of the same size in clean storage is served. Uploads still open their own new temp files by path. Links above the file are followed, including an area directory that is itself a link. A promoted file that stays unreadable waits as `Scanning` until it is readable or its owner deletes it, and so does a file whose quarantined original is unreadable while clean storage has any entry for it, or cannot be removed. A second hard link made by another program, such as a backup tool, blocks downloads until it is removed; a file that has one while it is scanned or promoted can end as `ScanFailed` for good, with its bytes kept. Hosts other than Linux are not deployment targets: links and directories are rejected by path before the open, but hard links are not detected and a FIFO can block. Apart from the last three points, all of this requires local write access to private storage |
| Maintenance exhausts memory or time on huge datasets | Streaming enumeration, 500-entry database batches for directory lookups and record pages, at most `MaximumActionsPerPass` (up to 10,000) rows per purge, candidate caps, fixed counters, at most 100 per-item failure logs and 100 log lines per finding type per run, a single global run lock, and cancellation per batch | Run time and database work grow with table and directory size; one run holds a pooled connection throughout |
| Sensitive logs or audit records | Structured controlled fields; no bytes, tokens, passwords, keys, or arbitrary metadata; filesystem exceptions from ingestion, scanning, deletion, promotion, infected cleanup, and maintenance are logged by type only, and a stored file that cannot be opened is logged by record ID and reason, so generated paths stay out of logs | Operators must preserve secure logging configuration and database access controls |
| Audit loss | Audit writes participate in security-relevant persistence and fail safely | Database unavailability also blocks the associated operation. Maintenance changes the filesystem before its audit commits, so a crash in between loses that audit event while the bytes are already gone |
| Direct file exposure | Storage outside web root; no static-file mapping; authorized API streaming only | Host filesystem permissions and backups must be secured operationally |
| ClamAV network exposure | No host port mapping; clamd is reachable only from the private Compose network | TCP has no TLS/authentication and must never be publicly exposed |
| Vulnerable dependency or runtime | Patched Identity/crypto packages and SDK/runtime; fail-closed NuGet audit pinned to nuget.org and full solution coverage; Trivy image gate on fixable HIGH/CRITICAL; Dependabot updates | Unfixed OS CVEs are accepted until a fix exists; newly published advisories fail CI until patched |
| Compromised or moved action/image | Actions pinned to commit SHAs; Dockerfile, test, and scanner images pinned by digest; default-deny workflow token permissions; no persisted checkout credentials; no `pull_request_target` | Compose runtime images (PostgreSQL, ClamAV) still use tags; pinned digests need deliberate updates |
| Committed secret | Gitleaks over full history including merge diffs, failing on findings or a scan that covered nothing; Trivy image secret scan at any severity | Detection after commit still requires credential rotation |
| Weakened scanner configuration | Trivy ignores repository `trivy.yaml` and must report expected coverage; exceptions only via reviewed `.trivyignore`/`.gitleaks.toml` | The `main` ruleset requires these checks and code-scanning results, but a solo maintainer needs no reviewer approval |

## File policy

- Maximum actual streamed size: 10 MiB.
- Accepted: PDF, PNG, JPEG (`.jpg`/`.jpeg`), and Word Open XML DOCX.
- Rejected: empty files, unknown or mismatched signatures, generic archives,
  executable/script types, SVG/HTML, legacy `.doc`, macro-enabled `.docm`, and
  malformed DOCX packages.
- Client MIME type is metadata only and never selects the detected format.

## Audit and correlation

The API returns a validated/generated correlation ID on every request and persists
the upload correlation with workflow state. Controlled audit events record upload,
scan, malware, failure, download, and deletion activity with relevant actor/file
IDs. Storage maintenance adds `OrphanedStorageRemoved`, `FailedScanRetentionDeleted`,
and `DeletedRecordPurged`; audit events are never purged. A crash between an orphan
unlink and its audit insert can lose that one event. The run summary is logged only
after a run completes, so such a crash loses the summary too. There is deliberately no arbitrary metadata JSON or raw-content field.

## Residual risk

A ClamAV clean result means no configured signature or heuristic identified the
content at scan time. It is not a guarantee of harmlessness. Zero-day malware,
malicious document logic, vulnerable parser behavior, phishing, and social
engineering may remain.

Production operators additionally need TLS termination, managed secrets, operating
system least privilege, encrypted and tested backups, monitoring, signature-update
oversight, retention periods, quota sizing, incident response, and dependency patching.
They must also review storage maintenance reports before enabling `Enforce`, and
keep it in `ReportOnly` after any database or storage restore.
Those operational controls are outside this repository's local MVP.
