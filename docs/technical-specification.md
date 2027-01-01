# Local File Intelligence - technical specification

**Status:** Proposed architecture baseline supplied by the owner.
**Platform:** Windows 11. **Runtime:** .NET 10 / C#.
**Desktop:** WinUI 3 + CommunityToolkit.Mvvm.
**Database:** SQLite + FTS5. **Agents:** Multiple MCP-compatible clients.
**Processing:** Local only. **Scope:** Explicitly selected folders.

## Product objective

Index selected folders, collect file/directory metadata, calculate SHA-256, extract
supported content locally, provide full-text search, and expose controlled intelligence
to multiple agents. The indexing service must operate independently of the desktop.

Phase 0 is the engineering foundation, not the first working-index product milestone.
Avoid generating the entire application in one pass. Implement and validate one bounded
vertical slice at a time.

## Architecture and contracts

The nine components are Core, Application, Contracts, Storage, Infrastructure, Indexer,
WindowsService, Desktop, and McpServer. Their responsibilities/dependencies and the
pipeline are defined in `architecture.md`. Desktop/McpServer use authenticated Named
Pipes, never SQLite directly. Each agent launches a separate stdio process.
LFI-050 defines the [internal v1 IPC wire contract](ipc-contracts.md) and codec;
LFI-051 hosts bounded local query/control pipes. LFI-053 verifies both pipe
identities, enforces endpoint-specific credentials and rechecks reply authorization.
Normal deployments cannot provision credentials yet. LFI-061 wires a compact
owner-only dashboard status operation at IPC 1.1. LFI-064 exposes separate,
redacted scan/job pages at IPC 1.2 with a headless client controller. LFI-062
wires owner root controls; pause, raw file reads and the full health
history projection are not exposed. The headless LFI-063 slice also wires
grant-scoped [indexed directory browse](ipc-contracts.md#directory-browse) at
1.0 and later in major 1. It serves verified metadata and does not read file contents; the
rendered explorer still depends on the WinUI shell.
LFI-066 adds local settings/exclusion edits at IPC 1.2; the rendered settings
page remains unwired. LFI-075 and LFI-076 serve grant-scoped [content
search](ipc-contracts.md#content-search) and [metadata search](ipc-contracts.md#metadata-search)
at IPC 1.0. Desktop offers both modes with root filters, metadata-only extension
filters, and cancellable best-effort paging. Full-text extension filtering needs
a negotiated, ADR-backed request change. Production extraction (#45), installed
credential provisioning (LFI-083) and the Phase 7 gate remain open.

The architecture decisions are indexed in `decisions/README.md`. They cover native
UI, runtime, service identity, SQLite/FTS5, IPC, MCP stdio/process isolation, selected
roots, local processing, reconciliation, SHA-256, read-only tools, MVVM, and deferred
semantics.

## Initial persistence

The normative initial design is `database/schema.sql`, described in
`database-design.md`. It contains `index_roots`, `file_entries`, `file_contents`,
`scan_runs`, `index_jobs`, `path_recheck_jobs`, `excluded_paths`, `settings`, `mcp_clients`, `agent_sessions`,
`audit_events`, reserved `pending_operations`, and `schema_migrations`.
`client_root_grants` is an explicit authorization addition. Version/generation/lease
columns make interrupted work and concurrent clients safe.

`file_entries` are unique by `(root_id, path_key)`, include both directories and files,
and store paths relative to their root. Use UTC ISO 8601 timestamps. External-content
FTS5 indexes `file_contents`, with insert/update/delete triggers and `unicode61`
diacritic removal. Use WAL, foreign keys, busy timeouts, and short write transactions.
`file_chunks`, embeddings, and vector indexes are **not** in the initial schema.

## MCP surface

Initial tools: `get_index_status`, `list_index_roots`, `search_files`, `search_content`,
`list_directory`, `get_file_metadata`, `read_file`, `get_directory_tree`, and
`find_duplicates`. All are read-only, schema-validated, bounded, and authorized.

Resources: `localfile://index/status`, `localfile://index/roots`, and
`localfile://index/recent-activity`. Prompts: `search_my_files`, `investigate_topic`,
and `compare_documents`. Exact contracts, examples, error codes, privacy semantics,
and default limits are in `mcp-contracts.md` and `contracts/mcp/v1`.

Future writes require a request, pending approval, explicit owner approval, and
execution workflow. No initial tool, prompt, resource, or background job executes
reserved pending operations.

## Safety and indexing rules

- Start with zero roots and zero client grants. Validate service-account access at
  installation and root enrollment; never run indexing as LocalSystem.
- Canonicalize every root/relative path and verify the actual opened object. Reject
  traversal, alternate streams, device/network paths, and unsupported volume semantics.
  Lexical checks alone are not authorization.
- Do not follow symlinks/junctions by default; initial support rejects reparse points,
  mount escapes, unsupported case-sensitive directories, and cloud placeholders.
  Do not hydrate offline files or recurse into archives.
- Initially support selected folders on local fixed NTFS volumes. Additional filesystems
  need explicit validation; no implicit home-directory or whole-drive discovery.
- Stream enumeration, respect exclusions, persist scan progress, and bound memory,
  depth, time, queues, retries, and response sizes.
- Hash authorized bytes with SHA-256. Guard work with file/root policy revisions and
  before/after identity/size/time observations; stale work cannot overwrite a new file.
- Watchers normalize/debounce hints; reconciliation is authoritative after startup,
  downtime, overflow, and periodically. Never tombstone on an incomplete scan.
- Recheck current access and grants before returning cached metadata/content. Disabling
  or removing a root gates access immediately; removing it purges dependent content/FTS.
- Keep contents, raw queries, credentials, and personal paths out of logs/CI/prompts.
  Protect DB/WAL/SHM/backups with restrictive NTFS permissions. SQLite is not encrypted
  by default; full-disk encryption is recommended.
- Make locality visible, but label it as client-declared/unknown, not proven.
  Local indexing does not prevent a cloud-backed agent from exporting approved results.

## Configuration validation

```json
{
  "schemaVersion": 1,
  "selectedFolders": []
}
```

Both properties are required and case-sensitive; unknown/duplicate properties are
rejected. Version must be integer `1`; at most 32 paths are accepted.

Paths must be absolute Windows drive-letter directories, not drive roots. The parser
rejects relative/device/UNC paths, forward slashes, dot segments, repeated separators,
alternate streams, invalid characters, reserved device names, trailing dots/spaces,
components over 255 characters, and paths over 32,767 characters. It normalizes one
trailing separator and drive-letter case; duplicate/overlapping selections are rejected
using ordinal case-insensitive component boundaries. Sibling prefixes remain distinct.

`WindowsService --validate-config <file>` reads at most 64 KiB of UTF-8 JSON with an
optional UTF-8 BOM. It does not open or authorize selected folders, create an index,
install a service, or start a watcher. Exit `0`: valid/help; `2`: invalid arguments or
configuration; `3`: configuration I/O/access failure. Errors are explicit and redacted.
Malformed UTF-8/Unicode is rejected rather than replaced silently.

## Worker host commands

- `WindowsService --foreground --data-directory <absolute-path> [--ipc-instance <guid>]`
  starts the worker under the current owner outside SCM, including with redirected
  output. The optional canonical lowercase `D` UUID selects the foreground pipe pair.
  Pass the same fresh nonempty UUID to the client. It is not a credential, and the
  default remains the generated worker UUID.
- `WindowsService --service --data-directory <absolute-path> --owner-sid <SID>`
  requires Windows SCM context. It validates the actual service identity and
  private storage before the normal startup pass. No command installs a service.
- Append `--validate-installation <attempt-guid>` to the SCM command for one-shot
  validation in a separate service entry. The expected SID and nonempty GUID
  must be canonical (`S-1-5-21-a-b-c-rid` and lowercase UUID `D` format).

The worker uses only enrolled, enabled roots and one guarded owner database. It
migrates and recovers at startup, scans serially with a ten-minute per-root budget
and a ten-second per-file hash budget, then watches eligible roots and dispatches
durable file rechecks. The budgets are cooperative.

After migration the worker binds its [local pipes](ipc-contracts.md#hosted-transport)
before the startup pass. IPC outages degrade transport, not indexing or the
worker exit status. Shutdown drains pipe work before releasing storage. Config
validation and installed preflight do not bind pipes.

| CLI/foreground exit | Meaning |
| --- | --- |
| `0` | No arguments/help, valid configuration, or cooperative stop (including Ctrl+C) |
| `2` | Invalid arguments/configuration, unsupported platform, or wrong host mode |
| `3` | Config I/O/access failure, invalid data directory, or guarded storage unavailable (`DATA_DIRECTORY_UNAVAILABLE`), including an `index.db` that cannot be read as SQLite |
| `4` | `HOST_IDENTITY_UNSUPPORTED` |
| `5` | `HOST_LEASE_BUSY` |
| `6` | `HOST_LEASE_UNAVAILABLE` |
| `7` | `MIGRATION_FAILED` |
| `8` | `HOST_WORKER_FAILED` |
| `9` | `HOST_STOP_TIMEOUT` |

Foreground startup emits only these redacted diagnostic lines on stdout. Host codes
are uppercase; persisted [scan reason codes](database-design.md#transaction-invariants)
and field names are lowercase. `correlation_id` is a hyphenated UUID.

| Line | When emitted |
| --- | --- |
| `WORKER_STARTUP_PASS correlation_id=<uuid> recovered_scans=<n> recovered_leases=<n> scanned_roots=<n> deferred_roots=<n> overlapping_roots=<n>` | After the pass; counts recovered scans and leases, attempted scans, roots deferred for clock skew, and roots skipped for storage overlap |
| `ROOT_STORAGE_OVERLAP correlation_id=<uuid>` | A root overlaps the guarded storage directory |
| `SCAN_RECOVERY_CLOCK_SKEW correlation_id=<uuid>` | A running scan starts after the recovery time and is left unchanged |
| `root_not_found correlation_id=<uuid>` or `root_ineligible correlation_id=<uuid>` | Root admission loses a race with removal or loss of eligibility |
| `SCAN_COMPLETED correlation_id=<uuid> hash_coverage=<coverage>` or `<scan_reason> correlation_id=<uuid> hash_coverage=<coverage>` | An admitted scan returns; `<coverage>` is `complete` or `incomplete`, independently of the metadata outcome |

## Selected-root watching

LFI-040 watches only enabled registrations in `pending`, `scanning`, `ready`, or
`error` state, excluding storage overlaps and scans held for recovery.
Configuration validation and installation preflight never attach watches. Each
watch holds an overlapped list handle to the verified fixed-NTFS directory, not
a second open by textual path. A single recursive read per watch uses a 64 KiB
buffer; at most 32 watches including drains own buffers (2 MiB total). Notification
names from a valid native completion are copied before rearm for synchronous
in-process normalization only. The adapter does not open descendants.

The worker refreshes registrations immediately after startup, then normally every
five seconds. Future in-process writes can request a coalesced post-commit refresh.
The worker checks the live binding during refresh and verifies current path identity
and list access with a fresh relative open about every 30 seconds and before queueing
reconciliation. Disable/removal, loss of eligibility, replacement, access loss, and
disconnect suspend the watch when observed. State stays unchanged in storage.
Sharing contention during a fresh probe retains an otherwise matching watch but
blocks scheduling and retries. A stale snapshot never authorizes a new watch or
write. SQLite contention, including a root-local storage wait reaching its deadline,
retains existing watches until retries are exhausted. An unsafe snapshot suspends
all watches; an unsafe root-local admission suspends only that root. Retries back
off at 1, 5 and 30 seconds, then 60 seconds. The five-second root and 30-second
sweep budgets are cooperative. A root-local probe deadline suspends the affected
watch. A sweep deadline defers remaining checks and drains late attachments without
suspending previously armed watches.

LFI-041 requires a current exclusion snapshot before arming and admitting hints.
It rejects invalid paths and filters recursive exclusions before buffering.
Eligible create/change/delete and rename endpoints coalesce by normalized
root-relative key, with at most 32 keys and 32,768 UTF-16 units per slot.
Ordinary work is due after 500 ms of quiet or two seconds from the first hint,
subject to admission and pacing. Exact-excluded changes are skipped; topology
hints on exact exclusions can still request root work for descendants.

Native loss, saturation, rearm after interruption, a policy revision change,
and the first verified attachment (even after a complete startup scan)
mark gaps, independently of hash coverage. Gaps supersede partial work without
waiting for debounce and queue a path-free, deduplicated `root-reconcile` marker.
A policy change clears old hints but does not itself reopen the enrollment.
Ordinary batches can admit [durable file rechecks](#durable-file-rechecks).
A consumed marker does not block a new request during its scan. Shutdown discards unsent
hints and drains the watches. See [ADR-019](decisions/019-bounded-watcher-hints.md).

Watch attachment follows the entire serial startup pass. Earlier roots can have
roughly five hours between scan completion and attachment at the 32-root limit,
and the scan does not prove coverage of that window. The first verified arm
queues catch-up. Live watch suspension is visible in diagnostics,
not the health query or IPC. The dashboard must not infer watch coverage from
worker readiness.

The leaf shares delete; NTFS can still block an ancestor rename and an open handle
can veto orderly device removal. Surprise disconnect or path loss is detected on
native completion or revalidation; this is not eject coordination. Stop closes
admission, cancels and drains notifications, and waits for both loops before
releasing storage. A blocked driver can exceed the existing stop budget (exit `9`);
it does not authorize freeing active native resources.

## Durable file rechecks

LFI-042 admits bounded batches under the current root and policy. Aliases,
excluded keys and root-only intents do not become path jobs. At capacity a
whole batch returns to the current bounded inbox for retry; overflow still
queues a root marker. At most 32 path slots per root and 992 across roots are
active. A duplicate arriving during execution preserves a durable successor.

One worker picks due file rechecks in priority/due/creation/ID order with a
60-second lease, a 20-second work budget, and a 10-second limit on hashing. It
wakes on committed admission or after five seconds. Claim and publication
require enabled `pending` or `ready` roots with no active scan. Ineligible,
overlapping, and boot-deferred roots do not get file I/O. Failed volume or root
verification holds that root for a fresh probe after 30 seconds, without consuming
other queued attempts for it.

The reader resolves the requested path on verified parent-relative NTFS handles
using at most two filtered directory pages per component and 128 components.
It never follows reparse points, opens streams, recalls placeholders, or searches
for an alternative match. It verifies file and ancestor identities, polls for
revocation while working, and rechecks the file and root before publication.
Current digests are reused. Recent file changes or a hash deadline can leave
verified metadata without a new digest. Follow-up work is limited and paced;
see the outcome matrix in [ADR-020](decisions/020-durable-path-rechecks.md).

LFI-045 allows a targeted tombstone only after an exact miss is confirmed using
the stored long spelling on a fresh, reverified parent. Bounded directory
retirement is atomic with lease settlement. It preserves exclusions and removes
cached content and terms through the file-revision triggers. A verified replay
does not change inventory or queue a scan. Inconclusive and above-cap results
still request reconciliation; no watcher hint or incomplete scan is sweep evidence.

LFI-043 persists up to two retries after the initial claim for transient failures
such as sharing violations and SQLite contention. Retry delays start at 30 and
60 seconds and honor any longer path cooldown. Permanent denial fails the job.
With unchanged eligibility, no administrative cancellation and a normal clock,
repeat hints cannot trigger another claim within 60 seconds of a terminal
dispatch failure, even under queue pressure. The full 60-to-300-second cooldown
applies unless an unused reservation is evicted after the first minute. A
terminal hash failure can still publish independently verified metadata without
a digest.
File publication and lease settlement commit together. Queued schedules survive
restart; clean shutdown drains native I/O before handing off a current attempt
without refunding previous failures. A faulted attempt is left to expire.
Events never establish deletion. New subtrees and missed or inconclusive retirements
still need reconciliation unless a later targeted check resolves them.

## Runtime root reconciliation

LFI-044 shares one dispatcher between file rechecks and root scans while watches
run independently. A verified first attach, reconnect, overflow, policy change,
or inconclusive file check can request root work. Each eligible root also gets a
periodic interval (default 30 minutes, locally configurable from 30 to 120) from
its last committed finish, or first eligibility if no run exists. Periodic
scheduling works without a watch and does not replay missed intervals. If the
latest terminal scan used an older policy, the next eligible turn can reconcile
immediately, including after a paused edit or disable/re-enable. A queued
first-attachment request can coalesce with policy work; a real gap after a scan
starts can still require a successor.

A shared UTC clock stamps jobs, scans and admission; an elapsed-time projection
uses the same effective interval after a backward step. Settings changes apply
on the next turn without cancelling admitted markers. If no scan has finished,
measure the new interval from the same UTC and elapsed-time anchors, not from
the settings read. On settings contention or an unavailable read, retain the
last valid cadence if available. Without one, or for malformed or unsupported
settings, use a non-persisted 120-minute cadence. Report read failures with
rate-limited, redacted diagnostics. Durable retry and pacing deadlines still use
UTC and are not changed by the interval setting.

Due roots run in effective due-time order, tie by root ID. A turn gives due file
rechecks the next 60 seconds or 32 jobs, stopping early when none are due. A turn
never preempts an active attempt. Disabled, paused, explicitly offline or denied,
overlapping and recovery-held roots are excluded. An enabled `error` root can
still reconcile. Each attempt probes the registered root for up to five seconds
before consuming its request, then independently verifies access and policy in
the walk. A failed probe holds file work for a fresh probe after 30 seconds and
does not open a scan. Only typed proof of binding loss changes committed root
state at preflight. Scan and hash budgets
are the same as startup (ten minutes and ten seconds, cooperatively).

| Result | Handling |
| --- | --- |
| Verified, gap-free end, even with incomplete hashing | Commit coverage and sweep under current scan/policy; reset terminal pacing. A same-policy successor waits at least 30 seconds. |
| Known volume unavailability, missing enrolled folder at preflight or during the walk, or confirmed SQLite contention in a charged attempt | Retry after 30 and 60 seconds, at most three attempts. New demand coalesces without resetting the cap. Before charging, contention backs off the dispatcher. |
| Coverage gaps only from busy or vanished children | One retry after 30 seconds; otherwise terminal for this demand. |
| Gap-only end with no degrading gap | Informational incomplete coverage; no retry or sweep. |
| Other failures, including denial, ambiguous preflight, replacement, progress mismatch, and a walk deadline | Terminal for this demand. Retain unseen rows. A deadline indicates the budget expired, not that the tree is necessarily oversized. |
| Policy/eligibility/context superseded, or clean cancellation | No retry charge or floor transfers to fresh demand. |

Coverage-only and terminal attempts pace all same-policy demand for 30 minutes
without dropping the queued request. One verified rearm from an actual unavailability
suspension can expedite through a continuously active unavailability floor per
root/policy/boot. It cannot bypass a denial or a queued retry, erase the durable
floor, or immediately retry a failed expedited attempt.

A runtime scan starts atomically with root marker consumption. After a crash the
new exclusive worker recovers the interrupted scan on startup, without a root
job lease to expire. After a drained runtime walk with an uncommitted finish,
recovery never sweeps and rechecks held roots every 30 seconds; other roots can
progress when storage permits. A terminal recovery outcome paces catch-up for
30 minutes from the recovery finish, including when a clock regression or
finish deadline kept the original scan from closing. Boot clock-skew deferrals
use the same hold and can resume with catch-up and watch refresh after the clock
is corrected. Committed scan results do not depend on later retry/floor bookkeeping.

This is not a filesystem snapshot or a latency SLA. At the 32-root limit, the
serial startup and first-attach waves can each take about 5h20m before extra
path work and native overruns. A root that regularly hits the deadline can walk
for about a quarter of its time, and multiple roots can keep the dispatcher busy.
Unchanged trees still write seen state and change the index revision. At most
48 periodic scans per root per day alone can add about 560,640 job rows and as
many scan rows per year at 32 roots; a 100,000-entry root could write up to 4.8M
observations/day. These are ceilings, not benchmarks. Bound history cost before
relying on status polling and measure revision churn before relying on stable
pagination. See [ADR-021](decisions/021-root-reconciliation-dispatch.md).

On a shared Windows runner with fixed NTFS and .NET 10, the opt-in unchanged
100,000-file workload reached the scan deadline in 600.17 seconds after 34,332
committed observations. No files were tombstoned or changed revision. The WAL
started and ended at 0 bytes; its sampled peak was 45,352 bytes (50 ms samples,
not total bytes written). In the same run, a warm status read returned exact
counts in 552 ms for 100,000 files, and in 1,197 ms with 100,000 consumed job
markers and 100,000 scans added. Phase 4 convergence evidence covers synthetic
roots that finish within the scan budget. A root that repeatedly hits the deadline
cannot reconcile missed deletions until a walk can finish. These measurements do
not establish a universal file-count threshold or a latency guarantee. LFI-094
tracks no-change scan throughput and deadline duty cycle. See the
[development guide](development-guide.md#foreground-worker) for the opt-in command.

## Stale inventory and cache fences

On the matching, present fixed NTFS volume, a confirmed missing or replaced
enrolled directory commits a durable cache fence under the current marker or
scan. A path hint, ordinary probe failure, or partial walk alone cannot fence it.
The commit hides inventory, cancels path slots and holds scan dispatch without
charging attempts. It leaves registered metadata and `last_scan_at` intact.
Ordinary root markers and their pacing survive, and unregistration still
cascades immediately. Existing error diagnoses are not proof on upgrade.

The dispatcher rotates pending roots, clearing up to 128 cached rows and
4,194,304 UTF-16 units per transaction. Successful batches continue without the
idle poll delay, interleaved with root and path work. Each batch has a
cooperative two-second budget; contention, storage unavailability or a deadline
defers cleanup to a later poll. A disabled root can still drain.
After the drain, a newer walk on the original binding can reopen only
observed inventory. It must reverify the binding and policy at native end.
Expected gaps can reopen but remain incomplete without sweeping; denial,
degrading gaps, interruption or cancellation cannot reopen. Unobserved rows
below the visibility floor remain hidden until positively reverified.

Above-cap subtree retirement and deletes missed during downtime can leave live
rows and raw FTS terms on an otherwise unfenced root with persistent gaps.
Targeted proof, a complete scan or unregistration is still needed; LFI-094
tracks bounded convergence work. No filesystem content is deleted. This adds
no IPC, Desktop or MCP serving capability. See [ADR-022](decisions/022-stale-record-retirement.md).

## Installed worker validation

The one-shot mode uses the primary service token and holds the normal worker
lease while reading up to 32 registrations and their migration ledger in a
deferred snapshot. It accepts known older schema prefixes, not an unknown schema
or orphan sidecars. It does not create an index, run integrity checks/migrations,
recover application jobs, or enumerate roots. SQLite may update reserved artifacts
or recover an existing journal without writes by application code.

Disabled and paused roots are skipped. Storage overlap is reported without
opening the root. All other enabled registrations use a fresh, physical
list/traverse and identity check. Root findings are warnings; they never grant
access, rebind a registration, or change its state. The total check has a 30-second
cooperative budget and a 5-second cooperative cap for each root.

After releasing its handles, the probe sets the SCM exit code and emits one
`InstallationResult` (event ID 4) on the local
`LocalFileIntelligence-WorkerDiagnostics` ETW provider. The payload is `attemptId`,
`code`, `firstFinding` (empty if none), `rootId` (0 if none), and counts for
`accessible`, `denied`, `unavailable`, `replaced`, `unsafeRoot`, `timedOut`,
`overlap`, and `skipped`. Counts cannot exceed the registered set. No paths,
identity names or SIDs, credentials, or raw exception messages are included.

| SCM Win32 exit after STOPPED | Result codes |
| --- | --- |
| `0` | `INSTALL_VALIDATION_PASSED`, `INSTALL_VALIDATION_PASSED_WITH_WARNINGS` and installer-requested stop |
| `5` | `HOST_OWNER_MISMATCH`, `DATA_ACL_UNSAFE`, `DATA_ACCESS_DENIED` |
| `13` | `INSTALL_SCHEMA_INCOMPATIBLE`; `MIGRATION_FAILED` at normal startup |
| `50` | `HOST_LOGON_UNSUPPORTED`, `HOST_ACCOUNT_UNSUPPORTED`, `HOST_PRIVILEGE_UNSUPPORTED`, `DATA_DIRECTORY_INVALID`, `DATA_DIRECTORY_WORKING_DIRECTORY` |
| `110` | `DATA_DIRECTORY_UNAVAILABLE`, `HOST_LEASE_UNAVAILABLE` |
| `170` | `HOST_LEASE_BUSY` |
| `1223` | `INSTALL_VALIDATION_CANCELLED` |
| `1237` | `HOST_IDENTITY_UNAVAILABLE`, `INSTALL_STORAGE_RECOVERY_REQUIRED` |
| `1359` | `HOST_WORKER_FAILED` |
| `1460` | `INSTALL_VALIDATION_TIMEOUT` or no installer stop after a pass |

`firstFinding` is one of `INSTALL_ROOT_ACCESS_DENIED`, `INSTALL_ROOT_UNAVAILABLE`,
`INSTALL_ROOT_REPLACED`, `INSTALL_ROOT_UNSAFE`, `INSTALL_ROOT_TIMEOUT`, or
`INSTALL_ROOT_STORAGE_OVERLAP`. Overall expiry or SCM cancellation during
validation is a failure, even if some roots were checked. Neither replaces an
already determined failure. A root-local security error is an unsafe-root
warning; an unclassified validation fault is `HOST_WORKER_FAILED`, not a pass.
The probe waits up to 15 seconds after any result for SCM stop unless already
stopping. A pass without
installer-requested stop becomes a timeout. The installer must match the attempt
GUID, ETW header PID and time window to the temporary service's SCM status, then
require a successful installer-requested stop. Missing or unmatched ETW,
failure before host startup, and zero SCM status alone cannot pass.

Normal installed startup also sets SCM failure status for identity and storage
rejections. Installed database connections recheck guarded storage before and
after each open. After startup, an ACL or access rejection on an open is an
operation failure (a scan failure, `INDEX_STATUS_READ_FAILED` for health reads,
or a watcher snapshot or scheduling failure), not a fatal worker failure or SCM
status change. The storage guards do not continuously monitor ACLs or revoke
already-open handles.

An installed worker drain timeout is detected after host stop and does not
update SCM status. Use ETW `HOST_STOP_TIMEOUT` (the process reports exit `9`);
`STOPPED` alone does not establish that the worker drained. Service
installation, propagation of live SCM status, and ETW delivery require the
[approved-VM checks](development-guide.md#installed-worker-validation).

## Worker diagnostics

The worker writes UTF-8 JSON Lines to up to four reserved `worker-diagnostics-<slot>.jsonl`
files (`0` through `3`) directly under the guarded data directory. It holds verified slots
under its exclusive database lease. The owner can read a live slot with read access
and `FileShare.ReadWrite`; Desktop and MCP never read it directly. Help, config validation,
and failures before ownership do not create diagnostic files.

Each record uses `v: 1`, UTC ISO 8601 `utc`, `level`, `code`, `worker_id`, and
`correlation_id`. Host events use the worker UUID for both IDs. Startup pass/scan records
add `pass_id`, and their correlation matches the existing stdout ID. Scan IDs
match the persisted scan run. Root events carry only an opaque numeric `root_id`.
Other fields are allowlisted counts, phases, hash coverage, IPC endpoint and reason,
or a fixed failure category with numeric Win32, HRESULT, or SQLite extended codes
when available. The typed event shape accepts no paths, contents, raw queries,
credentials, protocol payloads, or exception messages. Outside watcher, path,
reconciliation, settings-read and IPC rate limits, repeated failures are distinct records,
including across worker starts.

| Level | Codes | Sinks |
| --- | --- | --- |
| `info` | `WORKER_STARTED`, `WORKER_MIGRATION_COMPLETED`, `WORKER_RECOVERY_COMPLETED`, `WORKER_STOPPING`, `DIAGNOSTICS_SEGMENT`, `DIAGNOSTICS_ROTATED` | JSONL |
| `info` | `WORKER_STARTUP_PASS`, `SCAN_COMPLETED` | JSONL and existing stdout |
| `warning` | `ROOT_STORAGE_OVERLAP`, `SCAN_RECOVERY_CLOCK_SKEW` | JSONL and existing stdout |
| `info` | `ROOT_WATCH_RESUMED`, `ROOT_WATCH_HINT_SATURATED` | JSONL |
| `warning` | `ROOT_WATCH_SUSPENDED`, `ROOT_WATCH_OVERFLOW`, `ROOT_WATCH_HINT_REJECTED`, `ROOT_RECONCILE_SCHEDULE_FAILED`, `WATCH_ROOT_SNAPSHOT_FAILED` | JSONL |
| `info` / `warning` | `PATH_JOB_RESULT` with optional numeric `root_id` and `job_id`, an allowlisted `job_result` (including `path_tombstoned` and `path_absent`), and optional `job_disposition` | JSONL |
| `warning` | `INDEX_MAINTENANCE_BUSY`, `INDEX_MAINTENANCE_UNAVAILABLE`, `INDEX_MAINTENANCE_DEADLINE` | JSONL |
| `warning` | `SETTINGS_READ_BUSY`, `SETTINGS_READ_UNAVAILABLE`, `SETTINGS_INVALID`, `SETTINGS_VERSION_UNSUPPORTED` | JSONL |
| `info` / `warning` | `ROOT_RECONCILE_RESULT`, `ROOT_RECONCILE_PROBE_FAILED`, `ROOT_RECONCILE_UNCOMMITTED` with fixed reasons and dispositions | JSONL |
| `warning` / `info` | `IPC_ENDPOINT_UNAVAILABLE` / `IPC_ENDPOINT_AVAILABLE` with fixed bind, retry or recovery reasons | JSONL |
| `warning` / `info` | `IPC_REQUEST_FAILED` with a fixed transport, protocol, authorization or dispatch reason (see below) | JSONL |
| `info` / `warning` / `error` | Lowercase [scan reasons](database-design.md#transaction-invariants): cancelled / incomplete / failed, excluding `legacy` | JSONL and existing stdout |
| `error` | `MIGRATION_FAILED`, `HOST_WORKER_FAILED` | JSONL if recorded under the lease; existing stderr for the selected failure; SCM ETW if not recorded |
| `error` | `HOST_IDENTITY_UNSUPPORTED`, `DATA_DIRECTORY_INVALID`, `DATA_DIRECTORY_WORKING_DIRECTORY`, `DATA_DIRECTORY_UNAVAILABLE`, `HOST_LEASE_BUSY`, `HOST_LEASE_UNAVAILABLE`, `HOST_STOP_TIMEOUT` | Existing stderr and SCM ETW; not JSONL |
| `error` | `HOST_OWNER_MISMATCH`, `HOST_LOGON_UNSUPPORTED`, `HOST_ACCOUNT_UNSUPPORTED`, `HOST_PRIVILEGE_UNSUPPORTED`, `HOST_IDENTITY_UNAVAILABLE`, `DATA_ACL_UNSAFE`, `DATA_ACCESS_DENIED` | Normal SCM startup fallback before JSONL; stderr also reports the selected failure |
| `info` | `InstallationResult`, with the [preflight result and finding codes](#installed-worker-validation) | SCM ETW only; no JSONL |
| `warning` / `info` | `DIAGNOSTICS_WRITE_FAILED` / `DIAGNOSTICS_WRITE_RECOVERED` | Foreground stderr or SCM ETW; JSONL only carries the pending loss count |

Settings-read warnings are limited to once per status per five minutes. Busy or
unavailable reads retain the last valid cadence when available; malformed or
unsupported settings use the degraded cadence. Only a known malformed v1 value
can be explicitly reset; an unsupported format must not be reset by this worker.

Watcher records use the worker correlation ID. Snapshot failures omit `root_id`;
other watcher records may carry an opaque root ID and allowlisted `watch_reason`
and numeric Win32 error. Snapshot and scheduling failures carry `storage_reason`
(`contention` or `unavailable`) and `sqlite_extended_error` when available. Repeats
of each root/code (or the global snapshot code) are limited to once per five minutes
while tracked. Changed suspension/resumption transitions and native cancellation
failures bypass that limit. A `cancellation_failed` reason is reported before the
drain completes and does not imply the handle was released. A record's bounded
`suppressed_count` combines repeats since the previous record with extra
occurrences in the current batch. It is omitted when zero and is distinct from
sink `lost_records`.
A rejected name does not imply native loss. Managed hint saturation is separate
from `ROOT_WATCH_OVERFLOW`, which means native loss or an unusable completion.
A healthy empty snapshot emits nothing.

Path-job records also use the worker correlation ID. The optional `job_disposition`
is additive to version 1: `completed`, `retry_scheduled`, `failed`, `cancelled`
or `not_settled`. Probe and dispatch-only records omit it; an unsettled attempt
does not claim that a retry or terminal failure committed. The first result per
tracked root, outcome and disposition is reported immediately, then at most once
per five minutes; the next report includes repeats in `suppressed_count`.
Results without a root and storage guard denials use worker-wide limits.
Unchanged held-root probe failures and uninterrupted guard denials do not produce
new observations. Scheduled retries and routine unsafe-path skips are informational;
exhausted retries and terminal access, volume and native failures are warnings.

Root reconciliation diagnostics use the matching scan correlation or the worker
ID before a scan starts. They do not carry `pass_id` or write stdout. Routine
success and coverage-only results are emitted on first observation and on a
change, rather than on every interval. Identical failures are limited to once
per five minutes per tracked root, code, reason and disposition. A scan that
cannot finish is distinguishable from post-commit outcome bookkeeping by
`reconcile_stage`; the latter does not claim a retry or terminal job disposition
was persisted. Rejected settlement after a committed scan is informational;
clock, deadline and storage failures are warnings. Neither record implies unseen
entries were swept.

IPC diagnostics carry an allowlisted `ipc_reason`, `endpoint` (`query` or
`control`) when applicable, and a numeric Win32 code when available. A request
failure uses the same service correlation ID as its wire error, or its frame
attempt ID if no reply is possible. Names, SIDs, credentials and request bodies
are not logged. `authentication_unavailable` (missing authorizer),
`authentication_failed` (credential denial, including absent provisioning), and
`grant_revoked` (scope invalidated at reply time) are informational. `peer_rejected`
and `authorization_store_failed` are warnings. A peer or credential denial uses
the same `ACCESS_DENIED` as a missing authorizer; a live store failure uses
`SERVICE_UNAVAILABLE` unless a control reply is withheld after commit. `codec_failed`
marks an unexpected decode failure. Repeats of each code, reason and endpoint are limited to once per five
minutes with `suppressed_count`; outage, fast-retry exhaustion and recovery
transitions are reported immediately. `first_instance_denied` can mean an
occupied name or an access failure. These records use the existing guarded
JSONL sink, not stdout, and do not change worker health or exit-code semantics.

Slots hold at most 1 MiB each, with 1 KiB per encoded record including LF. Use the
`DIAGNOSTICS_SEGMENT` header's `segment` sequence to order files, not their slot number
or timestamps. Headers with sequences outside `1` through `4,294,967,295` are
reclaimable. If rotation reports `sequence_exhausted` at the ceiling, stop the worker
and move aside only the four reserved diagnostic slots before restarting. Rotation
reuses the oldest slot when no free or invalid slot is available. A torn tail in a
recognizable segment is sealed and ignored by readers; complete records remain until
rotation reuses that slot. Retention is deliberately size-only for this redacted
operational data: an idle slot has no age expiry. This is not database audit retention
or secure erase.

Foreground sink failure/recovery lines have the format
`CODE worker_id=<uuid> reason=<reason> lost_records=<n>`. Reasons include `slot_busy`,
`slot_unsafe`, `io`, `budget`, `close`, `invalid_event`, `oversized_record`, and
`sequence_exhausted`. `lost_records` counts attempted worker events not confirmed
in the file and is also carried on the next confirmed append after a loss.
Repeated fallback notices are limited to once a minute, even across recoveries.
New `slot_unsafe` failures are reported immediately, and outstanding losses can
be reported again on close. A recovery notice follows only a reported loss.
Installed startup rejects unsafe or inaccessible existing slots. If a slot becomes
unsafe during a run, the sink disables itself. This includes an unverifiable
ACL or denied access, even if a read-only attribute caused the denial.
Transient I/O faults and two consecutive over-budget slot initializations start
a one-minute cooldown. A single over-budget
attempt does not throttle later appends. Retries occur on later events, with one
final stop attempt; there is no queue or retry timer. Synchronous write-through
appends have a 250 ms soft budget checked between operations, not a hard I/O timeout.
A blocked device can still cause the existing stop timeout. `WORKER_STOPPING` does
not prove storage was released.
SCM fallback uses the local `LocalFileIntelligence-WorkerDiagnostics` EventSource
and requires an active ETW listener. `HostFailure` (event ID 3) is keyed by
worker ID and identifies a failure site; more than one can be emitted per
normal run. A faulted preflight can also emit it. Use the SCM exit code for
normal startup failure. For preflight, only the correlated `InstallationResult`
(event ID 4) is the result; a pass also requires a clean installer-requested
stop. Neither a `HostFailure` nor a process exit number substitutes for it.

## Worker health queries

`IServiceHealthQueries` is an in-process service port; it does not add a CLI
command or stdout line. `GetLifecycle()` does not read storage.
`GetIndexStatusAsync()` reports lifecycle separately from index health
(`Healthy`, `Unknown`, or `Degraded`), so a degraded index can still be ready.

| Phase | Ready | Meaning |
| --- | --- | --- |
| `Starting` | No | Checking host identity and opening guarded storage |
| `Migrating` | No | Verifying and applying migrations |
| `Recovering` | No | Recovering interrupted scans and expired job leases |
| `Indexing` | Yes | Running the startup scan; some roots may not have been evaluated |
| `Idle` | Yes | Startup pass finished; root scans and file rechecks can run without changing readiness |
| `Stopping` | No | Admission closed; active work and shared reads are unwinding |
| `Stopped` | No | Worker unwound and storage was released (or was never opened) |

Lifecycle retains the first fatal host code and phase of failure; the CLI may
report a later cleanup failure. Cooperative shutdown does not set a fatal code.
A stop timeout takes precedence and leaves the worker in `Stopping` with
`HOST_STOP_TIMEOUT` (exit `9`); it does not forcibly release active storage.

| Status read failure | Meaning |
| --- | --- |
| `INDEX_STATUS_UNAVAILABLE` | Not ready, or shutdown overtook the read |
| `INDEX_STATUS_DEADLINE` | Read exceeded its cooperative budget, including reader admission |
| `INDEX_STATUS_BUSY` | SQLite reported busy or locked before the deadline |
| `INDEX_STATUS_READ_FAILED` | Storage settings or snapshot data are invalid, a storage read failed, or startup observations exceeded the root cap |

Failures carry lifecycle, a code, and a correlation ID, not partial counts or
an inferred health grade. Concurrent callers share one off-thread read per
projection without a cache or pending-read queue. Cancelling one caller cancels
only its wait. See
[index status snapshots](database-design.md#index-status-snapshots) for count
semantics, health classification, and limits. The queued count includes
nonclaimable path reservations with no demand. A terminal path failure counts
even if verified metadata was published; the failure count does not change
lifecycle readiness.

`GetDashboardStatusAsync()` reuses health classification and reports exact
counted inventory, latest committed scan counts and active jobs, without terminal
job totals. [Authenticated owner IPC](ipc-contracts.md#dashboard-status) returns
the redacted projection or an explicit phase-only failure. The headless Desktop
controller schedules reads off-thread and cancels and drains local work on
close. This is not a rendered or provisioned dashboard.

## Desktop tray outcomes

LFI-065 implements headless lifecycle and activation policy. Native activation,
notification-area and session callbacks are pending the LFI-060 shell. Launch
outcomes `Primary` and `Redirected` are successful. Exit outcome `Completed`
means the Desktop client drained; it says nothing about worker state.

| Outcome | Stable code |
| --- | --- |
| Launch `ElevationUnsupported` | `DESKTOP_ELEVATION_UNSUPPORTED` |
| Launch `RedirectFailed` | `DESKTOP_ACTIVATION_REDIRECT_FAILED` |
| Launch `RedirectTimedOut` | `DESKTOP_ACTIVATION_REDIRECT_TIMEOUT` |
| Exit `Failed` | `DESKTOP_SHUTDOWN_FAILED` |
| Exit `TimedOut` | `DESKTOP_SHUTDOWN_TIMEOUT` |

Expected tray registration or update failures report `DESKTOP_TRAY_UNAVAILABLE`.
An activation rejected by the dispatcher reports `DESKTOP_ACTIVATION_DISPATCH_UNAVAILABLE`.
The headless policy returns a typed result or reports the stable code to its caller,
not to a persistent Desktop sink. The future executable returns nonzero for refused
launch or a failed secondary redirect and uses neutral text, never exception details.
See [ADR-030](decisions/030-desktop-tray-lifecycle.md).

## Initial engineering limits

These are implementation defaults/targets to validate in the owning issues, not
measured product guarantees from Phase 0.

| Area | Initial default or upper bound |
| --- | --- |
| Roots / crawl depth | 32 selected roots; depth 128, with visible incomplete-scan status at the limit |
| Work ingestion | Queue 1,024; one extraction worker; 500 ms event debounce |
| Reconciliation | Startup, overflow, reconnect, and periodically (default 30 minutes, configurable 30-120) |
| Retries (other job types) | Finite attempts, explicit terminal failure, and no hot loop on permanent denial; delays defined by the owning issue |
| Path recheck retries | Three attempts total; 30 and 60 seconds between attempts, or the existing cooldown if longer; terminal dispatch failures impose a 60-second floor, with cooldown up to 300 seconds |
| Extraction | 16 MiB source; 2 Mi UTF-16 text units; 10 seconds; 256 MiB worker budget |
| Search | Query <=1,024 characters; limit 1-100; offset 0-10,000 |
| Directory tree | Depth 1-8; 1-1,000 returned entries; explicit truncation |
| Raw text read | `maxBytes` 1-65,536; reject oversized files, invalid encoding, and unsupported types |
| IPC/MCP | IPC frame <=1 MiB; request <=64 KiB; encoded MCP response <=256 KiB; 10-second deadline |
| Diagnostics | Four 1 MiB local slots; 1 KiB per encoded record; one-minute retry and repeat-notice cooldown |
| Retention | Tombstones 7 days; redacted audit 30 days/100,000 rows, whichever limit is reached first |
| Performance target | On documented hardware and 100,000 synthetic files: warm metadata p95 <200 ms, FTS p95 <500 ms |
| Idle service target | CPU <1%, working set <250 MiB excluding parser/model workers |

Enforce encoded byte limits after JSON escaping, not from character count alone.
Resource ceilings that interrupt a scan must surface an incomplete state, never a
success-shaped partial scan or false deletion.

## First product milestone: working local index

The first product milestone is not an AI demo. These criteria are **not completed
by Phase 0** and must be exercised in an isolated Windows environment:

1. Install the least-privileged Windows Service.
2. Start the WinUI application.
3. Explicitly select a synthetic folder.
4. Recursively index its files and directories.
5. Persist metadata in SQLite.
6. Show counts and state in the dashboard.
7. Exit the desktop app (Close only hides to the tray when available).
8. Modify files and verify incremental changes with the UI closed.
9. Restart the service and verify recovery without false deletion.
10. Confirm no cloud service is required.

The milestone draws on Phases 1-6. Phase 7 adds text/source/XML/CSV/PDF/Office extraction
and FTS search; Phase 8 adds MCP; Phase 9 hardens release/install/backup/security; Phase 10
adds optional local semantics. Exact LFI issues and dependencies are in `backlog.md`.

## Copilot working agreement

For each issue: read AGENTS/architecture, inspect code, propose a small plan, change
only the issue scope, add tests, build/test, review the diff for security and architecture,
then report changed files, validation results, and unresolved risks. Never test by
crawling personal folders or silently installing a service.
