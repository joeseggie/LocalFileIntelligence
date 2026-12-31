# Database design

Status: initial-release schema and persistence baseline. `database/schema.sql` is
normative and is checked against the cumulative embedded migrations and the
runner-created ledger. LFI-010 through LFI-013 implement the connection factory,
checksummed SQL migration runner, root repository, and root-scoped file-entry
repository. LFI-014 adds scan-run and index-job repositories, tested on the migrated
database for recovery, transaction rollback, and FTS invalidation. LFI-015 adds
external-content FTS5 consistency guards and migration-backed tests. LFI-023 adds
guarded digest writes and invalidation on root disable or loss of access. LFI-024
adds revision-bound exclusion snapshots and edit-time invalidation. LFI-030 wires
these repositories into the worker. LFI-053 adds endpoint credentials and guarded
authorization reads for the IPC dispatcher. Lexical configuration validation does
not authorize or verify filesystem access.

## Data dictionary

| Table | Primary fields and responsibility |
| --- | --- |
| `index_roots` | Integer ID, canonical absolute `path`, unique normalized `path_key`, display name, enabled/status, created/updated/last-scan times, redacted last error |
| `file_entries` | Integer ID/root FK, relative path/key/name/extension/type, size, filesystem created/modified times, seen/indexed times, SHA-256, extraction/index status, deletion flag/error |
| `file_contents` | File PK/FK and revision, extracted text, extractor/version, extraction time, content length |
| `scan_runs` | Root, generation/type/status, start/completion, observation counts, expected policy revision, correlation ID, verified-end marker, redacted reason code |
| `scan_run_gaps` | Per-run counts by allow-listed coverage gap reason; cascades with the scan run |
| `index_jobs` | File/root, type/status/priority/attempts, created/started/completed/next-attempt times, dedupe key, expected revisions, lease, redacted error |
| `path_recheck_jobs` | Active-only normalized relative key, root/job FK, successor, automatic follow-up and pacing state; private to the worker |
| `excluded_paths` | Per-root normalized relative exclusions and recursive flag |
| `settings` | Local JSON-valued configuration and update time; never plaintext credentials |
| `mcp_clients` | Registered profile, unique capability digest, immutable IPC endpoint, credential generation, enabled state, declared locality and activity times |
| `client_root_grants` | Explicit per-query-client/root metadata/content authorization; control rows cannot have grants |
| `agent_sessions` | Reserved persisted UUID session lifecycle; LFI-053 binds sessions only in memory |
| `audit_events` | Redacted operation/outcome/error/correlation, scoped client/session/root references |
| `pending_operations` | Reserved future request/approval state; no initial executor or mutation API |
| `schema_migrations` | Applied version/name/checksum/time; snapshot inserts no ledger rows |

Additional safety fields beyond the supplied minimum are root identities/policy and
index revisions, file identities/revisions/generations, parent path keys, deletion
times, job leases/deduplication, and explicit client-root grants. They address
concurrency, path safety, pagination, and recovery rather than adding product scope.

**No file_chunks, embeddings, model tables, or vector indexes are in the initial
schema.** Phase 10 introduces them through separate reviewed migrations.

## Representation

Use SQLite STRICT tables. Stable root/file integer IDs use AUTOINCREMENT to avoid
reusing an old client-visible ID after deletion. IDs are references, not capabilities;
every lookup is authorized. Session and correlation IDs are UUIDs. IPC profile IDs
are bounded strings validated by the v1 codec.

Migration 0012 keeps existing clients on `query`; new `control` rows must have
`unknown` locality and separate digests and cannot receive grants. An actual digest
or enabled-state change advances `credential_generation`; an explicit generation
write must increase it. Grant and locality updates do not advance it. Declared query
locality is informational and captured at handshake; edits take effect on reconnect.
The dispatcher checks the bound row ID, endpoint, digest, generation and enabled state
in the same read snapshot as up to 32 metadata/content grants and their root enabled
flags. Deletion, rotation, or an enabled-state change invalidates the old session.
Grant rows cascade with client/root deletion. No provisioning or session persistence
is implemented by this migration.

Times are UTC ISO 8601 text with a uniform millisecond form:
`2026-01-01T00:00:00.000Z`. The application validates real calendar values and converts
to UTC before serialization. SQL checks enforce the fixed shape, not full calendar
validation. Consistent precision allows lexical ordering.

Only index_roots stores an absolute path. file_entries/excluded_paths store
root-relative Windows paths with no traversal. The selected root itself is represented
by index_roots; file_entries contains its descendant files/directories. An empty
parent_path_key means a direct child of the root.

Normalize path keys from physically verified paths under the ordinal case-insensitive
Windows policy; preserve display spelling separately. Reject unsupported case-sensitive
directories. SQLite's ASCII NOCASE is not sufficient for Unicode Windows paths.
Entries are unique by `(root_id, path_key)`; hard links remain distinct path entries.
Directory sizes are zero and SHA-256 is null.

Exclusions preserve display spelling but match binary equality of normalized keys.
Recursive rules also match descendants in the range from `key + '\'` (inclusive)
to `key + ']'` (exclusive), not separator-prefix siblings. Rules are limited to
256 per root and 32,768 UTF-16 code units across normalized paths. Exact directory
rules may leave children with a `parent_path_key` that has no visible row. Those
children are still available by their explicit parent key. Use a recursive rule
to exclude the entire subtree.

Rules use enumerated long names, not 8.3 aliases. Neither Unicode normalization
nor hard-link alias expansion is performed. NTFS and .NET case mapping may differ;
select a verified on-disk spelling rather than assuming a typed alias will match.

LFI-021 preserves the native name and observed file ID without deduplicating by
path key. The volume's case-folding semantics can differ from .NET's. In LFI-022,
conflicting native IDs or ordinal spellings for the same key in one generation
leave the first observation untouched and count as a coverage gap. A conflicting
directory's subtree is skipped; safe siblings can still be collected.

LFI-022 takes logical file length and creation/last-write times from the verified
handle, not the directory record, which may be stale for another hard-link name.
FILETIME zero is `1601-01-01T00:00:00.000Z`; out-of-range times and negative file
lengths are gaps. `volume_file_identity` is the handle's 64-bit volume serial
(16 lowercase hexadecimal digits), a colon, and the 128-bit file ID in the same
lowercase `N` format as the enrolled directory ID. Treat it as opaque machine-local
metadata, not an authorization token or an identity guaranteed across reformat or restore.

The file-entry repository canonicalizes relative path separators and derives the
case-insensitive key, parent key, name, and extension. It scopes lookups and mutations
by root ID. Upserts preserve IDs for an existing root/path pair; explicit rename
preserves the source ID within one root. Meaningful metadata changes advance the file
and root index revisions, clear cached hashes, reset processing state, and invalidate
revision-bound content transactionally. A directory's revision can advance when a child
rename changes the directory's own last-write time. Repeated unchanged observations update
last-seen metadata and the root index revision without invalidating content. Tombstones
remain addressable by root/path for idempotent resurrection, while directory-child
queries omit them and use bounded keyset paging through an index on
`(root_id, parent_path_key, is_deleted, path_key)`. Renames of directories with live
descendants are rejected until descendant paths can be updated atomically; tombstoned
descendants do not block a rename and stay addressable at their original paths.

`content_length` counts UTF-16 units, not bytes. SHA-256 is lowercase 64-character
hex over the unnamed `$DATA` stream; alternate data streams are excluded from both
the digest and future duplicate comparisons. The digest is tied to the observed
file revision and is cleared by metadata invalidation. `ntfs_change_time_ticks`
stores the raw Windows `ChangeTime` FILETIME value from the verified file handle,
without rounding to milliseconds. It is null for directories and observations
without a native marker. A change to this value advances the revision even when
size, identity, creation time, and last-write time are unchanged. Only a
revision with a native marker can receive or reuse a digest.

## Connections, migrations, and backup

Enable `foreign_keys=ON` and `busy_timeout=5000` on every connection. Set WAL outside
a transaction and verify it. Start with `synchronous=FULL`. Use one serialized writer,
bounded readers, and short transactions; never extract or hash while holding a write
transaction.

The factory serializes lease opening and closing so validation cannot race the last
connection's WAL sidecar cleanup. Queries and transactions on open leases can still
run concurrently.

Resolve an explicit non-roaming/non-synchronized owner-restricted directory before
writing. DB, WAL, SHM, logs, and backups inherit the same restrictions. Do not use the
working directory or a client-supplied database path.

The LFI-010 factory currently enforces Local Application Data on Windows, checks known
sync-root environment variables and Windows ACL ownership/access, and holds directory
and database handles to prevent replacement while it is in use. It cannot detect
arbitrary unregistered sync software; service enrollment must add a trusted per-owner
location policy before claiming that such locations are excluded.

On Windows, factory initialization retries only `SQLITE_IOERR_TRUNCATE` up to 60
times with cancellable 50 ms waits. This accommodates SQLite's WAL shared-memory
reset when Windows retains a terminated process's mapping after signaling exit.
Each attempt disposes its SQLite connection and revalidates storage access and
identity; persistent errors are returned, and sidecars are never manually removed.
See the [upstream Windows WAL report](https://sqlite.org/forum/info/ba7afbd0e81501118563617430fe06d0aca052e55ece2b0d457f8e16fcf85bba).

Migrations are ordered, immutable, and SHA-256 checksummed over their UTF-8 SQL.
`schema_migrations` is owned by the runner. It takes the serialized writer lease, makes
a same-directory SQLite backup before upgrading a database with an applied version, and
applies pending migration SQL and ledger rows in a transaction. Backup failure,
version gaps, checksum mismatch, unknown schema objects, corruption, and unsupported
newer versions fail without resetting the database. Backups are retained; cleanup and
retention policy are not implemented.

The design snapshot matches the cumulative schema from embedded migrations 0001-0014
plus the runner-created ledger table. Integration tests compare normalized SQL for
each object and exercise fresh/repeat/upgrade/rollback/reopen/concurrent-lock cases
on actual temporary files. In-memory design tests do not prove WAL or production
migrations. The worker applies them before reading roots or recovering jobs and scans.

The worker holds an exclusive `index.db.worker.lock` handle in the guarded data
directory before SQLite opens. The file stays in place after exit; its open handle,
not its presence, indicates ownership. The worker discards neither database nor
sidecars on failure. `CreateAsync` for offline fixture setup does not honor the
worker lock and must not be used to write concurrently with a live worker.

## Transaction invariants

**Scan:** `StartAsync` binds the run to its root, generation, current policy revision,
and correlation ID in the transaction that sets `scanning`. State updates may
leave `scanning` but cannot reenter it; closing or recovering the old run is a
prerequisite to starting a new generation. Metadata and hash writes check the
bound running row and current enabled, `scanning` root. The collector also checks
the context at both bookends. Discovery alone writes no rows.

The `files_*` counters include eligible directories but not the root, intentional
policy skips, or root-wide stops. An accepted first observation counts as discovered
and processed in the same transaction that inserts the row or advances its
`last_seen_generation`. Replays grant no credit. Each gap (including a skipped
subtree or normalized-path conflict) counts once as discovered and failed. The
runner checkpoints cumulative per-reason counts after every 64 new gaps and
flushes the tail at finish. The repository applies only increases per reason for
the bound run, even if the current root policy changed. A hard interruption can
lose the uncommitted gap tail, but committed counts survive and
`discovered = processed + failed` for new runs. Gap checkpoints do not bump
`index_revision`.

The collector cannot finalize or sweep. Only `RootScanRunner` issues sweep evidence
after a gap-free native end with root identity, policy, and context rechecked.
`CompleteAsync` matches the running binding, enabled `scanning` state, current
generation and policy, zero failures/gaps, and durable discovered/processed counts
matching the walk's first credits. Even an empty walk needs verified exhaustion.
A state or policy race prevents a sweep, including a rule narrowed just after the
walk. Completion atomically commits the verified-end marker, status, root
`last_scan_at`, and tombstones only live unseen eligible rows. Both rows marked
`excluded` and current rule matches are protected. Tombstoning bumps the file
revision, resets hash/index time and processing state, and invalidates content and
FTS. Cancellation or rollback cannot partially sweep.

The counters describe observations, not live-row cardinality or a filesystem
snapshot. Non-scan mutations do not adjust them. File rechecks publish only in
the captured generation and never while a scan of that root is running. Partial
coverage retains prior rows without asserting that particular descendants are
accessible. LFI-063/075 must check live access, visibility, revisions and grants
before exposure.

Hash-only busy, changed, failed, or deferred attempts do not block metadata
completion and are not persisted as scan gaps. `HashCoverageComplete` is
attempt-local; authorized eligible file rows can show a missing digest but cannot
reconstruct past hash outcomes. A root-wide failure such as volume loss still
stops the scan.

One short transaction per metadata observation detects directory conflicts before
descent. Under `synchronous=FULL`, unchanged last-seen updates can still flush the
WAL and bump the root index revision. First credits piggyback on those writes, and
digest publication keeps its separate transaction and revision bump. This slice
does not coalesce query-visible revision changes or hold the writer across a walk
or hash read. A case-only directory rename can invalidate unchanged descendants'
digests and content, requiring their bytes to be reread in hash mode.

The default test covers multiple pages with 300 files. On fixed NTFS, the opt-in
1,000-file fixture reports initial and repeat collection times with an exclusion.
The separate 10,003-row fixture measures sparse and dense rule edits and the
verified unseen sweep with cached content and FTS. It includes a marked exclusion
and a rule match without a marker:

```powershell
$env:LFI_RUN_PERFORMANCE = '1'
dotnet test tests\LocalFileIntelligence.IntegrationTests --configuration Release --no-build --filter 'FullyQualifiedName~MeasureMetadataCollectionAcrossDirectoryPages|FullyQualifiedName~MeasureRecursiveExclusionReplacement' --logger 'console;verbosity=detailed'
Remove-Item Env:\LFI_RUN_PERFORMANCE
```

On the same fixed NTFS volume and .NET SDK 10.0.404, the 1,000-file fixture took
23.839 s initial / 35.837 s repeat before LFI-025 and 20.722 s / 20.382 s after.
The fixture switched to typed cancellation to close its manually started runs
outside the unchanged collection timing window. The 10,003-row fixture measured
30.2 ms for sparse rule replacement, 453.4 ms for dense replacement, and 394.7 ms
for the verified completion transaction sweeping 10,001 eligible rows. These
single-run synthetic timings are baselines, not performance guarantees.

Starting a run advances the root's `index_revision`. Finishing or recovering also
advances it and updates the root's `last_error` only if still enabled and `scanning`
at that generation. In the table, `ready/pending` means `ready` after an earlier
success, otherwise `pending`. Transient failures leave otherwise-current queued
work eligible; on an `error` root only root-level scan/reconcile work is eligible.
No non-success result advances `last_scan_at` or triggers the purge associated with
an explicit disable, offline, or access-denied state. A typed binding loss can
fence the cache as described below.

| Trigger | Stored reason code | Scan status | Root effect |
| --- | --- | --- | --- |
| Verified exhaustion and successful commit | None | `Completed` | `ready` |
| Registration absent | `root_not_found` (reported, not persisted) | No run | None |
| Registered folder missing, renamed, or delete-pending | `root_missing` | `Failed` | `error`; cache fenced only with confirmed binding loss |
| Root access, identity, safety, volume, or filesystem failure | `root_access_denied`, `root_replaced`, `root_unsafe`, `volume_unavailable`, `unsupported_file_system` | `Failed` | `error` |
| Durable counts or gaps disagree with evidence | `progress_mismatch` | `Failed` | `error` |
| Caller cancellation | `cancelled` | `Cancelled` | `pending` |
| Ineligible root, stale policy/context, or exclusion mismatch | `root_ineligible`, `policy_changed`, `scan_context_stale`, `exclusion_policy_mismatch` | `Incomplete` | `ready/pending` |
| Read, protocol, consumer, or deadline failure | `policy_read_failed`, `scan_context_read_failed`, `native_protocol_error`, `native_io_failed`, `consumer_failed`, `deadline` | `Incomplete` | `ready/pending` |
| Coverage gaps without another failure | `coverage_gaps` | `Incomplete` | `ready/pending` |
| Checkpoint or terminal write failed without a known `error` diagnosis, and cleanup could commit | `write_failed` | `Incomplete` | `ready/pending` |
| Prior owner stopped without finishing | `interrupted` | `Incomplete` | `ready/pending` |
| Historical free text | `legacy` (read only) | Preserved | None |

After a terminal write failure, the runner attempts one bounded non-success
finish without sweeping. It retries any known `error` diagnosis, including
`progress_mismatch` detected during completion, rather than reopening the file job
gate with `write_failed`. If the retry also fails, the exception propagates and
the still-running scan retains its committed observations and gap checkpoints.

`GetLatestAsync` returns a root-scoped snapshot of committed status, UTC times,
counts, correlation ID, verified-end marker and reason/gap codes. New runs never
fill the legacy path or error-message columns. Migration 0007 preserves legacy
rows and counts without certifying exhaustion; legacy running rows cannot receive
new observations or completion evidence. Only call `RecoverInterruptedAsync`
when the previous owner has stopped. It preserves rows, progress and the last
successful scan time and is safe to retry. Finish and recovery reject times before
start. On startup, `TryRecoverInterruptedAsync` defers a future-dated running scan
without changing it. The worker counts the deferral, skips that root until a later
restart with a valid clock, and still processes other roots. Multiple running rows
for one root are a data error, not a clock deferral.

**Metadata/hash:** verify actual file identity/size/time and root policy. Increment the
file revision on change, clear stale SHA-256, and invalidate content in the same
metadata transaction. The inline hasher verifies native identity, size and times
through the end of the read and closes its handle before waiting for SQLite.
Hash admission and publication independently require the expected file and policy
revisions, a live file row from the same running generation, and no matching
exclusion. Publication changes only the digest and root index revision. The
reserved `hash` job type is not executed;
a future job must use its own lease guard in addition to the file/policy predicate.

**Exclusions:** The service's owner edit and the in-process `ReplaceExclusionsAsync`
share the rule/revision and invalidation transaction. Direct SQLite edits are
unsupported: they do not update policy history or invalidate cached data.
The repository checks the expected revision even for a no-op. A replacement with
the same normalized keys and recursive flags leaves the saved spellings and
revisions unchanged, regardless of case, slash style, or input order. A changed set
and its root policy and index revisions commit together with updates to existing
live rows. Marked rows become `excluded` and lose their digest, last-indexed time,
revision-bound extracted content, and FTS terms. Previously excluded live rows
that no longer match return to `pending` without restoring derived data or
resurrecting tombstones. The owner transaction checks the revision, binding record
and control credential, visits disjoint indexed points/subtrees on
`(root_id, path_key)`, and limits atomic mark/reset writes to 50,000 distinct live
rows. It does not charge unchanged coverage or tombstones. An edit that exceeds
the cap leaves rules, entries, FTS and jobs unchanged. Otherwise an effective
edit cancels stale path work and admits a new-policy reconciliation marker in
the same transaction if the root is eligible. `get_root_exclusions` reads the
revision and rules in one deferred transaction.

Malformed persisted rules stop scans and block owner IPC edits. The separate
in-process repair at the current
revision can repair those rows without re-enrolling: replace the invalid set with
validated rules and sweep that root's live `excluded` rows for unmatched entries,
since the prior ranges cannot be trusted. Storage and database errors are not
repaired this way. The atomic edit may stall the single writer for a large subtree
or a repair, but other transactions cannot see new rules while old derived data
remains eligible.

**Local settings:** `settings.local_index_settings` is the fixed-name JSON row
with `schemaVersion:1`, whole-number `intervalMinutes` (30-120), and a nonzero
GUID `revision`. A missing row is a 30-minute default at the zero revision.
Effective changes write a new revision and UTC `updated_at` under the bound
credential and revision in the writer transaction. The 4 KiB decoder separates
malformed v1 from unidentifiable or unsupported formats; only malformed v1 can
be reset by explicit owner confirmation. Storage errors are not repair evidence.
Read fallbacks do not write rows. No schema migration was needed.

Metadata writers check the current rule predicate in their write transaction;
file jobs and child paging reject both matching rules and marked rows. Child paging
also requires an enabled root in pending, scanning, ready, or paused state. Internal
`GetByIdAsync` and `GetByPathAsync` return raw rows, not authorization decisions.
Future metadata, browse, content, and job producers must enforce the same
predicate and current policy before serving or publishing results.

**Content:** set the current file to indexed/extracted and insert the matching
`file_contents` revision in one transaction. Replace extractor/version, text, length,
and timestamp together with `UPDATE`, or delete and reinsert in one transaction.
Inserting a second row for the same file fails before conflict resolution, even with
`REPLACE`, upsert, `OR IGNORE`, or `ON CONFLICT DO NOTHING`. Eligibility is enforced
on insert and update; the composite FK rejects mismatched revisions. A content row
cannot change its file ID, even through a rowid alias, and a file entry cannot change
its root in place. Entry invalidation deletes cached content; FTS triggers remove
indexed terms. With foreign keys enabled, `REPLACE` conflict resolution on
`file_entries` cascades deletion of displaced content and its terms whether the
conflict is on the file ID or `(root_id, path_key)`.

**Root state:** disabling a root or setting it to `offline` or `access_denied`
cancels active jobs and transactionally clears cached digests and extracted content.
An enabled pause cancels active jobs and rejects new work until it resumes but does
not purge digests or revoke read consent. Future queries must enforce live access
and grants. Removing a root cascades through entries, content, scans, jobs,
exclusions, grants and pending requests. Logical purging is not physical secure erase.

**Jobs:** active work is unique by root/type/dedupe key. File-specific jobs cannot name
a file belonging to another root. Only running jobs hold a lease; claims and lease
recovery are atomic. Lease durations range from 1 ms to one hour. Completion and retry
require the current lease owner and attempt, with `started_at <= transition_time < lease_until`
at the stored UTC millisecond precision. With a valid lease, both transitions recheck
root state, policy and file revision, cancelling stale work even on its final attempt.

For legacy jobs the supplied retry time must be at or after the failure time,
even when unused, and `error_message` stores the last recorded failure reason when
available. Initial enqueue may specify an already-due time. For typed path jobs,
LFI-043 records allowlisted outcomes and sets `next_attempt_at` to the settlement
time plus 30 or 60 seconds after the first or second retryable failure, or the
current path cooldown if longer. Three attempts include the initial claim.
Non-final expiry counts the expired attempt and requeues current work at recovery
time without changing `error_message`. Final expiry records `lease_expired`.
Explicit cancellation does not require a lease or an ordered timestamp.

Startup and dispatch claims share expiry recovery. The dispatcher claims only
typed path rechecks. An active recheck is an opaque-key `reconcile` row with a
`path_recheck_jobs` payload: a normalized relative key, a successor flag,
automatic-follow-up and pacing flags, and the cooldown. A composite FK binds
the job and root, and `(root_id, path_key)` is unique for active payloads.
Terminal transitions retire the payload; deleting a job cascades it. Terminal
history has no path-derived key. Legacy claim, complete and retry do not settle
typed jobs.

Admit at most 32 path slots per root and 992 across roots. An admitted queued
match keeps its due time and attempt count; a running match records a durable
successor. A non-final requeue merges demand into the same slot. Completion,
failure, or final expiry can replace it with a fresh, zero-attempt successor
even when a root marker is queued. Cancelling a stale owned attempt also
preserves a pending successor if the root and policy still allow retaining
that key. It is due at settlement plus the existing cooldown, and an active
scan blocks its claim. A failed job's successor waits through the 60-to-300-second
failure cooldown. Without a successor, a committed dispatch failure creates
a nonclaimable pacing-only slot tagged with its allowlisted reason; final
expiry without a successor does not. Pacing-only slots can accept new demand
without shortening the delay and expire without another terminal row.
Admission can evict only unused failure reservations at least 60 seconds old,
never batch matches or quiet-window reservations. Capacity deferral is atomic.
Pause, revocation, policy changes and explicit cancellation discard affected work.
See [ADR-020](decisions/020-durable-path-rechecks.md).

File publication rechecks the owned, unexpired attempt, root state/policy,
generation/no active scan, captured revision or absence, and inventoried
ancestors. It stamps the current generation and binds a new digest to the written
file revision. File, job and successor changes commit together. An identical
same-generation replay with no digest change leaves both revisions and the
last-seen timestamp unchanged. A failed hash job can coexist with current verified
metadata, but cannot publish a digest from the failed read. A fault leaves outstanding
leases to expire. After a clean drain, cooperative stop cancels the owned row and
replaces still-current work with a new ID, keeping the due time, cooldown, prior
reason and charged attempts other than the interrupted attempt.

Coverage gaps, inconclusive or unsafe-to-target hints, verified attachment and
per-root periodic scheduling can queue the exact `reconcile` marker with dedupe
key `root-reconcile`, null file/revision, and no path payload. This is the only
new work admitted on an enabled `error` root. Admission retires conflicting stale
markers. A queued marker acknowledges the captured request; a legacy running row
does not. Startup recovers expired legacy leases as before.

The dispatcher excludes the exact reserved marker from generic claims, consumes
it as `completed`, and starts its scan in one writer transaction. A consumed
marker records dispatch, not successful coverage. One newer request can queue
while the scan owns execution. Scan finalization and sweeping do not depend on
job bookkeeping. After verified completion, guarded bookkeeping on the serial
dispatcher (or during startup before dispatch) retires prior same-policy floors,
including expired ones. The `jobs_root_pacing` partial index excludes retired
outcomes and unrelated jobs. Reset seeks by root and policy without a time
cutoff; floor lookups also seek by live due time. UTC determines whether an
unretired floor is active, not which scan or failure came first. A same-policy
successor waits at least 30 seconds after runtime completion; transient retries
carry their charged attempts and due time into queued demand. Terminal failures
and coverage-only attempts leave a 30-minute floor in `next_attempt_at` on the
outcome row, with an allowlisted `error_message`. Delayed new demand still
acknowledges `Queued`. Pending requests use the active dedupe index and the
cadence anchor seeks the latest root generation.
See [ADR-021](decisions/021-root-reconciliation-dispatch.md).

**Scoped revisions:** increment each affected index_roots.index_revision in the same
transaction as query-visible changes. API indexRevision is the sum for the requested,
authorized root set, bound to its grant fingerprint. Do not expose a global activity
counter for other clients' roots. Offset pagination is best effort unless the client
provides expectedIndexRevision; mismatches require restarting.

## Index status snapshots

The worker's in-process status read uses one guarded, unpooled, read-only lease
and one deferred transaction. It captures the worker phase, startup observations,
and UTC evaluation time before reading. Of the runtime observations captured
before and after the read, it uses the newest one compatible with the captured
scan's correlation and status. Terminal probes are matched to the captured
policy. Results use the captured lifecycle even when the pass reaches idle
during the read; shutdown prevents success publication.
The projection contains IDs, state, revisions, counts, UTC times, correlations,
and allow-listed codes, not names, paths, physical identities, document data,
dedupe keys, lease owners, or stored error text.

At most 32 registered roots are reported. Inventory counts 64-bit persisted file
and descendant-directory rows by `pending`, `indexed`, `failed`, and `inaccessible`;
it omits tombstones, exclusions, and rows below the visible generation floor.
Enabled `pending`, `scanning`, `ready`, and `paused` roots are counted only with a
current cache. A fenced root reports `CacheFenced` while enabled.
Disabled roots (even if paused) and enabled `offline`, `access_denied`, or `error`
roots report `NotCounted` with the reason and no numbers. This does not imply a
purge: an ordinary error retains rows and FTS content and allows a later root
scan. The owner inventory subtotal includes only counted roots. A real
empty store reports zero, not missing data.

Each root reports its latest committed scan generation and bounded gap counts.
A future start or still-held startup clock-skew deferral takes precedence over
`Stranded`. A latest running scan is `Active` only if its correlation matches
the active startup or runtime observation. A matching uncommitted finish is
`Stranded`. With neither observation, a running scan is `Observed` during
indexing or if runtime observations changed during the read, and `Stranded`
otherwise. A committed terminal status takes precedence
over an old finish observation. Recovered `interrupted` scans are terminal, not
stranded, but still degrade health while latest. Metadata is verified only with
`verified_end`; active scans are in progress and known non-successful coverage is
incomplete. Legacy or unverified completions are not proof of coverage. Hash
coverage is separate and reported only for the matching in-process attempt. If
clock skew defers recovery after an uncommitted finish, the matching running row
still reports that attempt's reason and hash coverage when known. A terminal
runtime root preflight can degrade health with a typed reason under the current
policy until verified access or revocation. A proven binding loss changes root
status and inventory but does not commit a scan at preflight.

| Scan reason classification | Codes |
| --- | --- |
| Degrades enabled-root health | `root_missing`, `root_access_denied`, `root_replaced`, `root_unsafe`, `volume_unavailable`, `unsupported_file_system`, `policy_read_failed`, `deadline`, `consumer_failed`, `native_protocol_error`, `native_io_failed`, `scan_context_read_failed`, `exclusion_policy_mismatch`, `write_failed`, `progress_mismatch`, `interrupted` |
| Incomplete coverage only | `root_ineligible`, `root_not_found`, `policy_changed`, `scan_context_stale`, `coverage_gaps` |
| Cooperative cancellation | `cancelled` |
| Unknown coverage | `legacy` (redacted historical text) |

| Gap classification | Codes |
| --- | --- |
| Expected policy/limit gap | `depth_limit`, `unsupported_name`, `unsupported_case_sensitivity`, `unsupported_entry_type`, `reparse_not_followed`, `placeholder_skipped` |
| Degrades enabled-root health | `child_denied`, `child_busy`, `child_replaced`, `directory_vanished`, `file_vanished`, `invalid_metadata`, `normalized_path_conflict` |

A failed scan status independently degrades an enabled root. Enabled roots also
degrade for a cache fence, offline, access-denied or error state, storage overlap,
and stranded or clock-skewed runs. Degradation takes precedence over unknown health, such as a
root not yet evaluated by startup or a legacy terminal result. Pause, disabled
state, expected coverage gaps, incomplete hashing alone, and cancellation do not
by themselves degrade health.

Job buckets are per-root `queued`, `running`, `completed`, `failed`, and
`cancelled`, summed across roots for owner totals. A running row represents a
persisted lease, not active execution. Its lease is expired at or before the captured
UTC time at stored millisecond precision. Expired running leases degrade health;
historical terminal jobs do not. Failed rows distinguish `lease_expired` from
other failures without returning error text. Reporting does not change any row.
Queued counts include root markers, due or delayed path rechecks and nonclaimable
quiet-window and failure reservations with no demand. Both exhausted `hash_busy`
and `hash_read_failed` increment `FailedOther` even if verified metadata was
published. Runtime scan dispatch and coverage-only rows count as `completed`;
terminal root failures count as `FailedOther`. Use the scan and verified-end flag
for coverage, not job counts. History can grow without retaining active payloads.
Root `index_revision` is for later scoped metadata aggregation, not job or
lease-time freshness.

Indexed batches admit at most 1,024 entries, jobs, or scan history rows per step.
Invalid data encountered by the projection (including a non-latest running scan,
unknown stored codes, or invalid rules used for inventory) fails the whole read,
not just one root. The startup pass uses the same root cap; if the health observer
ever sees more distinct roots, it rejects status reads for that host without
stopping indexing. The read has a 3-second cooperative budget, including time
waiting for a reader slot, and a health-only 1-second SQLite busy and command timeout.
A native step may overrun; an expired read cannot publish success.

The owner dashboard read uses the same inventory and health rules but reads
only each root's latest scan, running scans via the partial `scan_runs_running`
index (migration 0013), and queued/running jobs via `jobs_ready`. It admits at
most 32 running scans and 1,024 rows of each active job status, checking one extra
row for overflow before returning exact counts. A cap violation, non-latest
running scan or invalid active lease fails closed as unreadable. Revisit the
active-job bound for new producers. The dashboard does not validate old terminal
history; the full in-process projection still does, and query `get_index_status`
remains unwired. Inventory work still scales with stored entries and shares the
same cooperative budget and reader pool.

The [owner activity read](decisions/029-owner-activity.md) is a separate short
snapshot; it does not aggregate inventory or read full status history. Pages
seek on descending scan/job IDs. Migration 0014 adds `scan_runs_activity_candidates`
and `jobs_activity_candidates` so the failure filter reads at most four times
the requested page size plus one indexed candidate, with bounded gap, policy,
and pacing lookups. A continuation can follow an empty page. Only typed failure
categories leave Storage; no legacy text, path payloads or file IDs are projected.

On Windows x64, fixed NTFS, and .NET SDK 10.0.404, the opt-in
`MeasureIndexStatusOnSyntheticStore` fixture returned exact counts in warm reads:
568 ms for 100,000 synthetic files alone and 946 ms with 100,000 completed jobs
and 100,000 completed scans added to the same root. Each read traverses both
histories, so growth can exhaust the deadline despite bounded batches. These are
single-run timings from the full read, not latency or polling CPU guarantees.

## Root cache fencing

`cache_state` is `current`, `pending`, or `invalidated`. The fence and its scan
generation are set atomically with the typed loss outcome and cancellation of
active path slots. Pending roots cannot dispatch or publish file work. Error
and fenced roots are hidden from direct-child listing and owner inventory; ID
and path lookups used internally by the worker remain raw.

While pending, the dispatcher seeks by `(root_id, id)` in a partial index of
entries with a digest, index time, or indexed/extracted state. Batches revise up
to 128 rows subject to the 4,194,304 UTF-16-unit text limit. Revision triggers remove
content and FTS in the same transaction. The batch that finds no remaining
candidates commits `invalidated` and allows scan dispatch again, without
resetting root pacing. Repeated proof at the same generation does not restart
an empty drain. Explicit disable/re-enable does not clear a fence.

A newer verified scan of the same binding and policy updates the cache to
`current` and sets `visible_generation_floor` to the scan generation. A scan
with expected gaps can do this only after revalidating native end and matching
durable progress and gaps. It stays incomplete and does not sweep.
Both content-write guards and inventory queries enforce the floor; verified
observations can advance it for individual rows via `last_seen_generation`.

## FTS5

`file_contents_fts` is an external-content FTS5 index over `file_contents.extracted_text`,
with `file_id` as rowid and `unicode61 remove_diacritics 2`. Insert/update/delete triggers
keep the index and base table synchronized; application code must not write directly
to the virtual table. Tests must query actual MATCH results after updates, deletion,
revision changes, and root revocation or removal. The external-content `rank = 1`
integrity check verifies the index against the base table.

LFI-075 joins MATCH rowids through `file_contents`, `file_entries`, `index_roots`,
and `client_root_grants`, filtering on current revision, eligibility, exclusions,
cache state, visible generation, and current content grants in the ranking
snapshot. It bounds and live-verifies the full eligible file inventory before
ranking, then restricts statistics and MATCH to entries whose paths and stored
text witnesses still match in the ranking snapshot. It binds quoted literal
expressions, ranks by scoped BM25 then file ID, and reads page excerpts only
after corpus verification. Before releasing data, the service checks stored
content and authorization.

To compute scoped document counts and average token length without reading
corpus text, the service validates one packed FTS5 varint per eligible row
from `file_contents_fts_docsize`. This is a read-only exception tied to the
shipped single-column FTS configuration. Missing or malformed sizes fail
closed. Per-phrase frequencies and ranked MATCH use the same eligibility
predicate; neither uses global BM25. See
[ADR-033](decisions/033-grant-scoped-content-search.md) for the provider boundary.

## Authorization and retention

Clients start disabled with no root grants; content grants cannot exceed metadata
grants. Locality is client-declared `local`, `cloud`, or `unknown`, not verified proof
of model execution. Capabilities are random secrets stored only as hashes in SQLite
and protected by DPAPI in client-local storage.

Sessions and audit events are scoped and redacted. No file text, queries, secrets, raw
protocol payloads, or absolute paths in audit/error messages. Tombstones are
eligible for deletion after seven days. After the startup pass and at most once per
minute thereafter, the dispatcher uses a shared 256-row budget per transaction.
It removes file-bound jobs for the oldest eligible tombstones first, then uses
the remaining budget to remove tombstones that have no jobs. Large job histories
can span multiple batches. This uses no queue slot or filesystem operation and
does not change inventory revisions. Historical totals can decrease; root markers
and path slots are not removed. Audits are designed to cap at 30 days or
100,000 rows. Explicit checkpoint, backup and free-page handling are deferred to
LFI-092; this is not secure erasure.

pending_operations is reserved only. Its approval metadata constraint does not
implement secure approval or authorize execution. The initial app ignores pending
requests; a future ADR must define user confirmation, target revalidation, expiry,
idempotency, cancellation, audit, and request -> approval -> execution transitions.
