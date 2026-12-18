# ADR-029: Bounded owner activity and error history

Status: implemented for the headless LFI-064 slice (#41). Extends
[ADR-024](024-ipc-identity-and-authorization.md),
[ADR-025](025-ipc-negotiation-and-request-lifecycle.md), and
[ADR-026](026-owner-dashboard-status.md).

## Decision

Serve `get_owner_activity` only over authenticated owner control pinned to IPC
1.2 or later in major 1. Check the bound credential both before work and at
reply release. Keep IPC 1.0/1.1 envelopes, handshakes, operations, and exact
pins; query and MCP recent activity do not get this projection. Public codec
writers now use 1.2. An unpinned correlated denial may use a higher same-major
minor; a pinned reply may not.

The worker reads committed `scan_runs` and `index_jobs` in a short SQLite read
transaction. It admits one activity read at a time; it does not queue competitors.
The three-second cooperative budget includes waiting for a reader. Use the
one-second health-reader SQLite timeouts and the existing peer, stop and request
cancellation fences. Drain work before releasing storage. Report not ready,
stopping, busy, deadline or unreadable separately from an empty page.

Page by descending immutable row ID within Scans or Jobs. Default to 25 and cap
at 50. Cursor zero means newest; a positive cursor is exclusive. All reads at
most one page and one lookahead. Recorded failures seeks on migration 0014's
partial indexes and examines up to four candidates per requested row plus a
lookahead. Indexed per-row gap and pacing lookups stay in the same snapshot.
Continue from the last examined ID, even on a short or empty page. New rows
above the cursor require Newest/Refresh; older rows can change or disappear.
This does not add retention, history-wide sorts, or a full `get_index_status` read.

Only let numeric IDs, typed states and reason categories, UTC times, scan
counts/coverage, job attempts/retry time and a nullable scan UUID leave Storage.
The owner may match a typed scan UUID to the corresponding redacted worker
diagnostic. Do not copy it to query or the dashboard. Reject malformed projected
times or noncanonical, empty or otherwise malformed correlations. Never read
diagnostic slots or project paths, filenames, file IDs, names, credentials,
contents, job dedupe/lease details, raw failures, or `file_entries.last_error`.
Only a 1-64-byte, NUL-free candidate from the legacy job error column may be
compared to the exact writer vocabulary inside Storage. Unknown candidates are
not shown or treated as recognized resolution markers. A job stamped with a
policy revision newer than its root makes the page unreadable.

If an examined row is malformed, return `unreadable` without partial results
or a continuation. Affected pages remain unreadable while the bad row is still
examined; Older cannot advance past it until storage is repaired. Activity
does not skip or repair rows. LFI-093 owns the owner-facing diagnostics and
support workflow; LFI-092 owns backup and restore. The existing rate-limited
local IPC diagnostics report `IPC_REQUEST_FAILED` with reason
`owner_activity_unreadable` and a server-generated correlation ID, not row
IDs, cursors, or raw exception data.

## Recorded history and recovery

- Failed scans and degraded incomplete scans appear in Recorded failures, even
  after a later verified scan. Expected or unknown incomplete coverage does not
  establish a failure. A degrading coverage gap takes precedence over expected
  gaps, with permission taking precedence among degrading reasons. Running means
  recorded as running; clock skew and leases are not evidence of live execution.
- A queued job with previous attempts shows the committed retry lower bound
  (waiting or due), not a promise of execution. A pacing-only reservation is
  not pending work. A completed reconciliation job can mean dispatch, a
  stopped attempt, or a retry with a separate successor. Its label is neutral
  because path rechecks need not create scan history; coverage-only and superseded
  outcomes stay distinct. Cancelled or terminal jobs never have a retry time.
- Failed jobs remain history except that Recorded failures omits older-policy
  outcomes, expected/superseded root-marker outcomes, and canonical same-policy
  markers retired by a later verified scan. On canonical root markers, only
  failed rows use `reconcile_failed:` (optionally with `prior:`); queued retry
  codes are bare. A `coverage_gaps` marker has no gap set, so its specific
  cause remains unknown; see Scans for the gap category. It stays in Recorded
  failures when failed and unresolved, and the exact
  `prior:reconcile_failed:coverage_gaps` token still marks a failure resolved.
  Other unknown failures stay visible. A failed `extract` job identifies the
  work type even when superseded; more specific reason evidence can still say
  permission, offline, contention, or another cause.

Use the dashboard for current health. The headless Desktop controller offers
Scans/Jobs, All/Recorded failures, Older/Newest, Refresh/Retry connection, and
fixed category-specific guidance. None of these actions retries a job, enrolls
a folder, or queues a scan. Discard obsolete results after selection change,
hide or close; clear data on terminal failures and label a retained page stale
at its original evaluation time after transient failures. Returning to Activity
re-reads the last requested cursor for the selected view and filter; Newest
and Refresh still return to the newest page. A client-side I/O, JSON, or Windows
read failure reports a redacted terminal error with no rows. Refresh can start
another read.

Use a fresh verified control connection per read. One process-wide slot covers
dashboard and manual activity reads (and future managed-root lists); a manual
waiter has priority over a new poll and waits at most two seconds, cancellably.
Do not preempt a poll already connecting; it may hold the slot while a stopped
worker's ten-second connect budget runs down. Keep the mutation reservation
separate: it suppresses opportunistic polling without holding a connection across
confirmation/picker or blocking a user read. Dashboard first load and Refresh
use the bounded user-read admission, not the poll path. If admission times out,
show that the read is busy and allow another Refresh immediately, without
recording a service attempt or changing the snapshot. Re-showing the dashboard
resets its transient retry budget even if the slot stays busy. A skipped timer
poll keeps the snapshot, attempt timestamps and failure count; the next poll
is scheduled one base interval later.

Migrations finish before pipes bind. Only an **installed** connect-unavailable
result allows a read-only query of the fixed service's startup status. A stopped
own-process service with exit 13 gives a *last reported index schema or migration*
hint; exit 5 gives a *last reported service data access or ownership* hint.
Unusable status leaves the original unavailable result. The hint is not pipe
identity or authorization, says nothing definitive about a future startup,
and does not change the dashboard reader or start the service.

## Alternatives, evidence and follow-up

Parsing JSONL/ETW or reading SQLite from Desktop would widen privacy and ownership
boundaries. Offset paging and sorting all history would make the work grow with
page depth. Retrying jobs from Activity would add a mutation and ambiguous
execution semantics; use the existing confirmed root reindex workflow in a
follow-up after the rendered root controls exist.

Same-user synthetic tests cover classification, redacted IPC, cursor bounds and
index plans, revocation, contention/cancellation, simulated installed exit
reporting, and the headless controller. Rendered WinUI depends on #37; no keyboard,
screen reader, DPI, actual window-close, production credential or live SCM
acceptance is established here. Extraction is fixture-only: LFI-070/071 must
carry typed settlement into failed `extract` jobs or update the producer and
classifier together. New wire semantics or enum tokens need a new minor and an
approved 1.2 projection; internal tokens can map to existing categories without
changing the wire.
