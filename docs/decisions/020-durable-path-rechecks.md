# ADR-020: Bounded durable path rechecks

Status: LFI-042 ([#28](https://github.com/joeseggie/LocalFileIntelligence/issues/28)).
Extends [ADR-019](019-bounded-watcher-hints.md) and [ADR-011](011-reconciliation.md).

## Decision

Persist normalized root-relative keys only for active rechecks in the guarded
service database. Never persist raw notifications, absolute paths, stream names,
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

Selected-root scans remain authoritative. Missing or ambiguous paths and
unindexed parent directories can require a root marker rather than a write.
This worker does not dispatch those markers, run periodic scans, or tombstone
from a notification. A new subtree and stale rename/delete rows may remain
unreconciled until a complete scan. LFI-043/044/045 still own classified retry,
reconciliation scheduling, and stale-row handling. No CLI, IPC or MCP changes.

## Outcomes

The in-flight policy check runs every 250 ms when cooperative. It tolerates one
transient SQLite contention result; a second consecutive miss or a denied
storage guard cancels and drains the read. The checks before lookup and hashing
and the writer transaction's final publication fence still require current state.

Metadata-only publication requires an independently reverified matching
observation. It never clears a valid digest for an unchanged revision. A
missing file is not evidence for deletion. Outcomes are allowlisted:

| Result | Publication and disposition |
| --- | --- |
| `hash_verified`, `hash_current` | Publish verified SHA-256 or retain the current digest without rereading bytes; complete and reset pacing. |
| `hash_recent`, `hash_deferred` | Publish verified metadata only; complete, with at most one paced automatic follow-up per hint. |
| `hash_busy`, `hash_read_failed` | Publish verified matching metadata only; complete without an automatic retry. |
| `file_changed` | Publish nothing; complete with a paced follow-up if allowed, otherwise require a root marker. |
| `root_recheck_required` | Publish nothing for missing, ambiguous, directory, or unindexed/replaced ancestor results; complete only with a queued root marker. |
| `path_access_denied`, `path_unsafe`, `path_invalid_metadata`, `path_busy` | Target or ancestor is not safe to observe; fail the job without retry. |
| `native_io_failed`, `native_protocol_error` | Native lookup or hashing cannot be classified more narrowly; fail the job without retry. |
| `root_unavailable`, `root_unverified` | Release with delay, or fail at the attempt cap; hold this root until a fresh verification succeeds. |
| `job_deadline`, `reconciliation_deferred`, `storage_busy` | No publication. Delay the attempt by at least 30 seconds or fail at the cap; a failed settlement leaves the lease for expiry. |
| `storage_unavailable` | The installed storage guard denied access. Do not admit, publish or release work through a denied connection; leave any active lease for expiry and retry on the normal poll. |
| `job_stale`, `lease_lost` | No publication. Cancel stale owned work; leave a lost lease alone. No successor crosses revocation or policy changes. |
| `stopped` | After fault-free cooperative cancellation and drain, cancel the still-current attempt and insert a fresh row preserving its demand and pacing. |

A marker must actually be queued under the same policy, not merely running,
for fallback to succeed. An unexpected fault stops the worker and cancels its
peer loop; it does not reset attempts. Both loops drain before storage release.
Path-job diagnostics report at most once per tracked root and outcome every
five minutes, with a suppressed count on the next report. Unchanged held-root
probe failures and uninterrupted storage guard denials do not emit repeats.
Only the service accesses the new table. Migration 0008 preserves existing
leases, IDs, and history without changing a versioned contract.
