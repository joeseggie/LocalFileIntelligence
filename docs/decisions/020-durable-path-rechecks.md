# ADR-020: Bounded durable path rechecks

Status: LFI-042 ([#28](https://github.com/joeseggie/LocalFileIntelligence/issues/28)).
Retry policy implemented by LFI-043 ([#29](https://github.com/joeseggie/LocalFileIntelligence/issues/29)).
Extends [ADR-019](019-bounded-watcher-hints.md) and [ADR-011](011-reconciliation.md).

## Decision

Persist normalized root-relative keys only for active slots, including reservations
without pending demand, in the guarded service database. Never persist raw
notifications, absolute paths, stream names,
alias-shaped keys, or excluded keys as job payloads. A key is a hint, not an
authorization or proof of absence. The job row uses an opaque identifier; the
active payload owns per-root deduplication. Terminal transitions remove the
payload even when initiated by root-state SQL. Removal is logical, not secure
erasure: WAL, free pages, and backups can retain bytes. `secure_delete` is
unchanged. Neither the keys nor their hashes are written to diagnostics.

The service claims only typed rechecks, one at a time. It reopens the enrolled
root and verifies actual long names and identities on parent-relative handles.
No global filesystem snapshot or hard native I/O timeout is assumed. The same
short SQLite transaction fences publication on the lease owner, attempt and
expiry, and on current root state, policy, generation and file revision. Startup
and dispatch share lease recovery. A running match preserves a successor across
restart; a path-free marker cannot substitute for it. Pause, removal, policy
revocation and administrative cancellation discard affected successors.

Retain at most 32 path slots per root and 992 total, leaving 32 slots for root
markers. Defer a full batch into the bounded watcher inbox rather than silently
shedding it. Even one live pacing slot can defer a 32-key burst of distinct
new paths on that root until room is available. If more hints overflow that
inbox first, the burst falls back to a root marker and must wait for a complete
scan. Use a five-second quiet window (last-write and native change time,
including future timestamps). Keep a durable cooldown that doubles from five seconds
to five minutes for unstable outcomes and resets on a verified/current digest.
Each admitted hint allows at most one automatic follow-up; a newer hint and
automatic follow-up share one slot. Pacing alone also occupies a bounded slot
until expiry, so a new hint cannot bypass the cooldown.
Identical observations in the same generation do not change file or root
revision and do not reread bytes when the digest is current.

Each path hash has a cooperative ten-second budget on the single dispatcher.
If a hash still times out on its automatic follow-up, verified metadata can
remain current without a digest for that revision. Timeouts alone do not queue a
root marker. A later hint or selected-root scan can try again, but a file that
consistently exceeds the budget stays unhashed (startup scans also use ten seconds).

Selected-root scans remain authoritative for coverage. A path recheck never
tombstones from a notification. [ADR-022](022-stale-record-retirement.md) permits
bounded retirement from an independently verified absence, not ambiguity,
unsupported paths, or an unindexed parent. A new subtree and unresolved
rename/delete paths still need reconciliation.
[ADR-021](021-root-reconciliation-dispatch.md) implements dispatch of the root
markers and periodic scans. LFI-045 owns subsequent stale-row handling.
No CLI, IPC or MCP changes.

## Outcomes

The in-flight policy check runs every 250 ms when cooperative. It tolerates one
transient SQLite contention result; a second consecutive miss or a denied
storage guard cancels and drains the read. The checks before lookup and hashing
and the writer transaction's final publication fence still require current state.
Before a claim, contention during refresh or claim suspends dispatch for 5, 10,
20, then at most 30 seconds, regardless of wake signals. A successful claim call
resets this backoff, even if empty. Guard denial still waits for a wake or normal
poll without writing through the guard.

Metadata-only publication requires an independently reverified matching
observation. It never clears a valid digest for an unchanged revision. A
missing result without the proof in ADR-022 is not evidence for deletion. The disposition is confirmed only
when the owned attempt passes the applicable fences and settlement commits.

| Result | Publication and disposition | Root hold | Level |
| --- | --- | --- | --- |
| `hash_verified`, `hash_current` | Publish verified SHA-256 or retain the current digest without rereading bytes; complete and reset cooldown. | None | Info |
| `hash_recent`, `hash_deferred` | Publish verified metadata only; complete with at most one paced automatic follow-up per hint. | None | Info |
| `file_changed` | Publish nothing; complete with a paced follow-up if allowed, otherwise require a root marker. | None | Info |
| `path_tombstoned` | Retire the proven-absent endpoint and any eligible, bounded descendants; complete without a marker. | None | Info |
| `path_absent` | Complete a verified duplicate without changing inventory or marker demand. | None | Info |
| `root_recheck_required` | Publish nothing for unproved, oversized, ambiguous, directory-presence, or unindexed/replaced ancestor results; complete only with a queued root marker, otherwise `reconciliation_deferred`. | None | Info |
| `path_busy`, `hash_busy` | Retry, then fail at the cap. Only `hash_busy` can publish verified metadata. | None | Info on retry; warning at cap |
| `hash_read_failed` | Fail without retry, even if verified metadata is publishable. | None | Warning |
| `path_access_denied`, `path_invalid_metadata`, `native_io_failed`, `native_protocol_error` | Fail without retry or publication. | None | Warning |
| `path_unsafe` | Fail without retry or publication, including offline or placeholder entries. | None | Info |
| `root_unavailable`, `root_unverified` | Retry or fail at the cap, without publishing. The latter includes ambiguous root verification and probe timeout. | Probe every 30 seconds | Info on retry; warning at cap or reported probe failure |
| `root_access_denied` | Fail the discovering job without retry or publication on explicit native/root denial. | Probe every 30 seconds | Warning |
| `job_deadline`, `reconciliation_deferred`, `storage_busy` | Retry, then fail at the cap, without publishing. If settlement cannot commit, leave the lease for expiry. | None | Info on retry or if unsettled; warning at cap |
| `storage_unavailable`, `lease_lost` | Not settled; do not write through a denied guard or change an unowned lease. | None | Warning for guard denial; info for lost lease |
| `job_stale` | Cancel the owned attempt without publication. Preserve a pending successor only if the root and policy still allow retaining that key; an active scan still blocks its claim. | None | Info |
| `stopped` | Cancel the still-current leased row after a fault-free drain and preserve demand as below. | None | Info |

A marker must actually be queued under the same policy, not merely running,
for fallback to succeed. Held siblings stay queued without consuming attempts.
A fresh, verified probe of the original binding can release them without
reviving a failed discovering job. A later hint or scan must revisit that key.
Holds are in-memory; persisted eligibility still applies on restart, and a
startup scan that leaves the root in `error` makes queued path work stale.

## Durable retry and pacing

Requeue a transient failure on the same row at settlement UTC plus 30 seconds
after the first attempt and 60 seconds after the second, or its current cooldown
if longer (up to 300 seconds). The third attempt is final. A queued match shares
its budget and due time. A running match merges into a non-final retry, or becomes
one fresh demand after terminal settlement. No automatic retry follows a failure
at the cap or a permanent path denial.

Terminal dispatch failure retires its payload and uses a 60-second delay on a
fresh slot, or doubles an inherited cooldown with a 60-second floor and
300-second cap. A successor waits through that delay; without one the new slot
is nonclaimable unless a hint activates it. At capacity, evict only unmatched,
unused failure reservations at least 60 seconds old, preferring the admitting
root and then the oldest globally. If there is not enough room, defer the batch.
With unchanged eligibility, no administrative cancellation and a normal clock,
a key cannot be reclaimed within 60 seconds of its terminal dispatch failure.
The reserved slots limit those failures to 32 per root and 992 total in a
rolling minute; this does not limit lifetime history. Eviction can shorten only
the extra delay beyond the first minute. Young reservations can defer other keys.

Queued due times survive restart. A fault-free cooperative stop cancels the
owned row and reinserts still-current demand with a new ID but the same due time,
cooldown, prior reason and charged attempts except the interrupted attempt.
An unexpected fault stops the worker and its peer loop; both drain before storage
release. An unsettled or crashed attempt counts when its lease expires, and the
lease interval is its recovery delay. Non-final expiry requeues without a new
delay or reason. Final expiry records `lease_expired` and paces any pending
successor without reserving a slot when none exists. No cancellation or revocation
revives discarded work. A backward clock correction can extend due times and
prevent settlement before the stored start time.

Diagnostics report at most once per tracked root, outcome and disposition every
five minutes; a retry notice cannot suppress a terminal failure. Unchanged held-root
probe failures and uninterrupted storage guard denials do not emit repeats.
Service diagnostics show the terminal disposition and reason. Aggregate status
counts the persisted failure separately from lease expiries, even when metadata
was published.
This policy uses existing schema and service ownership; no migration is needed.
